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
    private DateTime _lastTick;
    private double _carry;
    private string? _blockedTarget;
    private bool _disposed;
    private DateTime _overlayGraceUntilUtc = DateTime.MinValue;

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
            var elapsed = Math.Clamp((now - _lastTick).TotalSeconds, 0, 1.5);
            _lastTick = now;
            CheckUnlockExpiryReminders();
            CheckDailyQuotaReminders();

            var info = ForegroundInspector.Capture();
            if (info is null) return;
            // Our own dashboard / overlay is never counted or judged as a blocked app.
            if (info.ProcessName.Equals("Anchor.exe", StringComparison.OrdinalIgnoreCase)) return;

            var idle = ForegroundInspector.GetIdleSeconds() >= _service.ProcessIdleThresholdSeconds;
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

            var decision = _service.RecordAppTick(info.ProcessName, whole);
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
            AppLog.Write("guard tick failed: " + ex);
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

    private string DisplayNameFor(string target)
    {
        var cfg = _service.Config;
        if (target.StartsWith("app:", StringComparison.Ordinal))
        {
            var p = target[4..];
            var rule = RuleEvaluator.FindAppRule(cfg, p);
            return string.IsNullOrWhiteSpace(rule?.DisplayName) ? p : rule!.DisplayName!;
        }
        if (target.StartsWith("site:", StringComparison.Ordinal))
        {
            var d = target[5..];
            var rule = RuleEvaluator.FindSiteRule(cfg, d);
            return string.IsNullOrWhiteSpace(rule?.DisplayName) ? d : rule!.DisplayName!;
        }
        return target;
    }

    /// <summary>
    /// Heads-up when an enabled rule with a finite daily quota reaches 80% of that quota.
    /// Once per rule per local day; reaching 100% still just blocks as before.
    /// </summary>
    private void CheckDailyQuotaReminders()
    {
        var cfg = _service.Config;
        var usage = _service.Usage;
        var threshold = Math.Clamp(cfg.QuotaReminderPercent, 0, 99);
        if (threshold <= 0)
        {
            _remindedQuota.Clear();
            return;
        }
        _remindedQuota.RemoveWhere(k => !k.StartsWith(usage.Date + "|", StringComparison.Ordinal));

        foreach (var rule in cfg.AppRules)
        {
            if (!rule.Enabled || rule.DailyLimitMinutes <= 0) continue;
            var p = RuleEvaluator.NormalizeProcessName(rule.ProcessName);
            if (p.Length == 0) continue;
            var used = GetSeconds(usage.AppSeconds, p);
            if (!RuleEvaluator.IsQuotaNearingLimit(used, rule.DailyLimitMinutes, threshold)) continue;
            if (!_remindedQuota.Add($"{usage.Date}|app:{p}")) continue;
            var name = string.IsNullOrWhiteSpace(rule.DisplayName) ? p : rule.DisplayName!;
            NotifyQuotaNear(name, used, rule.DailyLimitMinutes);
        }

        foreach (var rule in cfg.SiteRules)
        {
            if (!rule.Enabled || rule.DailyLimitMinutes <= 0) continue;
            var d = RuleEvaluator.NormalizeDomain(rule.Domain);
            if (d.Length == 0) continue;
            var used = GetSeconds(usage.SiteSeconds, d);
            if (!RuleEvaluator.IsQuotaNearingLimit(used, rule.DailyLimitMinutes, threshold)) continue;
            if (!_remindedQuota.Add($"{usage.Date}|site:{d}")) continue;
            var name = string.IsNullOrWhiteSpace(rule.DisplayName) ? d : rule.DisplayName!;
            NotifyQuotaNear(name, used, rule.DailyLimitMinutes);
        }
    }

    private void NotifyQuotaNear(string name, int usedSeconds, int limitMinutes)
    {
        var limitSeconds = limitMinutes * 60;
        var remaining = Math.Max(0, limitSeconds - usedSeconds);
        var percent = Math.Min(99, (int)Math.Floor(usedSeconds * 100.0 / limitSeconds));
        var left = remaining >= 120
            ? $"{remaining / 60} 分钟"
            : remaining >= 60 ? "约 1 分钟" : $"{Math.Max(1, remaining)} 秒";
        _app.NotifyTray("锚点 · 今日额度快用完了",
            $"「{name}」今天的额度已用 {percent}%，还剩约 {left}。到 100% 后会进入拦截，趁现在保存并收尾吧。");
    }

    private static int GetSeconds(Dictionary<string, int> map, string key)
    {
        if (map.TryGetValue(key, out var exact)) return exact;
        foreach (var pair in map)
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return 0;
    }
}
