using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Anchor.Core;
using Anchor.ViewModels;

namespace Anchor;

/// <summary>
/// Full-screen "gentle wall" shown when a rule blocks the current foreground application.
/// It cannot be closed with the window close button; the only in-app way past it is the unlock-ticket flow.
/// </summary>
public partial class OverlayWindow : Window
{
    private readonly AnchorService _service;
    private readonly DispatcherTimer _timer;
    private RuleDecision? _decision;
    private bool _flowActive;
    private bool _unlockInProgress;
    private bool _flowAiEnabled;
    private int _roundsUsed;
    private int _flowMaxRounds;
    private int? _currentOfferMinutes;
    private DateTime _eligibleAt;
    private int _flowGeneration;
    private CancellationTokenSource? _flowCts;

    public OverlayWindow(AnchorService service)
    {
        _service = service;
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();
    }

    public void ShowFor(RuleDecision decision)
    {
        PopulateForTour(decision);
        if (!IsVisible) Show();
        ReassertTopmost();
    }

    /// <summary>Keeps the wall maximized/topmost/active without resetting the unlock flow (used during focus races).</summary>
    public void ReassertTopmost()
    {
        if (!IsVisible) return;
        if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;
        Topmost = true;
        Activate();
        Focus();
    }

    /// <summary>Fills all texts and counters without showing or activating the window.</summary>
    internal void PopulateForTour(RuleDecision decision)
    {
        var targetChanged = _decision?.Target != decision.Target;
        _decision = decision;
        if (targetChanged) ResetFlow();

        var schedule = decision.Code == DecisionCode.ScheduleBlocked || decision.Code == DecisionCode.NightBlocked;
        var category = decision.Code == DecisionCode.CategoryLimitReached;
        var name = string.IsNullOrWhiteSpace(decision.RuleName) ? decision.Target : decision.RuleName;
        HeadlineText.Text = schedule ? "这个时段，留给更重要的事。" : category ? "这个分类，该歇一会儿了。" : "该歇一会儿了。";
        RuleText.Text = $"「{name}」{decision.Message}。";
        MessageText.Text = schedule
            ? "现在先放下它。切换到其他应用，就可以继续手头的工作。"
            : category
                ? "这个分类今天的时间已经用完。分类里的应用和网站都会被拦；可以切换到其他分类，或使用解锁券只放行当前服务。"
                : "今天为它留出的时间已经用完。把屏幕放下，起来走走，或者做点别的。";
        UpdateSummary();
    }

    /// <summary>Development diagnostics: shows the overlay far off-screen for a UI screenshot tour.</summary>
    internal void PrepareOffscreenForTour()
    {
        ShowActivated = false;
        Topmost = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;
        Left = -30000;
        Top = -30000;
        Width = 1180;
        Height = 760;
        ShowInTaskbar = false;
        if (!IsVisible) Show();
        UpdateLayout();
    }

    internal void StartUnlockFlowForTour(string sampleReason)
    {
        UnlockButton_Click(this, new RoutedEventArgs());
        if (_flowActive)
        {
            ReasonBox.Text = sampleReason;
            UpdateCountdown();
        }
    }

    public void HideOverlay()
    {
        if (IsVisible) Hide();
        _decision = null;
        ResetFlow();
    }

    private void OnTimerTick()
    {
        if (!IsVisible || _decision is null) return;
        UpdateSummary();
        if (_flowActive) UpdateCountdown();
    }

    private void UpdateSummary()
    {
        var d = _decision;
        if (d is null) return;
        var isCategory = d.Code == DecisionCode.CategoryLimitReached;
        UsedCaption.Text = isCategory ? "分类今日已用" : "今日已用";
        UsedValue.Text = RuleVm.FormatMinutes(d.UsedSeconds);
        LimitCaption.Text = isCategory ? "分类总额度" : d.LimitSeconds > 0 ? "每日额度" : "时长限制";
        LimitValue.Text = d.LimitSeconds > 0 ? $"{d.LimitSeconds / 60} 分钟" : "不限";
        var tickets = _service.TicketsRemaining;
        TicketValue.Text = $"{tickets} 张";
        if (_flowActive) return;
        UnlockButtonPanel.Visibility = Visibility.Visible;
        UnlockFlowPanel.Visibility = Visibility.Collapsed;
        UnlockButton.IsEnabled = tickets > 0;
        UnlockButton.Content = tickets > 0 ? "使用解锁券继续" : "今天的解锁券用完了";
        HintText.Text = IdleHint();
    }

    private string IdleHint()
    {
        var isCategory = _decision?.Code == DecisionCode.CategoryLimitReached;
        if (_service.TicketsRemaining > 0)
            return isCategory
                ? "这个分类里的应用和网站现在都会被拦；可以切换去其他分类，或点「使用解锁券继续」只放行当前这个服务。"
                : "切换到其他应用，就可以继续手头的事。";
        return isCategory
            ? "明天解锁券会重新发放；现在可以先做点别的，或到设置里调整分类总限额。"
            : "明天的解锁券会重新发放；现在，先去做点别的吧。";
    }

    private void UpdateCountdown()
    {
        if (!_flowActive) return;
        if (_decision is null || !_service.HasActiveUnlockAttempt(_decision.Target))
        {
            // The server-side attempt may expire (or a day rollover may clear it) while this wall
            // stays open. Return to the start button instead of leaving a form that can only fail.
            ResetFlow();
            UpdateSummary();
            HintText.Text = "这次解锁流程已过期，已重置；可以重新点「使用解锁券继续」。";
            return;
        }
        var remaining = Math.Max(0, (int)Math.Ceiling((_eligibleAt - _service.Now).TotalSeconds));
        var tickets = _service.TicketsRemaining;
        ReasonBox.IsEnabled = !_unlockInProgress;
        CancelUnlockButton.IsEnabled = !_unlockInProgress;
        if (_unlockInProgress)
        {
            ConfirmUnlockButton.IsEnabled = false;
            AcceptOfferButton.IsEnabled = false;
            ConfirmUnlockButton.Content = _flowAiEnabled ? "AI 正在考虑…" : "正在处理…";
            if (_flowAiEnabled)
                UnlockTitleText.Text = _roundsUsed == 0 ? "AI 正在考虑你的理由和期望时长，请稍候…" : "AI 正在考虑你的补充说明，请稍候…";
            return;
        }
        if (remaining > 0)
        {
            AcceptOfferButton.Visibility = Visibility.Collapsed;
            ConfirmUnlockButton.Visibility = Visibility.Visible;
            ConfirmUnlockButton.IsEnabled = false;
            ConfirmUnlockButton.Content = $"等待 {remaining} 秒…";
            UnlockTitleText.Text = _flowAiEnabled ? $"先等 {remaining} 秒，再写下理由和期望时长" : $"先等 {remaining} 秒，再写下理由";
            return;
        }
        if (!_flowAiEnabled)
        {
            AcceptOfferButton.Visibility = Visibility.Collapsed;
            ConfirmUnlockButton.Visibility = Visibility.Visible;
            ConfirmUnlockButton.IsEnabled = tickets > 0;
            ConfirmUnlockButton.Content = tickets > 0 ? "用掉 1 张券，继续" : "解锁券已用完";
            UnlockTitleText.Text = "倒计时结束。现在写一句理由，再用掉一张券：";
            return;
        }

        var hasOffer = _currentOfferMinutes is > 0;
        AcceptOfferButton.Visibility = hasOffer ? Visibility.Visible : Visibility.Collapsed;
        AcceptOfferButton.IsEnabled = hasOffer && tickets > 0;
        AcceptOfferButton.Content = hasOffer ? $"接受 {_currentOfferMinutes} 分钟并解锁" : "";
        var canSend = _roundsUsed < _flowMaxRounds && tickets > 0;
        ConfirmUnlockButton.Visibility = Visibility.Visible;
        ConfirmUnlockButton.IsEnabled = canSend;
        if (_roundsUsed == 0)
        {
            ConfirmUnlockButton.Content = "发给 AI 协商";
            UnlockTitleText.Text = "倒计时结束。写清正当理由和期望时长（两者都要写），再和 AI 协商：";
        }
        else if (_roundsUsed >= _flowMaxRounds)
        {
            ConfirmUnlockButton.Content = hasOffer ? "已达最大轮数，接受或放弃" : "已达最大轮数，只能放弃";
            UnlockTitleText.Text = hasOffer
                ? "协商达到上限。可以接受 AI 的报价，或放弃："
                : "协商达到上限，这次没有达成一致。只能放弃，稍后再重新发起：";
        }
        else if (hasOffer)
        {
            ConfirmUnlockButton.Content = "继续协商（再发一条）";
            UnlockTitleText.Text = "接受 AI 的报价，或继续说明理由/还价：";
        }
        else
        {
            ConfirmUnlockButton.Content = "再说明一次";
            UnlockTitleText.Text = "AI 还没同意。可以补充理由或调整期望时长再试试：";
        }
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        if (_decision is null) return;
        _flowCts?.Cancel();
        _flowCts?.Dispose();
        _flowCts = new CancellationTokenSource();
        _flowGeneration++;
        var result = _service.StartUnlock(_decision.Target);
        if (!result.Success)
        {
            UpdateSummary();
            UnlockButton.IsEnabled = false;
            UnlockButton.Content = _service.TicketsRemaining > 0 ? "暂时无法解锁" : "今天的解锁券用完了";
            HintText.Text = result.Error ?? "现在无法使用解锁券。";
            return;
        }
        _flowActive = true;
        _eligibleAt = result.EligibleAt;
        _flowAiEnabled = result.AiEnabled;
        _roundsUsed = result.Round;
        _flowMaxRounds = Math.Max(1, result.AiMaxRounds);
        _currentOfferMinutes = result.HasOffer ? result.OfferedMinutes : null;
        UnlockButtonPanel.Visibility = Visibility.Collapsed;
        UnlockFlowPanel.Visibility = Visibility.Visible;
        ReasonBox.Text = "";
        FlowErrorText.Text = "";
        AiReplyPanel.Visibility = Visibility.Collapsed;
        AiReplyText.Text = "";
        if (result.Round > 0 || result.HasOffer || result.AiChecked)
        {
            ShowAiReply(new NegotiationReply
            {
                Success = true, Target = result.Target, AiEnabled = result.AiEnabled,
                Round = result.Round, MaxRounds = Math.Max(1, result.AiMaxRounds),
                RoundLimitReached = result.Round >= Math.Max(1, result.AiMaxRounds),
                HasOffer = result.HasOffer, OfferedMinutes = result.OfferedMinutes,
                AiComment = result.AiComment, AiChecked = result.AiChecked,
            });
        }
        HintText.Text = result.AiEnabled
            ? $"先等完倒计时，再写理由和期望时长与 AI 协商（最多 {_flowMaxRounds} 轮，本次最多 {result.MaxGrantMinutes} 分钟）。每条消息都要有期望时长，还没说明理由时也要写清理由，否则不会发给 AI，也不消耗轮数；只有你接受 AI 的报价后才会扣券并开始计时，到点重新拦截。协商内容会发送给所配置的 AI 服务。"
            : "解锁券每天只有几张。写清理由，是对明天的自己负责。";
        UpdateCountdown();
        ReasonBox.Focus();
    }

    private void CancelUnlock_Click(object sender, RoutedEventArgs e)
    {
        ResetFlow();
        UpdateSummary();
        HintText.Text = IdleHint();
    }

    private void ReasonBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (ReasonHintText is null) return;
        ReasonHintText.Text = _flowAiEnabled
            ? $"{ReasonBox.Text.Length} / 200 · 两者都要写：现在要做什么 + 希望用多久（补充轮次也需带期望时长）；提交内容和协商记录会发送给所配置的 AI 服务。"
            : $"{ReasonBox.Text.Length} / 200 · 理由会留在今天的记录里，只保存在本机。";
        if (FlowErrorText is not null && FlowErrorText.Text.Length > 0) FlowErrorText.Text = "";
    }

    private async void ConfirmUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (_decision is null || _unlockInProgress) return;
        var target = _decision.Target;
        var generation = _flowGeneration;
        var flowCts = _flowCts;
        if (_flowAiEnabled)
        {
            if (string.IsNullOrWhiteSpace(ReasonBox.Text))
            {
                FlowErrorText.Text = "请同时写清正当理由和期望使用时间，例如“要查一条资料，大概 5 分钟”；只写理由或只写时间都不会发送给 AI。";
                ReasonBox.Focus();
                return;
            }
            if (_roundsUsed >= _flowMaxRounds)
            {
                FlowErrorText.Text = "已经达到本次协商的最大轮数。可以接受 AI 已有报价，或放弃。";
                return;
            }
            _unlockInProgress = true;
            FlowErrorText.Text = "";
            UpdateCountdown();
            try
            {
                var reply = await _service.NegotiateAsync(target, ReasonBox.Text, flowCts?.Token ?? default);
                if (_decision?.Target != target || generation != _flowGeneration) return;
                ApplyNegotiationState(reply);
                if (!reply.Success)
                {
                    FlowErrorText.Text = reply.Error ?? "这次没有成功发送给 AI。";
                    return;
                }
                ReasonBox.Text = "";
                FlowErrorText.Text = "";
                ReasonBox.Focus();
            }
            catch (Exception ex)
            {
                if (_decision?.Target != target || generation != _flowGeneration) return;
                AppLog.Write("negotiation failed: " + ex);
                FlowErrorText.Text = "协商请求失败：" + ex.Message;
            }
            finally
            {
                if (generation == _flowGeneration)
                {
                    _unlockInProgress = false;
                    if (_decision?.Target == target) UpdateCountdown();
                }
            }
            return;
        }

        _unlockInProgress = true;
        FlowErrorText.Text = "";
        UpdateCountdown();
        try
        {
            var result = _service.CompleteUnlockWithoutAi(target, ReasonBox.Text);
            if (result.Success)
            {
                AppLog.Write($"unlock {result.Target} for {result.DurationMinutes} min");
                HideOverlay();
                return;
            }
            if (_decision?.Target == target && generation == _flowGeneration)
            {
                FlowErrorText.Text = result.Error ?? "解锁没有成功。";
            }
        }
        catch (Exception ex)
        {
            if (_decision?.Target != target || generation != _flowGeneration) return;
            AppLog.Write("unlock failed: " + ex);
            FlowErrorText.Text = "解锁失败：" + ex.Message;
        }
        finally
        {
            if (generation == _flowGeneration)
            {
                _unlockInProgress = false;
                if (_decision?.Target == target) UpdateCountdown();
            }
        }
    }

    private void ShowAiReply(NegotiationReply reply)
    {
        AiReplyPanel.Visibility = Visibility.Visible;
        if (!reply.AiChecked)
        {
            AiReplyTitleText.Text = "AI 暂时不可用 · 备用放行报价";
            AiReplyText.Text = $"按备用设置，可以给你 {reply.OfferedMinutes} 分钟。\n{reply.AiComment}";
            return;
        }
        if (reply.HasOffer)
        {
            AiReplyTitleText.Text = $"AI 的报价 · 第 {reply.Round}/{reply.MaxRounds} 轮";
            AiReplyText.Text = $"可以给你 {reply.OfferedMinutes} 分钟。\n{reply.AiComment}";
        }
        else
        {
            AiReplyTitleText.Text = $"AI 没有同意 · 第 {reply.Round}/{reply.MaxRounds} 轮";
            AiReplyText.Text = reply.AiComment;
        }
    }

    private void ApplyNegotiationState(NegotiationReply reply)
    {
        _roundsUsed = reply.Round;
        _flowMaxRounds = Math.Max(1, reply.MaxRounds);
        _currentOfferMinutes = reply.HasOffer ? reply.OfferedMinutes : (int?)null;
        // Failed replies (round limit, invalid follow-up, etc.) also carry the retained state.
        if (reply.Round > 0 || reply.HasOffer || reply.AiChecked) ShowAiReply(reply);
    }

    private void AcceptOffer_Click(object sender, RoutedEventArgs e)
    {
        if (_decision is null || !_flowAiEnabled || _unlockInProgress || _currentOfferMinutes is not > 0) return;
        var target = _decision.Target;
        _unlockInProgress = true;
        FlowErrorText.Text = "";
        UpdateCountdown();
        try
        {
            var result = _service.AcceptNegotiationOffer(target);
            if (result.Success)
            {
                AppLog.Write($"unlock {result.Target} for {result.DurationMinutes} min (negotiated, rounds={_roundsUsed}, aiChecked={result.AiChecked})");
                HideOverlay();
                return;
            }
            FlowErrorText.Text = result.Error ?? "接受报价没有成功。";
        }
        catch (Exception ex)
        {
            AppLog.Write("accept offer failed: " + ex);
            FlowErrorText.Text = "接受报价失败：" + ex.Message;
        }
        finally
        {
            _unlockInProgress = false;
            if (_decision?.Target == target) UpdateCountdown();
        }
    }

    private void ResetFlow()
    {
        _flowGeneration++;
        _flowCts?.Cancel();
        _flowCts?.Dispose();
        _flowCts = null;
        _flowActive = false;
        _unlockInProgress = false;
        _flowAiEnabled = false;
        _roundsUsed = 0;
        _flowMaxRounds = 0;
        _currentOfferMinutes = null;
        if (UnlockFlowPanel is null) return;
        UnlockFlowPanel.Visibility = Visibility.Collapsed;
        UnlockButtonPanel.Visibility = Visibility.Visible;
        FlowErrorText.Text = "";
        ConfirmUnlockButton.IsEnabled = false;
        AcceptOfferButton.Visibility = Visibility.Collapsed;
        AiReplyPanel.Visibility = Visibility.Collapsed;
        AiReplyText.Text = "";
        ReasonBox.Text = "";
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (Application.Current is App app && app.IsExiting) return;
        // Alt+F4 and the close gesture must not bypass the boundary.
        e.Cancel = true;
    }
}
