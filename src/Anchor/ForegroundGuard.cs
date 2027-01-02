using System.Windows.Threading;
using Anchor.Core;

namespace Anchor;

/// <summary>
/// Samples the foreground application a few times per second, attributes active seconds,
/// and raises (or clears) the full-screen boundary when a rule decides "blocked".
/// </summary>
public sealed class ForegroundGuard : IDisposable
{
    private readonly AnchorService _service;
    private readonly OverlayWindow _overlay;
    private readonly App _app;
    private readonly DispatcherTimer _timer;
    private readonly HashSet<string> _remindedExpiry = new(StringComparer.Ordinal);
    private readonly HashSet<string> _remindedQuota = new(StringComparer.Ordinal);
    private readonly HashSet<string> _remindedFinalQuota = new(StringComparer.Ordinal);
    private DateTime _lastTick;
    private DateTime _lastWeeklyReviewCheckDay = DateTime.MinValue;
    private double _carry;
    private string? _blockedTarget;
    private bool _disposed;
    private DateTime _overlayGraceUntilUtc = DateTime.MinValue;
    private DateTime _lastErrorLogUtc = DateTime.MinValue;
    private int _suppressedErrorLogs;
    private string _carryProcess = "";

    public ForegroundGuard(AnchorService service, OverlayWindow overlay, App app)
    {
        _service = service;
        _overlay = overlay;
        _app = app;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        _lastTick = DateTime.Now;
        _timer.Start();
    }

    private void Tick()
    {
        if (_disposed) return;
        try
        {
            var now = DateTime.Now;
            _service.ApplyPendingRelaxationIfDue();
            _app.ProcessPendingExit();
            var elapsed = Math.Clamp((now - _lastTick).TotalSeconds, 0, 10);
            _lastTick = now;
            // Usage increments are snapshotted off the UI thread at most once every two seconds.
            _service.FlushUsageIfDue(TimeSpan.FromSeconds(2));
            CheckUnlockExpiryReminders();
            CheckDailyQuotaReminders();
            CheckWeeklyReviewReminder();

            var info = ForegroundInspector.Capture();
            if (info is null) return;
            _service.NoteForegroundProcess(info.ProcessName);
            // Our own dashboard / overlay is never counted or judged as a blocked app. Compare the
            // actual process id, not the file name: any unrelated program can be named Anchor.exe.
            if (info.Pid == Environment.ProcessId)
            {
                _carry = 0;
                _carryProcess = "";
                return;
            }

            var effectiveProcess = AppProcessInheritance.ResolveEffectiveProcess(
                _service.Config, info.ProcessName,
                () => ProcessTreeInspector.GetAncestorProcessNames(info.Pid));
            if (!string.Equals(_carryProcess, effectiveProcess, StringComparison.OrdinalIgnoreCase))
            {
                _carry = 0; // never carry a previous application's fractional second into this one
                _carryProcess = effectiveProcess;
            }

            var idleSeconds = ForegroundInspector.GetIdleSeconds();
            var idleThreshold = _service.ProcessIdleThresholdSeconds;
            // GetLastInputInfo only sees mouse/keyboard. While a gamepad is being used, keep counting.
            var gamepadActive = idleSeconds >= idleThreshold && GamepadInspector.IsActive();
            // A focused browser tab playing audible media also keeps the desktop clock running, so
            // browser AppSeconds and the extension's SiteSeconds use the same wall of truth.
            var mediaActive = _service.IsMediaActiveForProcess(info.ProcessName)
                              || _service.IsMediaActiveForProcess(effectiveProcess);
            var idle = ActivityState.IsIdle(idleSeconds, idleThreshold, gamepadActive || mediaActive);
            var whole = 0;
            if (!idle)
            {
                _carry += elapsed;
                if (_carry >= 1.0)
                {
                    whole = (int)_carry;
                    _carry -= whole;
                }
            }
            else
            {
                _carry = 0;
            }

            // A child launched by a configured launcher (for example a game started by Steam)
            // inherits the nearest enabled ancestor app rule. Direct enabled rules win, and usage,
            // limits, categories and unlock targets follow the effective launcher process.
            var decision = _service.RecordAppTick(effectiveProcess, whole);
            if (!decision.Allowed)
            {
                if (_blockedTarget is not null && _blockedTarget != decision.Target)
                    _service.NoteBlockState(_blockedTarget, false);
                _service.NoteBlockState(decision.Target, true);
                if (_blockedTarget != decision.Target)
                {
                    AppLog.Write($"blocked {decision.Target} ({decision.Code})");
                    _blockedTarget = decision.Target;
                }
                ForegroundInspector.Minimize(info.Hwnd);
                _overlay.ShowFor(decision);
                // Minimizing a fullscreen game is asynchronous; Windows briefly returns focus to the
                // previously active window (often the dashboard). Keep the wall up during that race
                // so the user actually lands on the unlock screen after switching back to the game.
                _overlayGraceUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
            }
            else
            {
                var keepWallForFocusHandover = _blockedTarget is not null
                    && _overlay.IsVisible
                    && DateTime.UtcNow < _overlayGraceUntilUtc;
                if (keepWallForFocusHandover)
                {
                    _overlay.ReassertTopmost();
                }
                else
                {
                    if (_blockedTarget is not null)
                    {
                        _service.NoteBlockState(_blockedTarget, false);
                        _blockedTarget = null;
                    }
                    if (_overlay.IsVisible) _overlay.HideOverlay();
                }
            }
        }
        catch (Exception ex)
        {
            // A persistent failure must not spam a full stack trace every 400 ms and rotate away
            // useful logs. Log once per minute and count the suppressed repeats.
            _suppressedErrorLogs++;
            if (DateTime.UtcNow - _lastErrorLogUtc >= TimeSpan.FromMinutes(1))
            {
                AppLog.Write($"guard tick failed ({_suppressedErrorLogs} occurrence(s) since last log): {ex}");
                _suppressedErrorLogs = 0;
                _lastErrorLogUtc = DateTime.UtcNow;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }

    /// <summary>
    /// Heads-up before an unlock grant runs out. Runs independently of which app/site is in front and
    /// reminds once per grant (keyed by target + expiry), about one minute before the boundary returns.
    /// </summary>
    private void CheckUnlockExpiryReminders()
    {
        var leadSeconds = Math.Clamp(_service.Config.UnlockReminderSeconds, 0, 600);
        if (leadSeconds <= 0)
        {
            _remindedExpiry.Clear();
            return;
        }
        var now = _service.Now;
        var active = _service.ActiveUnlockGrants();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (target, until) in active)
        {
            var key = target + "|" + until.Ticks;
            keys.Add(key);
            var remaining = until - now;
            if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(leadSeconds)) continue;
            if (!_remindedExpiry.Add(key)) continue;
            var name = DisplayNameFor(target);
            var left = FormatRemaining(remaining);
            _app.NotifyTray("锚点 · 解锁快到期了",
                $"「{name}」的解锁还有{left}到期（{until:HH:mm}）。到点后会重新拦截，记得保存并收尾。");
        }
        _remindedExpiry.RemoveWhere(k => !keys.Contains(k));
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
        if (seconds < 60) return $"{seconds} 秒";
        var minutes = seconds / 60;
        var rest = seconds % 60;
        return rest == 0 ? $"约 {minutes} 分钟" : $"约 {minutes} 分 {rest} 秒";
    }

    private string DisplayNameFor(string target) => RuleEvaluator.ServiceNameForGrant(_service.Config, target);

    /// <summary>
    /// Once per local day: if last week has usage records, AI review is enabled and no review was generated yet,
    /// nudge the user to generate it themselves. This only posts a local tray reminder and never sends any data.
    /// </summary>
    private void CheckWeeklyReviewReminder()
    {
        var now = _service.Now;
        var day = now.Date;
        if (_lastWeeklyReviewCheckDay == day) return;
        _lastWeeklyReviewCheckDay = day;
        try
        {
            var pending = _service.PendingWeeklyReview(now);
            if (pending is null) return;
            var start = pending.Value.Date;
            if (_service.WeeklyReviewReminderShown(start)) return;
            _service.MarkWeeklyReviewReminderShown(start);
            var end = start.AddDays(6);
            _app.NotifyTray("锚点 · 上周复盘可以生成了",
                $"上周（{start:M月d日}–{end:M月d日}）的用量与解锁记录已准备好。打开锚点「复盘」，由你决定是否生成；锚点不会自动把数据发给 AI。");
        }
        catch (Exception ex)
        {
            AppLog.Write("weekly review reminder failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Heads-up for finite quotas (merged per service group): once when reaching the configured percentage
    /// (default 80%) and once when only 3 minutes remain. Each fires once per service per local day; if both
    /// happen on the same tick they are combined into one reminder. Reaching 100% still just blocks.
    /// </summary>
    private void CheckDailyQuotaReminders()
    {
        var cfg = _service.Config;
        var usage = _service.Usage;
        var threshold = Math.Clamp(cfg.QuotaReminderPercent, 0, 99);
        var datePrefix = usage.Date + "|";
        _remindedQuota.RemoveWhere(k => !k.StartsWith(datePrefix, StringComparison.Ordinal));
        _remindedFinalQuota.RemoveWhere(k => !k.StartsWith(datePrefix, StringComparison.Ordinal));
        if (threshold <= 0) _remindedQuota.Clear();

        foreach (var row in RuleEvaluator.BuildServiceUsage(cfg, usage))
        {
            if (!row.Enabled || row.LimitMinutes <= 0 || row.UsedSeconds <= 0) continue;
            var limitSeconds = row.LimitMinutes * 60;
            if (row.UsedSeconds >= limitSeconds) continue;
            var remaining = limitSeconds - row.UsedSeconds;
            var key = datePrefix + row.ServiceId;
            var percentDue = threshold > 0
                             && !_remindedFinalQuota.Contains(key)
                             && row.UsedSeconds * 100L >= (long)limitSeconds * threshold
                             && !_remindedQuota.Contains(key);
            var finalDue = RuleEvaluator.IsQuotaFinalStretch(row.UsedSeconds, row.LimitMinutes) && !_remindedFinalQuota.Contains(key);
            if (!percentDue && !finalDue) continue;
            if (percentDue) _remindedQuota.Add(key);
            if (finalDue) _remindedFinalQuota.Add(key);
            var percent = Math.Min(99, (int)Math.Floor(row.UsedSeconds * 100.0 / limitSeconds));
            var leftText = FormatRemaining(TimeSpan.FromSeconds(remaining)).Replace("约 ", "");
            if (percentDue && finalDue)
            {
                _app.NotifyTray("锚点 · 今日额度快用完了",
                    $"「{row.Name}」今天额度已用 {percent}%，只剩 {leftText}。到 100% 后会进入拦截，趁现在保存并收尾吧。");
            }
            else if (finalDue)
            {
                _app.NotifyTray("锚点 · 今日额度只剩 3 分钟",
                    $"「{row.Name}」今天额度只剩 {leftText}。到 100% 后会进入拦截，记得保存并收尾。");
            }
            else
            {
                _app.NotifyTray("锚点 · 今日额度快用完了",
                    $"「{row.Name}」今天的额度已用 {percent}%，还剩 {leftText}。到 100% 后会进入拦截，趁现在保存并收尾吧。");
            }
        }

        // Category total limits are shared quotas on their own; warn once for the category total as well.
        foreach (var cat in RuleEvaluator.BuildCategoryUsage(cfg, usage))
        {
            if (cat.LimitMinutes <= 0 || cat.UsedSeconds <= 0) continue;
            var limitSeconds = cat.LimitMinutes * 60;
            if (cat.UsedSeconds >= limitSeconds) continue;
            var remaining = limitSeconds - cat.UsedSeconds;
            var key = datePrefix + "category:" + cat.Name;
            var percentDue = threshold > 0
                             && !_remindedFinalQuota.Contains(key)
                             && cat.UsedSeconds * 100L >= (long)limitSeconds * threshold
                             && !_remindedQuota.Contains(key);
            var finalDue = RuleEvaluator.IsQuotaFinalStretch(cat.UsedSeconds, cat.LimitMinutes) && !_remindedFinalQuota.Contains(key);
            if (!percentDue && !finalDue) continue;
            if (percentDue) _remindedQuota.Add(key);
            if (finalDue) _remindedFinalQuota.Add(key);
            var percent = Math.Min(99, (int)Math.Floor(cat.UsedSeconds * 100.0 / limitSeconds));
            var leftText = FormatRemaining(TimeSpan.FromSeconds(remaining)).Replace("约 ", "");
            const string suffix = "到 100% 后这个分类里的应用和网站都会被拦截";
            if (percentDue && finalDue)
            {
                _app.NotifyTray($"锚点 · 「{cat.Name}」分类额度快用完了",
                    $"「{cat.Name}」分类今天已用 {percent}%，只剩 {leftText}。{suffix}，趁现在保存并收尾吧。");
            }
            else if (finalDue)
            {
                _app.NotifyTray($"锚点 · 「{cat.Name}」分类只剩 3 分钟",
                    $"「{cat.Name}」分类今天只剩 {leftText}。{suffix}，记得保存并收尾。");
            }
            else
            {
                _app.NotifyTray($"锚点 · 「{cat.Name}」分类额度快用完了",
                    $"「{cat.Name}」分类今天已用 {percent}%，还剩 {leftText}。{suffix}，趁现在保存并收尾吧。");
            }
        }
    }
}
