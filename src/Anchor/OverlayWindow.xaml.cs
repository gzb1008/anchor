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
    private DateTime _eligibleAt;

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
        WindowState = WindowState.Maximized;
        Topmost = true;
        Activate();
    }

    /// <summary>Fills all texts and counters without showing or activating the window.</summary>
    internal void PopulateForTour(RuleDecision decision)
    {
        var targetChanged = _decision?.Target != decision.Target;
        _decision = decision;
        if (targetChanged) ResetFlow();

        var schedule = decision.Code == DecisionCode.ScheduleBlocked;
        var name = string.IsNullOrWhiteSpace(decision.RuleName) ? decision.Target : decision.RuleName;
        HeadlineText.Text = schedule ? "这个时段，留给更重要的事。" : "该歇一会儿了。";
        RuleText.Text = $"「{name}」{decision.Message}。";
        MessageText.Text = schedule
            ? "现在先放下它。切换到其他应用，就可以继续手头的工作。"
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
        UsedCaption.Text = "今日已用";
        UsedValue.Text = RuleVm.FormatMinutes(d.UsedSeconds);
        LimitCaption.Text = d.LimitSeconds > 0 ? "每日额度" : "时长限制";
        LimitValue.Text = d.LimitSeconds > 0 ? $"{d.LimitSeconds / 60} 分钟" : "不限";
        var tickets = _service.TicketsRemaining;
        TicketValue.Text = $"{tickets} 张";
        if (_flowActive) return;
        UnlockButtonPanel.Visibility = Visibility.Visible;
        UnlockFlowPanel.Visibility = Visibility.Collapsed;
        UnlockButton.IsEnabled = tickets > 0;
        UnlockButton.Content = tickets > 0 ? "使用解锁券继续" : "今天的解锁券用完了";
        HintText.Text = tickets > 0
            ? "切换到其他应用，就可以继续手头的事。"
            : "明天的解锁券会重新发放；现在，先去做点别的吧。";
    }

    private void UpdateCountdown()
    {
        if (!_flowActive) return;
        var remaining = Math.Max(0, (int)Math.Ceiling((_eligibleAt - _service.Now).TotalSeconds));
        var tickets = _service.TicketsRemaining;
        if (_unlockInProgress)
        {
            ConfirmUnlockButton.IsEnabled = false;
            ConfirmUnlockButton.Content = _flowAiEnabled ? "AI 正在判断…" : "正在处理…";
            if (_flowAiEnabled) UnlockTitleText.Text = "AI 正在判断这个理由，并商量合适的继续使用时长，请稍候…";
            return;
        }
        ConfirmUnlockButton.IsEnabled = remaining <= 0 && tickets > 0;
        ConfirmUnlockButton.Content = remaining > 0
            ? $"等待 {remaining} 秒…"
            : tickets > 0 ? (_flowAiEnabled ? "交给 AI 审核" : "用掉 1 张券，继续") : "解锁券已用完";
        UnlockTitleText.Text = remaining > 0
            ? $"先等 {remaining} 秒，再写下理由"
            : _flowAiEnabled ? "倒计时结束。写好理由后，交给 AI 判断是否合理并决定本次时长：" : "倒计时结束。现在写一句理由，再用掉一张券：";
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        if (_decision is null) return;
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
        UnlockButtonPanel.Visibility = Visibility.Collapsed;
        UnlockFlowPanel.Visibility = Visibility.Visible;
        ReasonBox.Text = "";
        FlowErrorText.Text = "";
        HintText.Text = result.AiEnabled
            ? $"AI 会先判断理由是否合理，并决定本次给你多少分钟（1–{result.MaxGrantMinutes} 分钟）；通过才会扣券。提交的理由会发送到你所配置的 AI 服务，到点后会重新拦截。"
            : "解锁券每天只有几张。写清理由，是对明天的自己负责。";
        UpdateCountdown();
        ReasonBox.Focus();
    }

    private void CancelUnlock_Click(object sender, RoutedEventArgs e)
    {
        ResetFlow();
        UpdateSummary();
        HintText.Text = "切换到其他应用，就可以继续手头的事。";
    }

    private void ReasonBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (ReasonHintText is null) return;
        ReasonHintText.Text = _flowAiEnabled
            ? $"{ReasonBox.Text.Length} / 200 · 理由会留在今天的记录里；提交时会发送给所配置的 AI 服务。"
            : $"{ReasonBox.Text.Length} / 200 · 理由会留在今天的记录里，只保存在本机。";
        if (FlowErrorText is not null && FlowErrorText.Text.Length > 0) FlowErrorText.Text = "";
    }

    private async void ConfirmUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (_decision is null || _unlockInProgress) return;
        var target = _decision.Target;
        _unlockInProgress = true;
        ReasonBox.IsEnabled = false;
        CancelUnlockButton.IsEnabled = false;
        FlowErrorText.Text = "";
        UpdateCountdown();
        try
        {
            var result = await _service.CompleteUnlockAsync(target, ReasonBox.Text);
            if (result.Success)
            {
                AppLog.Write($"unlock {result.Target} for {result.DurationMinutes} min" + (result.AiChecked ? " (AI approved)" : ""));
                HideOverlay();
                return;
            }
            if (_decision?.Target == target)
            {
                FlowErrorText.Text = result.Error ?? "解锁没有成功。";
                if (result.AiRejected) AppLog.Write($"AI rejected unlock request for {target}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("unlock failed: " + ex);
            FlowErrorText.Text = "解锁失败：" + ex.Message;
        }
        finally
        {
            _unlockInProgress = false;
            ReasonBox.IsEnabled = true;
            CancelUnlockButton.IsEnabled = true;
            if (_decision?.Target == target) UpdateCountdown();
        }
    }

    private void ResetFlow()
    {
        _flowActive = false;
        _unlockInProgress = false;
        _flowAiEnabled = false;
        if (UnlockFlowPanel is null) return;
        UnlockFlowPanel.Visibility = Visibility.Collapsed;
        UnlockButtonPanel.Visibility = Visibility.Visible;
        FlowErrorText.Text = "";
        ConfirmUnlockButton.IsEnabled = false;
        ReasonBox.Text = "";
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (Application.Current is App app && app.IsExiting) return;
        // Alt+F4 and the close gesture must not bypass the boundary.
        e.Cancel = true;
    }
}
