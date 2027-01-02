using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Anchor.Core;
using Anchor.ViewModels;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Anchor;

public partial class MainWindow : Window
{
    private readonly AnchorService _service;
    private readonly App _app;
    private readonly DispatcherTimer _timer;
    private readonly ObservableCollection<RuleVm> _appVms = new();
    private readonly ObservableCollection<RuleVm> _siteVms = new();
    private readonly ObservableCollection<RuleVm> _activeVms = new();
    private readonly ObservableCollection<UnlockVm> _overviewUnlocks = new();
    private readonly ObservableCollection<UnlockVm> _unlockVms = new();
    private readonly ObservableCollection<UsageVm> _usageVms = new();
    private readonly ObservableCollection<CategoryTotalVm> _categoryTotals = new();
    private readonly ObservableCollection<CategoryLimitVm> _categoryLimitVms = new();
    private readonly ObservableCollection<string> _categoryOptions = new();
    private readonly ObservableCollection<HistoryDayVm> _historyDays = new();
    private readonly ObservableCollection<HistoryMonthDayVm> _historyMonthDays = new();
    private readonly ObservableCollection<HistoryCategoryVm> _historyMonthCategories = new();
    private readonly ObservableCollection<HistoryServiceVm> _historyMonthServices = new();
    private readonly ObservableCollection<HistoryServiceVm> _historyServices = new();
    private readonly ObservableCollection<HistoryCategoryVm> _historyCategories = new();
    private readonly ObservableCollection<string> _reviewHighlights = new();
    private readonly ObservableCollection<string> _reviewImprovements = new();
    private readonly ObservableCollection<ReviewSuggestionVm> _reviewSuggestionVms = new();
    private readonly ObservableCollection<CategoryManagerVm> _categoryManagerVms = new();
    private readonly ObservableCollection<NightScopeOptionVm> _nightCategoryVms = new();
    private readonly ObservableCollection<NightScopeOptionVm> _nightRuleVms = new();
    private readonly Dictionary<DateTime, DailyUsage?> _historyPastCache = new();
    private readonly Dictionary<DateTime, DailyUsage?> _reviewPastCache = new();
    private DateTime _historyCacheDay = DateTime.MinValue;
    private DateTime _reviewCacheDay = DateTime.MinValue;
    private DateTime? _historySelectedDate;
    private string _historyMode = "7d";
    private DateTime _historyMonth;
    private string _historyMonthSignature = "";
    private string _historySignature = "";
    private string _historyDetailSignature = "";
    private string _reviewMode = "week";
    private DateTime _reviewMonth;
    private string _reviewLoadedKey = "";
    private SavedReview? _reviewCachedReview;
    private string _reviewContentSignature = "";
    private bool _reviewBusy;
    private string _reviewStatusMessage = "";
    private bool _reviewStatusOk;
    private DateTime _reviewReminderCacheDay = DateTime.MinValue;
    private DateTime? _reviewReminderPending;
    private string _categoryTotalsSignature = "";
    private string _categoryManagerSignature = "";
    private bool _categoryLimitDirty;
    private bool _loaded;
    private bool _suppressAutoStart;
    private string _currentSection = "overview";
    private string _unlockSignature = "";
    private readonly List<UnlockRecord> _unlockRecords = new();
    private string _unlockRecordsSignature = "";
    private string _unlockRenderSignature = "";
    private bool _warningShown;
    private UpdateInfo? _availableUpdate;
    private string? _downloadedInstallerPath;
    private string? _downloadedInstallerHash;
    private UpdateSignatureState _installerSignature = UpdateSignatureState.Unsigned;
    private bool _updateBusy;
    private bool _updateDownloading;
    private string _pairingInvite = "";
    private DateTime? _pairingInviteExpiresUtc;
    private string _pairingClientId = "";
    private string _pairingListSignature = "";
    private string? _tourPairingInvite;
    private List<PairingClientInfo>? _tourPairingClients;

    public MainWindow(AnchorService service, App app)
    {
        _service = service;
        _app = app;
        _historyMonth = new DateTime(service.Now.Year, service.Now.Month, 1);
        _reviewMonth = _historyMonth;
        InitializeComponent();
        AppRulesList.ItemsSource = _appVms;
        SiteRulesList.ItemsSource = _siteVms;
        ActiveRulesList.ItemsSource = _activeVms;
        OverviewUnlockList.ItemsSource = _overviewUnlocks;
        UnlockRecordsList.ItemsSource = _unlockVms;
        UsageDetailList.ItemsSource = _usageVms;
        CategoryTotalsList.ItemsSource = _categoryTotals;
        AppCategoryLimitsList.ItemsSource = _categoryLimitVms;
        SiteCategoryLimitsList.ItemsSource = _categoryLimitVms;
        HistoryDaysList.ItemsSource = _historyDays;
        HistoryMonthDaysList.ItemsSource = _historyMonthDays;
        HistoryMonthCategoryList.ItemsSource = _historyMonthCategories;
        HistoryMonthServiceList.ItemsSource = _historyMonthServices;
        HistoryServiceList.ItemsSource = _historyServices;
        HistoryCategoryList.ItemsSource = _historyCategories;
        ReviewHighlightsList.ItemsSource = _reviewHighlights;
        ReviewImprovementsList.ItemsSource = _reviewImprovements;
        ReviewSuggestionList.ItemsSource = _reviewSuggestionVms;
        CategoryManagerList.ItemsSource = _categoryManagerVms;
        NightCategoriesList.ItemsSource = _nightCategoryVms;
        NightRulesList.ItemsSource = _nightRuleVms;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshDashboard();
    }

    public void ShowSection(string section)
    {
        SelectNav(section);
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        // A brief topmost toggle brings the window above other apps without keeping it pinned.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>Development diagnostics: switches section without activating the window.</summary>
    internal void NavigateForTour(string section) => SelectNav(section);

    /// <summary>Development diagnostics: open the monthly history view for a specific month.</summary>
    internal void ShowHistoryMonthForTour(DateTime month)
    {
        var first = new DateTime(month.Year, month.Month, 1);
        _historyMode = "month";
        _historyMonth = first;
        _historySelectedDate = null;
        if (HistoryModeMonth.IsChecked != true) HistoryModeMonth.IsChecked = true;
        _historyMonth = first;
        _historySelectedDate = null;
        _historySignature = "";
        _historyDetailSignature = "";
        _historyMonthSignature = "";
        RefreshDashboard();
    }

    private void SelectNav(string section)
    {
        var target = section switch
        {
            "history" => NavHistory,
            "review" => NavReview,
            "apps" => NavApps,
            "sites" => NavSites,
            "night" => NavNight,
            "unlocks" => NavUnlocks,
            "settings" => NavSettings,
            _ => NavOverview,
        };
        section = section == "history" || section == "review" || section == "apps" || section == "sites" || section == "night" || section == "unlocks" || section == "settings" ? section : "overview";
        if (target.IsChecked == true) ApplySection(section);
        else target.IsChecked = true;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (ReferenceEquals(sender, NavApps)) ApplySection("apps");
        else if (ReferenceEquals(sender, NavHistory)) ApplySection("history");
        else if (ReferenceEquals(sender, NavReview)) ApplySection("review");
        else if (ReferenceEquals(sender, NavSites)) ApplySection("sites");
        else if (ReferenceEquals(sender, NavNight)) ApplySection("night");
        else if (ReferenceEquals(sender, NavUnlocks)) ApplySection("unlocks");
        else if (ReferenceEquals(sender, NavSettings)) ApplySection("settings");
        else ApplySection("overview");
    }

    private void ApplySection(string section)
    {
        _currentSection = section;
        OverviewPanel.Visibility = section == "overview" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPanel.Visibility = section == "history" ? Visibility.Visible : Visibility.Collapsed;
        ReviewPanel.Visibility = section == "review" ? Visibility.Visible : Visibility.Collapsed;
        AppRulesPanel.Visibility = section == "apps" ? Visibility.Visible : Visibility.Collapsed;
        SiteRulesPanel.Visibility = section == "sites" ? Visibility.Visible : Visibility.Collapsed;
        NightPanel.Visibility = section == "night" ? Visibility.Visible : Visibility.Collapsed;
        UnlockPanel.Visibility = section == "unlocks" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = section == "settings" ? Visibility.Visible : Visibility.Collapsed;
        switch (section)
        {
            case "history":
                PageTitle.Text = "历史用量";
                PageSubtitle.Text = "近 7 天与月度节奏，和每一天的细节。";
                break;
            case "review":
                PageTitle.Text = "AI 复盘";
                PageSubtitle.Text = "每周/每月，让 AI 帮你看清时间花在哪里。";
                break;
            case "apps":
                PageTitle.Text = "应用规则";
                PageSubtitle.Text = "给容易失控的程序设一条边界。";
                break;
            case "sites":
                PageTitle.Text = "网站规则";
                PageSubtitle.Text = "浏览器里的时间，也算数。";
                break;
            case "night":
                PageTitle.Text = "统一夜间禁用";
                PageSubtitle.Text = "受管的软件和网站，按你选定的范围到点休息。";
                LoadNightFields();
                break;
            case "unlocks":
                PageTitle.Text = "解锁记录";
                PageSubtitle.Text = "每一次破例都留下理由；可搜索、筛选并导出 CSV。";
                break;
            case "settings":
                PageTitle.Text = "设置";
                PageSubtitle.Text = "解锁成本、本机接口配对、开机自启与本地数据。";
                LoadSettingsFields();
                break;
            default:
                PageTitle.Text = "总览";
                PageSubtitle.Text = "今天的状态，一眼看清。";
                break;
        }
        ContentScroll.ScrollToTop();
        RefreshDashboard();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        _timer.Start();
        ApplySection(_currentSection);
        if (!_warningShown && !string.IsNullOrWhiteSpace(_service.LoadWarning))
        {
            _warningShown = true;
            var warning = _service.LoadWarning;
            Dispatcher.BeginInvoke(new Action(() =>
                MessageBox.Show(this, warning, "锚点 · 数据与安全提示", MessageBoxButton.OK, MessageBoxImage.Information)));
        }
        if (_app.StartMinimized)
        {
            // Auto-start (or --minimized) lives in the tray from the beginning.
            Opacity = 1;
            Hide();
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_app.IsExiting) return;
        e.Cancel = true;
        Hide();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* releasing the mouse mid-drag is harmless */ }
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();

    private void ManageRules_Click(object sender, RoutedEventArgs e) => SelectNav("apps");

    private void GoUnlockSettings_Click(object sender, RoutedEventArgs e) => SelectNav("settings");

    // ------------------------------------------------------------------ refresh

    private void RefreshDashboard()
    {
        try
        {
            var cfg = _service.Config;
            var usage = _service.Usage;
            var now = _service.Now;
            DateText.Text = now.ToString("M月d日 dddd", CultureInfo.GetCultureInfo("zh-CN"));
            RefreshPendingRelaxationBanner();
            RefreshPendingExitBanner();

            SyncCategoryOptions(cfg);
            SyncCategoryLimitEditor(cfg, usage);
            SyncCategoryManager(cfg);
            SyncAppRules(cfg, usage, now);
            SyncSiteRules(cfg, usage, now);
            SyncActiveRules();
            SyncUsageReport(cfg, usage);
            if (_currentSection == "history") RefreshHistory(cfg, usage);
            if (_currentSection == "review") RefreshReview(cfg, usage, now);
            if (_currentSection == "overview") RefreshReviewReminder(now);
            if (_currentSection == "unlocks") RefreshUnlockRecords(usage, now);
            if (_currentSection == "settings")
            {
                UpdatePairingCountdown();
                RefreshPairingList();
            }

            var appTotal = cfg.AppRules
                .Select(r => RuleEvaluator.NormalizeProcessName(r.ProcessName))
                .Where(p => p.Length > 0).Distinct()
                .Sum(p => GetSeconds(usage.AppSeconds, p));
            var siteTotal = cfg.SiteRules
                .Select(r => RuleEvaluator.NormalizeDomain(r.Domain))
                .Where(d => d.Length > 0).Distinct()
                .Sum(d => GetSeconds(usage.SiteSeconds, d));
            StatAppTime.Text = FormatStat(appTotal);
            StatAppTime.FontSize = StatAppTime.Text.Length > 7 ? 22 : 26;
            StatAppSub.Text = $"{cfg.AppRules.Count(r => r.Enabled)} 条规则启用中";
            StatSiteTime.Text = FormatStat(siteTotal);
            StatSiteTime.FontSize = StatSiteTime.Text.Length > 7 ? 22 : 26;
            StatSiteSub.Text = $"{cfg.SiteRules.Count(r => r.Enabled)} 条规则启用中";
            var tickets = _service.TicketsRemaining;
            StatTickets.Text = tickets.ToString();
            StatTicketsSub.Text = $"每天 {cfg.UnlockTicketsPerDay} 张 · 单次最多 {cfg.UnlockDurationMinutes} 分钟";
            StatBlocks.Text = usage.BlocksToday.ToString();

            AppRulesSummary.Text = $"共 {cfg.AppRules.Count} 条 · {cfg.AppRules.Count(r => r.Enabled)} 条启用中";
            SiteRulesSummary.Text = $"共 {cfg.SiteRules.Count} 条 · {cfg.SiteRules.Count(r => r.Enabled)} 条启用中";
            AppRulesEmpty.Visibility = cfg.AppRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SiteRulesEmpty.Visibility = cfg.SiteRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var night = cfg.NightLock ?? new NightLockConfig();
            var nightIncludesRuleless = night.IncludeRuleless;
            var nightLine = night.Enabled
                ? $"统一夜间禁用：已开启（每天 {night.Start}–{night.End}）—— 时段内{(nightIncludesRuleless ? "范围内的已启用规则以及已分类未设限对象" : "已启用的规则")}都会被拦截，AI 协商并接受报价或普通解锁券扣券后才可临时继续，分钟数到点或时段结束后按规则重新判断。"
                : "统一夜间禁用：未开启。";
            var aiLine = cfg.Ai is not null && cfg.Ai.Enabled
                ? $"AI 审核：已开启（{cfg.Ai.Model}，最多 {Math.Clamp(cfg.Ai.MaxRounds, 1, 10)} 轮协商）—— 你写理由和期望时长，AI 给出报价、还价或拒绝；接受报价并消耗一张券才解锁，本次时长按 AI 最终报价（1–{cfg.UnlockDurationMinutes} 分钟）到点重新拦截；AI 不可用时{(cfg.Ai.AllowWhenUnavailable ? $"提出最多 {Math.Clamp(cfg.Ai.FallbackUnlockMinutes, 1, 30)} 分钟的备用报价" : "暂停解锁且不扣券")}。"
                : "AI 审核：未开启 —— 理由非空、倒计时结束且有券即可通过。";
            UnlockPolicyText.Text =
                $"每天 {cfg.UnlockTicketsPerDay} 张 · 使用前等待 {cfg.UnlockWaitSeconds} 秒 · 单次解锁最多 {cfg.UnlockDurationMinutes} 分钟\n" +
                $"今天还剩 {tickets} 张。解锁期间时长照常累计，时间到了会重新拦截；程序重启后，已生效的解锁也不会丢。\n" +
                "默认显示今天的记录；可在上方按时间范围回看近 7 天、近 30 天或全部历史，更早的记录保存在数据目录 usage 文件夹的每日文件里。\n" +
                nightLine + "\n" + aiLine;

            SyncUnlockRecords(usage);
            UpdateNightHero(cfg, now);

            DataDirBox.Text = _service.RootDir;
            DataFilesHint.Text = $"今日文件：usage-{usage.Date}.json · 规则与设置：config.json";
            if (_app.ServerRunning)
            {
                ApiStatusText.Text = "运行中 · http://127.0.0.1:18731";
                ApiStatusText.Foreground = (Brush)FindResource("SuccessBrush");
            }
            else
            {
                ApiStatusText.Text = "未启动 · " + (_app.ServerError ?? "未知原因");
                ApiStatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
            UpdateExtensionConnectionStatus();
        }
        catch (Exception ex)
        {
            AppLog.Write("RefreshDashboard failed: " + ex);
        }
    }

    private void RefreshPendingRelaxationBanner()
    {
        var seconds = _service.PendingRelaxationSecondsRemaining;
        if (seconds is null)
        {
            PendingRelaxationBanner.Visibility = Visibility.Collapsed;
            return;
        }
        PendingRelaxationBanner.Visibility = Visibility.Visible;
        var remaining = seconds.Value;
        var when = remaining >= 60
            ? $"约 {Math.Ceiling(remaining / 60.0):0} 分钟后生效"
            : $"约 {remaining} 秒后生效";
        PendingRelaxationText.Text = $"已提交放宽保护的修改，将在{when}（冷却期内收紧保护、调整提醒等不改弱限制的操作仍立即生效）。";
    }

    private void CancelPendingRelaxation_Click(object sender, RoutedEventArgs e)
    {
        var cancelled = _service.CancelPendingRelaxation();
        AppLog.Write(cancelled ? "pending relaxation cancelled" : "cancel pending relaxation: none");
        RefreshDashboard();
    }

    private void RefreshPendingExitBanner()
    {
        var seconds = _app.ScheduledExitSecondsRemaining;
        if (seconds is null)
        {
            PendingExitBanner.Visibility = Visibility.Collapsed;
            return;
        }
        PendingExitBanner.Visibility = Visibility.Visible;
        var minutes = Math.Max(1, (int)Math.Ceiling(seconds.Value / 60.0));
        PendingExitText.Text = $"已安排约 {minutes} 分钟后退出锚点；在这之前应用和网站保护仍然有效。";
    }

    private void CancelScheduledExit_Click(object sender, RoutedEventArgs e)
    {
        _app.CancelScheduledExit();
        RefreshDashboard();
    }

    private void NotifyRelaxationQueued()
    {
        MessageBox.Show(this,
            "这是放宽保护的修改，已进入 15 分钟冷却，暂时仍按原设置运行。\n\n窗口顶部的提示条会显示剩余时间，也可以点「取消待生效修改」。冷却期内收紧保护立即生效；再次放宽会重新计算 15 分钟。",
            "锚点 · 放宽保护需要冷却", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void UpdateExtensionConnectionStatus()
    {
        try
        {
            if (_app.IsTourMode)
            {
                ExtensionStatusCard.Visibility = Visibility.Collapsed;
                return;
            }
            if (!_app.ServerRunning)
            {
                ExtensionStatusDot.Fill = (Brush)FindResource("DangerBrush");
                ExtensionStatusText.Text = "本机接口未运行，浏览器扩展无法连接：" + (_app.ServerError ?? "未知原因") +
                                          "。网站规则当前不会生效；请关闭占用 127.0.0.1:18731 的程序后重启锚点。";
                ExtensionStatusCard.Visibility = Visibility.Visible;
                return;
            }
            var pairedCount = _app.Server?.PairedClients.Count ?? 0;
            if (pairedCount == 0)
            {
                ExtensionStatusDot.Fill = (Brush)FindResource("AmberBrush");
                ExtensionStatusText.Text = "还没有配对任何浏览器扩展。请到「设置 → 本机接口与浏览器配对」生成配对串，复制后粘贴到浏览器扩展弹窗导入；完成前网站规则不会生效。";
                ExtensionStatusCard.Visibility = Visibility.Visible;
                return;
            }
            var seen = _app.ExtensionLastSeenUtc;
            if (seen is null)
            {
                ExtensionStatusDot.Fill = (Brush)FindResource("AmberBrush");
                ExtensionStatusText.Text = "已配对浏览器扩展，但尚未收到带签名的连接。请重新加载扩展，并在弹窗中确认已配对、锚点正在运行；否则网站规则不会生效。";
                ExtensionStatusCard.Visibility = Visibility.Visible;
                return;
            }
            var age = DateTime.UtcNow - seen.Value;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            if (age.TotalMinutes >= 5)
            {
                var ageText = age.TotalMinutes < 60
                    ? $"{(int)age.TotalMinutes} 分钟"
                    : $"{(int)age.TotalHours} 小时";
                ExtensionStatusDot.Fill = (Brush)FindResource("AmberBrush");
                ExtensionStatusText.Text = $"已经 {ageText}没有收到浏览器扩展的请求。如果浏览器未运行、扩展被停用或当前在未适配的无痕窗口里，网站规则当前不会生效。";
                ExtensionStatusCard.Visibility = Visibility.Visible;
                return;
            }
            ExtensionStatusCard.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            AppLog.Write("update extension status failed: " + ex.Message);
        }
    }

    private void SyncAppRules(AnchorConfig cfg, DailyUsage usage, DateTime now)
    {
        var validIds = new HashSet<string>(cfg.AppRules.Select(r => r.Id));
        for (var i = _appVms.Count - 1; i >= 0; i--)
            if (!validIds.Contains(_appVms[i].Id)) _appVms.RemoveAt(i);

        foreach (var rule in cfg.AppRules)
        {
            var vm = _appVms.FirstOrDefault(v => v.Id == rule.Id);
            if (vm is null)
            {
                vm = new RuleVm(rule.Id, isSite: false, OnRuleToggleRequested);
                _appVms.Add(vm);
            }
            var hint = RuleEvaluator.NormalizeProcessName(rule.ProcessName);
            var display = string.IsNullOrWhiteSpace(rule.DisplayName) ? hint : rule.DisplayName!;
            var used = GetSeconds(usage.AppSeconds, hint);
            var decision = RuleEvaluator.EvaluateApp(cfg, usage, hint, now);
            if (rule.Enabled)
            {
                used = decision.UsedSeconds;
            }
            var limitForDisplay = rule.Enabled ? (decision.LimitSeconds > 0 ? decision.LimitSeconds / 60 : 0) : rule.DailyLimitMinutes;
            vm.UpdateFrom(display, hint, rule.Enabled, limitForDisplay,
                (IReadOnlyList<TimeWindow>?)rule.BlockedWindows ?? Array.Empty<TimeWindow>(), used, decision, now);
            vm.UpdateCategory(RuleEvaluator.GetCategoryForService(cfg, "app:" + hint));
        }
    }

    private void SyncSiteRules(AnchorConfig cfg, DailyUsage usage, DateTime now)
    {
        var validIds = new HashSet<string>(cfg.SiteRules.Select(r => r.Id));
        for (var i = _siteVms.Count - 1; i >= 0; i--)
            if (!validIds.Contains(_siteVms[i].Id)) _siteVms.RemoveAt(i);

        foreach (var rule in cfg.SiteRules)
        {
            var vm = _siteVms.FirstOrDefault(v => v.Id == rule.Id);
            if (vm is null)
            {
                vm = new RuleVm(rule.Id, isSite: true, OnRuleToggleRequested);
                _siteVms.Add(vm);
            }
            var hint = RuleEvaluator.NormalizeDomain(rule.Domain);
            var display = string.IsNullOrWhiteSpace(rule.DisplayName) ? hint : rule.DisplayName!;
            var used = GetSeconds(usage.SiteSeconds, hint);
            var decision = RuleEvaluator.EvaluateSite(cfg, usage, hint, now);
            if (rule.Enabled)
            {
                used = decision.UsedSeconds;
            }
            var limitForDisplay = rule.Enabled ? (decision.LimitSeconds > 0 ? decision.LimitSeconds / 60 : 0) : rule.DailyLimitMinutes;
            vm.UpdateFrom(display, hint, rule.Enabled, limitForDisplay,
                (IReadOnlyList<TimeWindow>?)rule.BlockedWindows ?? Array.Empty<TimeWindow>(), used, decision, now);
            vm.UpdateCategory(RuleEvaluator.GetCategoryForService(cfg, "site:" + hint));
        }
    }

    private void SyncActiveRules()
    {
        var desired = _appVms.Where(v => v.Enabled).Concat(_siteVms.Where(v => v.Enabled)).ToList();
        var same = desired.Count == _activeVms.Count && desired.Select(v => v.Id).SequenceEqual(_activeVms.Select(v => v.Id));
        if (!same)
        {
            _activeVms.Clear();
            foreach (var vm in desired) _activeVms.Add(vm);
        }
        ActiveRulesEmpty.Visibility = desired.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Dictionary<string, (Brush Background, Brush Foreground)> BadgeTints =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["学习"] = (FrozenBrush(18, 59, 58), FrozenBrush(127, 232, 216)),
            ["工作"] = (FrozenBrush(26, 45, 77), FrozenBrush(163, 196, 255)),
            ["娱乐"] = (FrozenBrush(58, 33, 72), FrozenBrush(242, 184, 255)),
            ["社交"] = (FrozenBrush(63, 46, 24), FrozenBrush(255, 213, 138)),
            ["游戏"] = (FrozenBrush(62, 32, 41), FrozenBrush(255, 166, 184)),
            ["其他"] = (FrozenBrush(36, 49, 61), FrozenBrush(184, 199, 213)),
        };

    private static readonly (Brush Background, Brush Foreground)[] BadgeFallbackTints = BadgeTints.Values.ToArray();

    private static (Brush Background, Brush Foreground) BadgeForCategory(string? category)
    {
        var name = (category ?? "").Trim();
        if (name.Length == 0 || name == "未分类") return BadgeTints["其他"];
        if (BadgeTints.TryGetValue(name, out var tint)) return tint;
        var hash = 0;
        foreach (var ch in name) hash = unchecked(hash * 31 + ch);
        return BadgeFallbackTints[(hash & 0x7FFFFFFF) % BadgeFallbackTints.Length];
    }

    private static string BadgeMonogram(string name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return "?";
        var first = trimmed[0];
        return char.IsLetterOrDigit(first) ? char.ToUpperInvariant(first).ToString() : "?";
    }

    /// <summary>Usage rows shown to the user: tracked time only, shell noise and Anchor's own time excluded.</summary>
    private static List<ServiceUsageInfo> DisplayUsageRows(AnchorConfig cfg, DailyUsage usage)
        => UsageDisplay.VisibleRows(cfg, usage);

    private static string DisplayUsageName(ServiceUsageInfo row)
        => UsageDisplay.NameOf(row);

    private static string FriendlyUsageName(string processName)
        => UsageDisplay.FriendlyName(processName);

    private static string UsageKindText(ServiceUsageInfo row, int categoryLimitMinutes)
    {
        var kind = row.KindLabel;
        if (row.GroupKey.Length > 0) kind += " · 同组已合并";
        if (!row.HasAppRule && !row.HasSiteRule) kind += " · 未设限";
        else if (!row.Enabled) kind += " · 规则未启用";
        else if (row.LimitMinutes > 0) kind += $" · 今日限额 {row.LimitMinutes} 分钟";
        else kind += " · 不限时长";
        if (categoryLimitMinutes > 0) kind += $" · 分类总限额 {categoryLimitMinutes} 分钟";
        return kind;
    }

    private void SyncCategoryOptions(AnchorConfig cfg)
    {
        var desired = new List<string> { "未分类" };
        void Add(string? raw)
        {
            var c = (raw ?? "").Trim();
            if (c.Length == 0 || c == "未分类") return;
            if (!desired.Any(d => string.Equals(d, c, StringComparison.OrdinalIgnoreCase))) desired.Add(c);
        }
        foreach (var c in cfg.UsageCategories ?? new List<string>()) Add(c);
        if (cfg.ServiceCategories is not null)
            foreach (var c in cfg.ServiceCategories.Values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)) Add(c);
        if (cfg.CategoryLimits is not null)
            foreach (var c in cfg.CategoryLimits.Keys.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)) Add(c);
        if (desired.SequenceEqual(_categoryOptions, StringComparer.Ordinal)) return;
        _categoryOptions.Clear();
        foreach (var c in desired) _categoryOptions.Add(c);
    }

    /// <summary>
    /// Keeps the category-total-limit chips on the app/site rule pages in sync with category usage. The editable
    /// limit text is refreshed from config only while the editor has no unsaved user edits, so the 500 ms
    /// dashboard tick never overwrites what is being typed.
    /// </summary>
    private void SyncCategoryLimitEditor(AnchorConfig cfg, DailyUsage usage)
    {
        var names = _categoryOptions.Where(c => c != "未分类").ToList();
        var usedByName = RuleEvaluator.BuildCategoryUsage(cfg, usage)
            .ToDictionary(c => c.Name, c => c.UsedSeconds, StringComparer.OrdinalIgnoreCase);
        var valid = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        for (var i = _categoryLimitVms.Count - 1; i >= 0; i--)
            if (!valid.Contains(_categoryLimitVms[i].Name)) _categoryLimitVms.RemoveAt(i);

        for (var idx = 0; idx < names.Count; idx++)
        {
            var name = names[idx];
            var vm = _categoryLimitVms.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            if (vm is null)
            {
                vm = new CategoryLimitVm(name, OnCategoryLimitEdited);
                _categoryLimitVms.Insert(Math.Min(idx, _categoryLimitVms.Count), vm);
            }
            else
            {
                var current = _categoryLimitVms.IndexOf(vm);
                if (current != idx) _categoryLimitVms.Move(current, idx);
            }
            usedByName.TryGetValue(name, out var usedSeconds);
            var limit = RuleEvaluator.GetCategoryLimitMinutes(cfg, name);
            vm.UpdateUsage(usedSeconds, limit);
            if (!_categoryLimitDirty) vm.SetFromConfig(limit);
        }
    }

    private void OnCategoryLimitEdited() 
    {
        _categoryLimitDirty = true;
        SetCategoryLimitStatus("有未保存的修改", "AmberBrush");
    }

    /// <summary>Keeps the settings category manager (one row per saved category) in sync with config and usage.</summary>
    private void SyncCategoryManager(AnchorConfig cfg)
    {
        var names = _categoryOptions.Where(c => c != "未分类").ToList();
        var rows = new List<CategoryManagerVm>();
        foreach (var name in names)
        {
            var services = RuleEvaluator.CountCategoryServices(cfg, name);
            var limit = RuleEvaluator.GetCategoryLimitMinutes(cfg, name);
            var bits = new List<string>
            {
                services > 0 ? $"{services} 个服务" : "暂无服务",
                limit > 0 ? $"每日总限额 {limit} 分钟" : "不限",
            };
            var listed = (cfg.UsageCategories ?? new List<string>())
                .Any(c => string.Equals((c ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (!listed) bits.Add("未列入分类列表");
            rows.Add(new CategoryManagerVm { Name = name, Detail = string.Join(" · ", bits) });
        }
        var signature = string.Join("\u001F", rows.Select(r => r.Name + "\u001E" + r.Detail));
        if (signature == _categoryManagerSignature && rows.Count == _categoryManagerVms.Count) return;
        _categoryManagerSignature = signature;
        _categoryManagerVms.Clear();
        foreach (var row in rows) _categoryManagerVms.Add(row);
        CategoryManagerEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<string> DistinctCategoryNames(IEnumerable<string?> raw)
    {
        var result = new List<string>();
        foreach (var value in raw)
        {
            var name = (value ?? "").Trim();
            if (name.Length == 0 || name == "未分类") continue;
            if (!result.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase))) result.Add(name);
        }
        return result;
    }

    /// <summary>Rewrites the two category text boxes from the saved config after a single-row rename/delete.</summary>
    private void RefreshCategorySettingsFields()
    {
        var cfg = _service.Config;
        UsageCategoriesBox.Text = string.Join(", ", cfg.UsageCategories ?? new List<string>());
        CategoryLimitsBox.Text = string.Join(Environment.NewLine,
            (cfg.CategoryLimits ?? new Dictionary<string, int>())
                .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => $"{p.Key}={p.Value}"));
    }

    private void ShowCategoryMessage(string text, bool ok)
    {
        UsageCategoriesSavedText.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush");
        UsageCategoriesSavedText.Text = text;
    }

    private void RenameCategory_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CategoryManagerVm vm) return;
        try
        {
            var cfg = _service.Config;
            var existing = DistinctCategoryNames(
                (cfg.UsageCategories ?? new List<string>())
                    .Concat((cfg.CategoryLimits ?? new Dictionary<string, int>()).Keys)
                    .Concat((cfg.ServiceCategories ?? new Dictionary<string, string>()).Values));
            var serviceCount = RuleEvaluator.CountCategoryServices(cfg, vm.Name);
            var limitMinutes = RuleEvaluator.GetCategoryLimitMinutes(cfg, vm.Name);
            var dialog = new CategoryRenameWindow(vm.Name, existing, serviceCount, limitMinutes) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            var newName = dialog.NewName;
            var ok = false;
            var error = "";
            var applied = _service.UpdateConfig(c => ok = RuleEvaluator.TryRenameCategory(c, vm.Name, newName, out error));
            if (!ok)
            {
                ShowCategoryMessage(string.IsNullOrWhiteSpace(error) ? "改名失败。" : error, false);
                RefreshDashboard();
                return;
            }
            if (!applied)
            {
                ShowCategoryMessage("已加入冷却：这次分类修改约 15 分钟后生效，当前仍按原设置运行。", true);
                RefreshDashboard();
                return;
            }
            var movedServices = RuleEvaluator.CountCategoryServices(_service.Config, newName);
            var movedLimit = RuleEvaluator.GetCategoryLimitMinutes(_service.Config, newName);
            RefreshCategorySettingsFields();
            _categoryLimitDirty = false; // the rule-page limit editor follows the new category names
            var parts = new List<string>();
            if (movedServices > 0) parts.Add($"{movedServices} 个服务已迁移");
            if (movedLimit > 0) parts.Add($"每日总限额 {movedLimit} 分钟已迁移");
            ShowCategoryMessage($"已把「{vm.Name}」改名为「{newName}」" + (parts.Count > 0 ? "：" + string.Join("、", parts) : "") + "。规则未改动", true);
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("rename category failed: " + ex);
            ShowCategoryMessage("改名失败：" + ex.Message, false);
        }
    }

    private void DeleteCategory_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CategoryManagerVm vm) return;
        try
        {
            var cfg = _service.Config;
            var listed = (cfg.UsageCategories ?? new List<string>())
                .Select(c => (c ?? "").Trim())
                .Where(c => c.Length > 0)
                .ToList();
            var inList = listed.Any(c => string.Equals(c, vm.Name, StringComparison.OrdinalIgnoreCase));
            if (inList && listed.Count <= 1)
            {
                ShowCategoryMessage("至少要保留一个分类（可以改名，但不能删掉列表里的最后一个分类）。", false);
                return;
            }
            var serviceCount = RuleEvaluator.CountCategoryServices(cfg, vm.Name);
            var limitMinutes = RuleEvaluator.GetCategoryLimitMinutes(cfg, vm.Name);
            var lines = new List<string> { $"确定删除分类「{vm.Name}」吗？", "" };
            if (serviceCount > 0)
                lines.Add($"· {serviceCount} 个归在这个分类的服务会回到「未分类」（之后仍可在使用明细里重新选择分类）");
            else
                lines.Add("· 目前没有服务归在这个分类");
            if (limitMinutes > 0)
                lines.Add($"· 这个分类的每日总限额 {limitMinutes} 分钟会被移除");
            if (!inList)
                lines.Add("· 这个分类本来就不在分类列表里，只会清理残留的服务归属/限额");
            lines.Add("· 应用规则、网站规则本身不会被删除，只是不再属于这个分类");
            lines.Add("");
            lines.Add("确定删除吗？");
            var answer = MessageBox.Show(this, string.Join(Environment.NewLine, lines), "锚点 · 删除分类",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            var ok = false;
            var affected = 0;
            var error = "";
            var applied = _service.UpdateConfig(c => ok = RuleEvaluator.TryDeleteCategory(c, vm.Name, out affected, out error));
            if (!ok)
            {
                ShowCategoryMessage(string.IsNullOrWhiteSpace(error) ? "删除失败。" : error, false);
                RefreshDashboard();
                return;
            }
            if (!applied)
            {
                ShowCategoryMessage("已加入冷却：删除分类约 15 分钟后生效，当前仍按原设置运行。", true);
                RefreshDashboard();
                return;
            }
            RefreshCategorySettingsFields();
            _categoryLimitDirty = false;
            ShowCategoryMessage($"已删除分类「{vm.Name}」" + (affected > 0 ? $"，{affected} 个服务回到未分类" : "") + "；规则未改动", true);
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("delete category failed: " + ex);
            ShowCategoryMessage("删除失败：" + ex.Message, false);
        }
    }

    private void SetCategoryLimitStatus(string text, string brushKey)
    {
        var brush = (Brush)FindResource(brushKey);
        if (AppCategoryLimitsSavedText is not null)
        {
            AppCategoryLimitsSavedText.Text = text;
            AppCategoryLimitsSavedText.Foreground = brush;
        }
        if (SiteCategoryLimitsSavedText is not null)
        {
            SiteCategoryLimitsSavedText.Text = text;
            SiteCategoryLimitsSavedText.Foreground = brush;
        }
    }

    private void SaveCategoryLimits_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var vm in _categoryLimitVms)
            {
                var text = (vm.LimitText ?? "").Trim();
                if (text.Length == 0) continue;
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) || minutes < 0 || minutes > 1440)
                {
                    SetCategoryLimitStatus($"「{vm.Name}」的限额需要是 0–1440 的整数（0 或留空表示不限）。", "DangerBrush");
                    return;
                }
                if (minutes > 0) limits[vm.Name] = minutes;
            }
            var applied = _service.UpdateConfig(cfg => cfg.CategoryLimits = limits);
            _categoryLimitDirty = false;
            RefreshDashboard();
            SetCategoryLimitStatus(applied ? "已保存分类总限额" : "已加入冷却：放宽总限额约 15 分钟后生效", "SuccessBrush");
        }
        catch (Exception ex)
        {
            AppLog.Write("save category limits failed: " + ex);
            SetCategoryLimitStatus("保存失败：" + ex.Message, "DangerBrush");
        }
    }

    /// <summary>
    /// Rebuilds the overview's daily-usage report: one row per merged service group or standalone tracked
    /// app/site (including ones with no rule or a disabled/unlimited rule), plus per-category totals.
    /// </summary>
    private void SyncUsageReport(AnchorConfig cfg, DailyUsage usage)
    {
        var rows = DisplayUsageRows(cfg, usage);

        SyncCategoryOptions(cfg);

        var desiredIds = rows.Select(r => r.ServiceId).ToList();
        for (var i = _usageVms.Count - 1; i >= 0; i--)
            if (!desiredIds.Contains(_usageVms[i].ServiceId, StringComparer.OrdinalIgnoreCase)) _usageVms.RemoveAt(i);

        for (var idx = 0; idx < rows.Count; idx++)
        {
            var row = rows[idx];
            var vm = _usageVms.FirstOrDefault(v => string.Equals(v.ServiceId, row.ServiceId, StringComparison.OrdinalIgnoreCase));
            if (vm is null)
            {
                vm = new UsageVm(row.ServiceId, _categoryOptions, null);
                _usageVms.Insert(Math.Min(idx, _usageVms.Count), vm);
            }
            else
            {
                var current = _usageVms.IndexOf(vm);
                if (current != idx) _usageVms.Move(current, idx);
            }
            var name = DisplayUsageName(row);
            vm.Update(name, UsageKindText(row, RuleEvaluator.GetCategoryLimitMinutes(cfg, row.Category)), row.UsedSeconds, row.Category);
            var (badgeBackground, badgeForeground) = BadgeForCategory(row.Category);
            vm.UpdateBadge(BadgeMonogram(name), badgeBackground, badgeForeground);
        }

        UsageDetailSummary.Text = rows.Count > 0 ? $"{rows.Count} 项 · 含未设限软件" : "";
        UsageDetailEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Same aggregation the guard uses for category limits, including that category's shared limit.
        var totals = RuleEvaluator.BuildCategoryUsage(cfg, usage);
        var signature = string.Join("|", totals.Select(t => $"{t.Name}={t.UsedSeconds}/{t.LimitMinutes}"));
        if (signature != _categoryTotalsSignature)
        {
            _categoryTotalsSignature = signature;
            _categoryTotals.Clear();
            foreach (var t in totals)
            {
                var limitSeconds = t.LimitMinutes * 60;
                var progressBrush = limitSeconds > 0 && t.UsedSeconds >= limitSeconds
                    ? (Brush)FindResource("DangerBrush")
                    : limitSeconds > 0 && t.UsedSeconds * 100 >= limitSeconds * 80
                        ? (Brush)FindResource("AmberBrush")
                        : (Brush)FindResource("AccentBrush");
                _categoryTotals.Add(new CategoryTotalVm
                {
                    Name = t.Name,
                    TimeText = t.LimitMinutes > 0
                        ? $"{RuleVm.FormatMinutes(t.UsedSeconds)} / {t.LimitMinutes} 分钟"
                        : RuleVm.FormatMinutes(t.UsedSeconds),
                    ProgressVisibility = limitSeconds > 0 ? Visibility.Visible : Visibility.Collapsed,
                    ProgressPercent = limitSeconds > 0 ? Math.Min(100, t.UsedSeconds * 100.0 / limitSeconds) : 0,
                    ProgressBrush = progressBrush,
                });
            }
        }
        var totalSeconds = totals.Sum(t => t.UsedSeconds);
        CategoryTotalsSummary.Text = totals.Count > 0 ? $"共 {totals.Count} 类 · 合计 {RuleVm.FormatMinutes(totalSeconds)}" : "";
        CategoryTotalsEmpty.Visibility = totals.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ history

    private void HistoryDay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not HistoryDayVm vm) return;
        _historySelectedDate = vm.Date.Date;
        RefreshDashboard();
    }

    private void RefreshHistory(AnchorConfig cfg, DailyUsage todayUsage)
    {
        var today = _service.Now.Date;
        if (_historyCacheDay != today)
        {
            _historyCacheDay = today;
            _historyPastCache.Clear();
            _historySignature = "";
            _historyDetailSignature = "";
            _historyMonthSignature = "";
        }
        var currentMonth = new DateTime(today.Year, today.Month, 1);
        if (_historyMonth == default || _historyMonth > currentMonth) _historyMonth = currentMonth;
        else _historyMonth = new DateTime(_historyMonth.Year, _historyMonth.Month, 1);
        // Keep the mode in sync even if a mode switch happened before the window was loaded.
        if (HistoryModeMonth.IsChecked == true) _historyMode = "month";
        else if (HistoryMode7.IsChecked == true) _historyMode = "7d";
        if (_historyMode == "month") RefreshHistoryMonth(cfg, todayUsage, today);
        else RefreshHistoryWeek(cfg, todayUsage, today);
    }

    private void HistoryMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        var mode = HistoryModeMonth.IsChecked == true ? "month" : "7d";
        if (mode == _historyMode) return;
        _historyMode = mode;
        if (mode == "month")
            _historyMonth = new DateTime(_service.Now.Year, _service.Now.Month, 1);
        _historySelectedDate = null;
        _historySignature = "";
        _historyDetailSignature = "";
        _historyMonthSignature = "";
        RefreshDashboard();
    }

    private void HistoryMonthPrev_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _historyMonth = new DateTime(_historyMonth.Year, _historyMonth.Month, 1).AddMonths(-1);
        _historySelectedDate = null;
        _historyMonthSignature = "";
        _historyDetailSignature = "";
        RefreshDashboard();
    }

    private void HistoryMonthNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        var currentMonth = new DateTime(_service.Now.Year, _service.Now.Month, 1);
        var month = new DateTime(_historyMonth.Year, _historyMonth.Month, 1);
        if (month >= currentMonth) return;
        _historyMonth = month.AddMonths(1);
        _historySelectedDate = null;
        _historyMonthSignature = "";
        _historyDetailSignature = "";
        RefreshDashboard();
    }

    private void HistoryMonthDay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not HistoryMonthDayVm vm || vm.Date == default) return;
        _historySelectedDate = vm.Date.Date;
        RefreshDashboard();
    }

    private DailyUsage? GetHistoryUsage(DateTime date, DateTime today, DailyUsage todayUsage)
    {
        if (date == today) return todayUsage;
        if (!_historyPastCache.TryGetValue(date, out var usage))
        {
            usage = _service.GetUsageForDate(date);
            _historyPastCache[date] = usage;
        }
        return usage;
    }

    private static Brush HistoryMonthCellBrush(int totalSeconds, int maxSeconds)
    {
        if (totalSeconds <= 0 || maxSeconds <= 0) return FrozenBrush(19, 31, 41);
        var ratio = Math.Clamp(totalSeconds / (double)maxSeconds, 0, 1);
        return FrozenBrush(
            (byte)Math.Round(19 + 6 * ratio),
            (byte)Math.Round(31 + 35 * ratio),
            (byte)Math.Round(41 + 30 * ratio));
    }

    private void RefreshHistoryMonth(AnchorConfig cfg, DailyUsage todayUsage, DateTime today)
    {
        var month = new DateTime(_historyMonth.Year, _historyMonth.Month, 1);
        var currentMonth = new DateTime(today.Year, today.Month, 1);
        if (month > currentMonth) month = currentMonth;
        _historyMonth = month;
        var (start, end) = UsagePeriodBuilder.MonthRange(month, today);
        if (end < start) end = start;
        var partial = UsagePeriodBuilder.IsPartialMonth(month, today);
        var byDate = new Dictionary<DateTime, DailyUsage?>();
        for (var date = start; date <= end; date = date.AddDays(1))
            byDate[date] = GetHistoryUsage(date, today, todayUsage);
        var report = UsagePeriodBuilder.Build(cfg, start, end, byDate, partial);

        HistoryWeekCard.Visibility = Visibility.Collapsed;
        HistoryMonthPanel.Visibility = Visibility.Visible;
        var monthLabel = UsagePeriodBuilder.MonthLabel(month);
        HistoryMonthLabel.Text = monthLabel;
        HistoryMonthNextButton.IsEnabled = month < currentMonth;
        HistoryTotalLabel.Text = $"{monthLabel}前台用时";
        HistoryAvgSub.Text = $"按有记录 {report.RecordedDays} 天平均";
        HistoryBestSub.Text = "所选月份中用时最多";
        HistoryTotalText.Text = RuleVm.FormatMinutes(report.TotalSeconds);
        HistoryAvgText.Text = RuleVm.FormatMinutes(report.DailyAverageSeconds);
        HistoryDaysText.Text = $"{report.ActiveDays} / {report.DayCount} 天";
        var best = report.Days.OrderByDescending(d => d.TotalSeconds).ThenBy(d => d.Date).FirstOrDefault();
        HistoryBestText.Text = best is not null && best.TotalSeconds > 0
            ? $"{best.Date.ToString("M/d", CultureInfo.InvariantCulture)} · {RuleVm.FormatMinutes(best.TotalSeconds)}"
            : "—";
        HistoryTrendSummary.Text = "";

        var selected = (_historySelectedDate ?? default).Date;
        if (selected < start || selected > end) selected = month == currentMonth ? today : end;
        _historySelectedDate = selected;

        var maxTotal = report.Days.Count == 0 ? 0 : report.Days.Max(d => d.TotalSeconds);
        var cells = new List<HistoryMonthDayVm>();
        var offset = ((int)start.DayOfWeek + 6) % 7;
        for (var i = 0; i < offset; i++)
            cells.Add(new HistoryMonthDayVm { CellVisibility = Visibility.Collapsed, DayForeground = Brushes.Transparent });
        foreach (var day in report.Days)
        {
            var hasFile = day.HasFile;
            var totalText = !hasFile ? "—" : day.TotalSeconds > 0 ? RuleVm.FormatMinutes(day.TotalSeconds) : "0 分钟";
            var note = day.Date == today ? "今天" : hasFile ? "" : "无记录";
            var tooltip = !hasFile
                ? $"{day.Date:M月d日}：没有记录到使用数据（没有记录不等于没有使用）"
                : $"{day.Date:M月d日}：前台 {RuleVm.FormatMinutes(day.TotalSeconds)}" +
                  (day.SiteSeconds > 0 ? $"（网站计时 {RuleVm.FormatMinutes(day.SiteSeconds)}，不另加）" : "");
            cells.Add(new HistoryMonthDayVm
            {
                Date = day.Date,
                DayLabel = day.Date.Day.ToString(CultureInfo.InvariantCulture),
                TotalText = totalText,
                NoteText = note,
                Tooltip = tooltip,
                IsSelected = day.Date == selected,
                CellBackground = HistoryMonthCellBrush(day.TotalSeconds, maxTotal),
                CellBorder = FrozenBrush(32, 49, 61),
                DayForeground = hasFile ? FrozenBrush(223, 235, 242) : FrozenBrush(116, 134, 148),
                DayFontWeight = day.Date == today ? FontWeights.Bold : FontWeights.SemiBold,
            });
        }
        var cellSignature = string.Join("|", cells.Select(c =>
            $"{c.Date:yyyyMMdd}:{c.DayLabel}:{c.TotalText}:{c.NoteText}:{c.IsSelected}:{c.CellVisibility}:{c.DayFontWeight}"));
        if (cellSignature != _historyMonthSignature)
        {
            _historyMonthSignature = cellSignature;
            _historyMonthDays.Clear();
            foreach (var cell in cells) _historyMonthDays.Add(cell);
        }

        var rangeNote = month == currentMonth
            ? $"本月至今（{start:M月d日}–{end:M月d日}）"
            : $"{monthLabel}（{start:M月d日}–{end:M月d日}）";
        var missingNote = report.MissingDates.Count > 0
            ? $" · 缺少 {report.MissingDates.Count} 天记录（没有记录不等于没有使用）"
            : "";
        var partialNote = partial ? " · 本月尚未结束，后续日期未计入" : "";
        HistoryMonthFootNote.Text = $"{rangeNote} · 有记录 {report.RecordedDays} / {report.DayCount} 天{missingNote}{partialNote}";

        _historyMonthCategories.Clear();
        foreach (var category in report.Categories.Where(c => c.UsedSeconds > 0))
        {
            _historyMonthCategories.Add(new HistoryCategoryVm
            {
                Name = category.Name,
                TimeText = RuleVm.FormatMinutes(category.UsedSeconds),
                SharePercent = report.TotalSeconds > 0 ? Math.Min(100, category.UsedSeconds * 100.0 / report.TotalSeconds) : 0,
                BarBrush = BadgeForCategory(category.Name).Foreground,
            });
        }
        _historyMonthServices.Clear();
        foreach (var service in report.Services.Where(s => s.UsedSeconds > 0).Take(10))
        {
            var name = service.Name;
            var kind = service.KindLabel + (service.GroupKey.Length > 0 ? " · 同组已合并" : "") + $" · 本期 {service.DaysUsed} 天";
            if (service.LimitHitDays > 0) kind += $" · 触顶 {service.LimitHitDays} 天";
            var (badgeBackground, badgeForeground) = BadgeForCategory(service.Category);
            _historyMonthServices.Add(new HistoryServiceVm
            {
                Name = name,
                KindText = kind,
                TimeText = RuleVm.FormatMinutes(service.UsedSeconds),
                BadgeText = BadgeMonogram(name),
                BadgeBackground = badgeBackground,
                BadgeForeground = badgeForeground,
            });
        }
        HistoryMonthCategoryEmpty.Visibility = _historyMonthCategories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryMonthServiceEmpty.Visibility = _historyMonthServices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryMonthOverviewSub.Text = $"{monthLabel}{(partial ? "（至今）" : "")} · 分类与前台用时排行";
        HistoryMonthTotalInline.Text = report.TotalSeconds > 0 ? $"前台合计 {RuleVm.FormatMinutes(report.TotalSeconds)}" : "";

        var selectedUsage = GetHistoryUsage(selected, today, todayUsage);
        var rows = selectedUsage is null ? new List<ServiceUsageInfo>() : DisplayUsageRows(cfg, selectedUsage);
        var site = rows.Sum(r => r.SiteUsedSeconds);
        var app = rows.Sum(r => r.AppUsedSeconds);
        RefreshHistoryDetail(cfg, selected, selectedUsage, rows, app, site, app);
    }

    /// <summary>
    /// Builds the 7-day trend and the selected day's detail. Past days come from their usage files (loaded once
    /// and cached until the local day rolls over); today uses the live snapshot. Historical files are never written.
    /// </summary>
    private void RefreshHistoryWeek(AnchorConfig cfg, DailyUsage todayUsage, DateTime today)
    {
        var selected = (_historySelectedDate ?? today).Date;
        if (selected > today || selected < today.AddDays(-6)) selected = today;
        _historySelectedDate = selected;
        HistoryWeekCard.Visibility = Visibility.Visible;
        HistoryMonthPanel.Visibility = Visibility.Collapsed;
        HistoryTotalLabel.Text = "近 7 天前台用时";
        HistoryBestSub.Text = "近 7 天中用时最多";

        var stats = new List<(DateTime Date, DailyUsage? Usage, List<ServiceUsageInfo> Rows, int App, int Site, int Total)>();
        for (var i = 6; i >= 0; i--)
        {
            var date = today.AddDays(-i);
            var usage = GetHistoryUsage(date, today, todayUsage);
            var rows = usage is null ? new List<ServiceUsageInfo>() : DisplayUsageRows(cfg, usage);
            var app = rows.Sum(r => r.AppUsedSeconds);
            var site = rows.Sum(r => r.SiteUsedSeconds);
            stats.Add((date, usage, rows, app, site, app));
        }

        var maxTotal = stats.Count == 0 ? 0 : stats.Max(s => s.Total);
        const double chartHeight = 130;
        var dayVms = stats.Select(s => new HistoryDayVm
        {
            Date = s.Date,
            DateLabel = s.Date.ToString("M/d", CultureInfo.InvariantCulture),
            WeekLabel = s.Date == today ? "今天" : s.Date.ToString("ddd", CultureInfo.GetCultureInfo("zh-CN")),
            TotalText = s.Total > 0 ? RuleVm.FormatMinutes(s.Total) : "—",
            // Website seconds are a subset of foreground browser time. Stack an app-only remainder plus
            // the site portion so the bar height equals the foreground total instead of double-counting it.
            AppBarHeight = maxTotal > 0 && s.App > 0
                ? Math.Max(3, Math.Max(0, s.App - Math.Min(s.Site, s.App)) * chartHeight / maxTotal)
                : 0,
            SiteBarHeight = maxTotal > 0 && s.App > 0
                ? Math.Max(3, Math.Min(s.Site, s.App) * chartHeight / maxTotal)
                : 0,
            AppBarVisibility = s.App - Math.Min(s.Site, s.App) > 0 ? Visibility.Visible : Visibility.Collapsed,
            SiteBarVisibility = s.App > 0 && Math.Min(s.Site, s.App) > 0 ? Visibility.Visible : Visibility.Collapsed,
            IsSelected = s.Date == selected,
        }).ToList();
        var signature = string.Join("|", dayVms.Select(v => $"{v.Date:yyyyMMdd}:{v.TotalText}:{v.AppBarHeight:0.#}:{v.SiteBarHeight:0.#}:{v.IsSelected}"));
        if (signature != _historySignature)
        {
            _historySignature = signature;
            _historyDays.Clear();
            foreach (var vm in dayVms) _historyDays.Add(vm);
        }

        var total7 = stats.Sum(s => s.Total);
        var site7 = stats.Sum(s => s.Site);
        var recordedWithFile = stats.Count(s => s.Usage is not null);
        var usedDays = stats.Count(s => s.Total > 0);
        var best = stats.OrderByDescending(s => s.Total).ThenBy(s => s.Date).FirstOrDefault();
        HistoryTotalText.Text = RuleVm.FormatMinutes(total7);
        HistoryAvgSub.Text = $"按有记录 {recordedWithFile} 天平均";
        HistoryAvgText.Text = RuleVm.FormatMinutes(recordedWithFile > 0 ? total7 / recordedWithFile : 0);
        HistoryDaysText.Text = $"{usedDays} / 7 天";
        HistoryBestText.Text = best.Total > 0
            ? $"{best.Date.ToString("M/d", CultureInfo.InvariantCulture)} · {RuleVm.FormatMinutes(best.Total)}"
            : "—";
        HistoryTrendSummary.Text = total7 > 0 || site7 > 0
            ? $"前台 {RuleVm.FormatMinutes(total7)} · 网站计时 {RuleVm.FormatMinutes(site7)}"
            : "";

        var sel = stats.FirstOrDefault(s => s.Date == selected);
        if (sel.Date == default) sel = stats[^1];
        RefreshHistoryDetail(cfg, sel.Date, sel.Usage, sel.Rows, sel.App, sel.Site, sel.Total);
    }

    private void RefreshHistoryDetail(AnchorConfig cfg, DateTime date, DailyUsage? usage,
        List<ServiceUsageInfo> rows, int appSeconds, int siteSeconds, int totalSeconds)
    {
        HistoryDetailDate.Text = date.ToString("M月d日 dddd", CultureInfo.GetCultureInfo("zh-CN"));
        var blocks = usage?.BlocksToday ?? 0;
        var unlocks = usage?.Unlocks.Count ?? 0;
        HistoryDetailSub.Text = $"前台 {RuleVm.FormatMinutes(appSeconds)} · 网站计时 {RuleVm.FormatMinutes(siteSeconds)} · 拦截 {blocks} 次 · 解锁 {unlocks} 次";
        HistoryDetailSummary.Text = totalSeconds > 0 ? $"前台合计 {RuleVm.FormatMinutes(totalSeconds)}" : "";
        var hasData = rows.Count > 0;
        HistoryDetailBody.Visibility = hasData ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmptyText.Visibility = hasData ? Visibility.Collapsed : Visibility.Visible;

        var detailSignature = $"{date:yyyyMMdd}|{blocks}|{unlocks}|" + string.Join("|", rows.Select(r =>
            $"{r.ServiceId}:{r.UsedSeconds}:{r.AppUsedSeconds}:{r.SiteUsedSeconds}:{r.Category}"));
        if (detailSignature == _historyDetailSignature) return;
        _historyDetailSignature = detailSignature;
        _historyServices.Clear();
        _historyCategories.Clear();
        foreach (var row in rows)
        {
            var name = DisplayUsageName(row);
            var (badgeBackground, badgeForeground) = BadgeForCategory(row.Category);
            _historyServices.Add(new HistoryServiceVm
            {
                Name = name,
                KindText = row.KindLabel + (row.GroupKey.Length > 0 ? " · 同组已合并" : ""),
                TimeText = RuleVm.FormatMinutes(row.UsedSeconds),
                BadgeText = BadgeMonogram(name),
                BadgeBackground = badgeBackground,
                BadgeForeground = badgeForeground,
            });
        }
        if (usage is not null)
        {
            foreach (var cat in RuleEvaluator.BuildCategoryUsage(cfg, usage))
            {
                _historyCategories.Add(new HistoryCategoryVm
                {
                    Name = cat.Name,
                    TimeText = RuleVm.FormatMinutes(cat.UsedSeconds),
                    SharePercent = totalSeconds > 0 ? Math.Min(100, cat.UsedSeconds * 100.0 / totalSeconds) : 0,
                    BarBrush = BadgeForCategory(cat.Name).Foreground,
                });
            }
        }
        HistoryCategoryEmpty.Visibility = _historyCategories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryServiceEmpty.Visibility = _historyServices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ AI review

    private sealed class ReviewPeriodInfo
    {
        public DateTime Start { get; init; }
        public DateTime End { get; init; }
        public DateTime PreviousStart { get; init; }
        public DateTime PreviousEnd { get; init; }
        public bool Partial { get; init; }
        public string Label { get; init; } = "";
        public string PreviousLabel { get; init; } = "";
        public string RangeText { get; init; } = "";
        public string Title { get; init; } = "";
        public string Intro { get; init; } = "";
    }

    private void InvalidateReviewCache()
    {
        _reviewReminderCacheDay = DateTime.MinValue;
        _reviewReminderPending = null;
        _reviewLoadedKey = "";
        _reviewCachedReview = null;
        _reviewContentSignature = "";
    }

    private DateTime? GetPendingWeeklyReview(DateTime now)
    {
        var cfg = _service.Config;
        if (cfg.Ai?.ReviewEnabled != true) return null;
        if (_reviewReminderCacheDay != now.Date)
        {
            _reviewReminderCacheDay = now.Date;
            _reviewReminderPending = _service.PendingWeeklyReview(now);
        }
        return _reviewReminderPending;
    }

    private void RefreshReviewReminder(DateTime now)
    {
        var pending = GetPendingWeeklyReview(now);
        if (pending is null)
        {
            ReviewReminderBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var start = pending.Value.Date;
        var end = start.AddDays(6);
        ReviewReminderText.Text = $"上周（{start:M月d日}–{end:M月d日}）的用量与解锁记录已准备好。打开「复盘」，由你决定是否生成。";
        ReviewReminderBanner.Visibility = Visibility.Visible;
    }

    private void ReviewReminderGo_Click(object sender, RoutedEventArgs e) => SelectNav("review");

    private void ReviewOpenSettings_Click(object sender, RoutedEventArgs e) => SelectNav("settings");

    private void ReviewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        var mode = ReviewMonthMode.IsChecked == true ? "month" : "week";
        if (mode == _reviewMode) return;
        _reviewMode = mode;
        _reviewStatusMessage = "";
        _reviewStatusOk = true;
        _reviewLoadedKey = "";
        _reviewCachedReview = null;
        _reviewContentSignature = "";
        RefreshDashboard();
    }

    private void ReviewMonthPrev_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _reviewMonth = new DateTime(_reviewMonth.Year, _reviewMonth.Month, 1).AddMonths(-1);
        _reviewStatusMessage = "";
        _reviewLoadedKey = "";
        _reviewCachedReview = null;
        _reviewContentSignature = "";
        RefreshDashboard();
    }

    private void ReviewMonthNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        var currentMonth = new DateTime(_service.Now.Year, _service.Now.Month, 1);
        var month = new DateTime(_reviewMonth.Year, _reviewMonth.Month, 1);
        if (month >= currentMonth) return;
        _reviewMonth = month.AddMonths(1);
        _reviewStatusMessage = "";
        _reviewLoadedKey = "";
        _reviewCachedReview = null;
        _reviewContentSignature = "";
        RefreshDashboard();
    }

    private ReviewPeriodInfo GetReviewPeriod(DateTime now)
    {
        var today = now.Date;
        if (_reviewMode == "week")
        {
            var (start, end) = UsagePeriodBuilder.LastCompletedWeek(today);
            var (prevStart, prevEnd) = UsagePeriodBuilder.PreviousRange("week", start, end);
            return new ReviewPeriodInfo
            {
                Start = start, End = end, PreviousStart = prevStart, PreviousEnd = prevEnd, Partial = false,
                Label = UsagePeriodBuilder.RangeLabel(start, end),
                PreviousLabel = $"上一周（{prevStart:M月d日}–{prevEnd:M月d日}）",
                RangeText = $"{start:yyyy-MM-dd} 至 {end:yyyy-MM-dd} · 自然周（周一至周日）",
                Title = $"上周复盘 · {start:M月d日}–{end:M月d日}",
                Intro = "每周一之后，可以复盘上一个完整自然周（周一至周日）。由你点击生成；锚点不会自动把数据发给 AI。",
            };
        }

        var currentMonth = new DateTime(today.Year, today.Month, 1);
        var month = new DateTime(_reviewMonth.Year, _reviewMonth.Month, 1);
        if (month > currentMonth) month = currentMonth;
        _reviewMonth = month;
        var (monthStart, monthEnd) = UsagePeriodBuilder.MonthRange(month, today);
        var partial = UsagePeriodBuilder.IsPartialMonth(month, today);
        var (prevMStart, prevMEnd) = UsagePeriodBuilder.PreviousRange("month", monthStart, monthEnd);
        var label = $"{month:yyyy年M月}{(partial ? "（至今）" : "")}";
        return new ReviewPeriodInfo
        {
            Start = monthStart, End = monthEnd, PreviousStart = prevMStart, PreviousEnd = prevMEnd, Partial = partial,
            Label = label,
            PreviousLabel = partial
                ? $"上月同期（{prevMStart:M月d日}–{prevMEnd:M月d日}）"
                : $"上月（{prevMStart:M月d日}–{prevMEnd:M月d日}）",
            RangeText = $"{monthStart:yyyy-MM-dd} 至 {monthEnd:yyyy-MM-dd} · 自然月" + (partial ? "（本月尚未结束，统计到今日）" : ""),
            Title = $"{month:yyyy年M月}复盘{(partial ? "（至今）" : "")}",
            Intro = partial
                ? "按自然月复盘；本月只统计到今天，不会把未来日期算作缺失。由你点击生成；锚点不会自动把数据发给 AI。"
                : "按自然月复盘。由你点击生成；锚点不会自动把数据发给 AI。",
        };
    }

    private DailyUsage? GetReviewUsage(DateTime date, DateTime today, DailyUsage todayUsage)
    {
        if (date == today) return todayUsage;
        if (!_reviewPastCache.TryGetValue(date, out var usage))
        {
            usage = _service.GetUsageForDate(date);
            _reviewPastCache[date] = usage;
        }
        return usage;
    }

    private UsagePeriodReport BuildReviewReport(AnchorConfig cfg, DateTime start, DateTime end, DateTime today,
        DailyUsage todayUsage, bool partial)
    {
        var byDate = new Dictionary<DateTime, DailyUsage?>();
        for (var date = start; date <= end; date = date.AddDays(1))
            byDate[date] = GetReviewUsage(date, today, todayUsage);
        return UsagePeriodBuilder.Build(cfg, start, end, byDate, partial);
    }

    private void RefreshReview(AnchorConfig cfg, DailyUsage todayUsage, DateTime now)
    {
        var today = now.Date;
        if (_reviewCacheDay != today)
        {
            _reviewCacheDay = today;
            _reviewPastCache.Clear();
        }
        if (ReviewMonthMode.IsChecked == true) _reviewMode = "month";
        else if (ReviewWeekMode.IsChecked == true) _reviewMode = "week";
        var period = GetReviewPeriod(now);
        var current = BuildReviewReport(cfg, period.Start, period.End, today, todayUsage, period.Partial);
        var previous = BuildReviewReport(cfg, period.PreviousStart, period.PreviousEnd, today, todayUsage, false);
        var reviewEnabled = cfg.Ai?.ReviewEnabled == true;
        var monthMode = _reviewMode == "month";

        ReviewPeriodTitle.Text = period.Title;
        ReviewPeriodRange.Text = period.RangeText;
        ReviewIntroText.Text = period.Intro;
        var monthLabel = monthMode ? UsagePeriodBuilder.MonthLabel(period.Start) : "";
        ReviewMonthNav.Visibility = monthMode ? Visibility.Visible : Visibility.Collapsed;
        if (monthMode)
        {
            ReviewMonthLabel.Text = monthLabel;
            ReviewNextMonthButton.IsEnabled = period.Start < new DateTime(today.Year, today.Month, 1);
        }
        ReviewTotalText.Text = RuleVm.FormatMinutes(current.TotalSeconds);
        ReviewTotalLabel.Text = monthMode ? $"{monthLabel}前台用时" : "上周前台用时";
        ReviewAvgText.Text = RuleVm.FormatMinutes(current.DailyAverageSeconds);
        ReviewAvgLabel.Text = $"有记录日均 · 按 {current.RecordedDays} 天";
        ReviewActiveText.Text = $"{current.ActiveDays} / {current.DayCount} 天";
        ReviewActiveLabel.Text = current.MissingDates.Count > 0
            ? $"有用时天数 · 缺 {current.MissingDates.Count} 天记录"
            : "有用时天数";
        ReviewUnlockText.Text = $"{current.UnlockCount} 次";
        ReviewUnlockLabel.Text = $"解锁次数 · 拦截 {current.BlocksTotal} 次";
        ReviewCompareText.Text = BuildReviewComparison(period, current, previous);

        var key = $"{_reviewMode}|{period.Start:yyyy-MM-dd}";
        if (key != _reviewLoadedKey)
        {
            _reviewLoadedKey = key;
            _reviewCachedReview = _service.LoadReview(_reviewMode, period.Start);
            _reviewContentSignature = "";
        }
        var saved = _reviewCachedReview;
        ReviewAiDisabledText.Visibility = reviewEnabled ? Visibility.Collapsed : Visibility.Visible;
        ReviewOpenSettingsButton.Visibility = reviewEnabled ? Visibility.Collapsed : Visibility.Visible;
        ReviewGenerateButton.IsEnabled = reviewEnabled && !_reviewBusy;
        ReviewGenerateButton.Content = _reviewBusy
            ? "正在生成…"
            : saved is not null
                ? "重新生成复盘"
                : monthMode
                    ? (period.Partial ? "生成本月复盘（至今）" : "生成月度复盘")
                    : "生成上周复盘";
        if (!_reviewBusy && string.IsNullOrEmpty(_reviewStatusMessage) && saved is null && reviewEnabled)
            _reviewStatusMessage = "准备好后点击生成；只会在你点击后请求 AI。";
        ApplyReviewStatus();

        if (saved is null)
        {
            ReviewContentPanel.Visibility = Visibility.Collapsed;
            return;
        }
        ReviewContentPanel.Visibility = Visibility.Visible;
        var snapshot = BuildReviewContentSignature(saved);
        if (snapshot == _reviewContentSignature) return;
        _reviewContentSignature = snapshot;
        PopulateReviewContent(saved, monthMode);
    }

    private static string BuildReviewComparison(ReviewPeriodInfo period, UsagePeriodReport current, UsagePeriodReport previous)
    {
        if (previous.RecordedDays == 0)
            return $"{period.PreviousLabel}没有可用的记录，暂时无法比较。请结合缺失日期谨慎看待这次结论。";
        var previousAverage = previous.DailyAverageSeconds;
        var currentAverage = current.DailyAverageSeconds;
        var delta = currentAverage - previousAverage;
        var percent = previousAverage > 0
            ? (delta * 100.0 / previousAverage).ToString("+0.#;-0.#;0", CultureInfo.InvariantCulture) + "%"
            : "上一周期日均为 0";
        return $"较{period.PreviousLabel}：有记录日均 {RuleVm.FormatMinutes(previousAverage)} → {RuleVm.FormatMinutes(currentAverage)}（{percent}） · " +
               $"前台总用时 {RuleVm.FormatMinutes(previous.TotalSeconds)} → {RuleVm.FormatMinutes(current.TotalSeconds)} · " +
               $"解锁 {previous.UnlockCount} → {current.UnlockCount} 次 · 有记录 {previous.RecordedDays}/{previous.DayCount} 天 → {current.RecordedDays}/{current.DayCount} 天" +
               (current.MissingDates.Count > 0 ? "（缺失日期没有计入日均，不代表没使用）" : "");
    }

    private static string BuildReviewContentSignature(SavedReview review)
    {
        return string.Join("|", new[]
        {
            review.Kind, review.PeriodStart.ToString("yyyyMMdd"), review.PeriodLabel, review.GeneratedAt.Ticks.ToString(),
            review.Model, review.Summary, string.Join("¦", review.Highlights), string.Join("¦", review.Improvements),
            review.UnlockReasons,
            string.Join("¦", review.Suggestions.Select(s => $"{s.Id}:{s.Kind}:{s.Target}:{s.CurrentMinutes}:{s.SuggestedMinutes}:{s.Applied}:{s.Ignored}:{s.Reason}")),
        });
    }

    private static string ReviewLimitText(int minutes, bool suggested)
    {
        if (minutes > 0) return $"{minutes} 分钟";
        return suggested ? "不限（取消限额）" : "不限（未设限）";
    }

    private void PopulateReviewContent(SavedReview review, bool monthMode)
    {
        ReviewContentTitle.Text = monthMode ? "月度复盘" : "上周复盘";
        ReviewMetaText.Text = $"生成于 {review.GeneratedAt:yyyy-MM-dd HH:mm} · 模型 {review.Model}" +
                              (review.PeriodLabel.Length > 0 ? $" · 周期 {review.PeriodLabel}" : "");
        ReviewSummaryText.Text = review.Summary;
        _reviewHighlights.Clear();
        if (review.Highlights.Count == 0) _reviewHighlights.Add("（这份复盘没有特别指出做得好的地方。）");
        else foreach (var item in review.Highlights) _reviewHighlights.Add(item);
        _reviewImprovements.Clear();
        if (review.Improvements.Count == 0) _reviewImprovements.Add("（这份复盘没有特别指出可以改进的地方。）");
        else foreach (var item in review.Improvements) _reviewImprovements.Add(item);
        ReviewUnlockReasonsText.Text = review.UnlockReasons;

        _reviewSuggestionVms.Clear();
        foreach (var suggestion in review.Suggestions.Where(s => !s.Ignored))
        {
            var kindLabel = suggestion.Kind switch
            {
                "app_limit" => "应用限额",
                "site_limit" => "网站限额",
                "category_limit" => "分类限额",
                _ => "限额建议",
            };
            var prefix = suggestion.Kind == "category_limit" ? "分类每日总限额" : "每日限额";
            var change = $"{prefix} {ReviewLimitText(suggestion.CurrentMinutes, false)} → {ReviewLimitText(suggestion.SuggestedMinutes, true)}";
            _reviewSuggestionVms.Add(new ReviewSuggestionVm
            {
                Id = suggestion.Id,
                KindLabel = kindLabel,
                Name = suggestion.Name,
                ChangeText = change,
                Reason = suggestion.Reason,
                Applied = suggestion.Applied,
                ActionsVisibility = suggestion.Applied ? Visibility.Collapsed : Visibility.Visible,
                AppliedVisibility = suggestion.Applied ? Visibility.Visible : Visibility.Collapsed,
            });
        }
        var hasOriginalSuggestions = review.Suggestions.Count > 0;
        ReviewNoSuggestionsText.Text = _reviewSuggestionVms.Count > 0
            ? ""
            : hasOriginalSuggestions
                ? "建议都已处理。"
                : "这份复盘没有提出限额建议。";
        ReviewNoSuggestionsText.Visibility = _reviewSuggestionVms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyReviewStatus()
    {
        ReviewStatus.Text = _reviewBusy ? "正在生成复盘，请稍候…" : _reviewStatusMessage;
        var key = _reviewBusy ? "AccentSoftBrush" : _reviewStatusOk ? "SuccessBrush" : "DangerBrush";
        try { ReviewStatus.Foreground = (Brush)FindResource(key); } catch { /* colors are cosmetic */ }
    }

    private async void ReviewGenerate_Click(object sender, RoutedEventArgs e) => await GenerateReviewAsync();

    private async Task GenerateReviewAsync()
    {
        if (_reviewBusy) return;
        var cfg = _service.Config;
        if (cfg.Ai?.ReviewEnabled != true)
        {
            _reviewStatusMessage = "AI 复盘尚未开启，请先在设置里打开。";
            _reviewStatusOk = false;
            ApplyReviewStatus();
            return;
        }
        var now = _service.Now;
        var today = now.Date;
        if (_reviewCacheDay != today)
        {
            _reviewCacheDay = today;
            _reviewPastCache.Clear();
        }
        var mode = _reviewMode;
        var period = GetReviewPeriod(now);
        var todayUsage = _service.Usage;
        var current = BuildReviewReport(cfg, period.Start, period.End, today, todayUsage, period.Partial);
        if (current.RecordedDays == 0)
        {
            _reviewStatusMessage = "所选周期没有记录到任何用量文件，暂时没有可复盘的数据。";
            _reviewStatusOk = false;
            ApplyReviewStatus();
            return;
        }
        var previous = BuildReviewReport(cfg, period.PreviousStart, period.PreviousEnd, today, todayUsage, false);
        var existing = _service.LoadReview(mode, period.Start);
        if (existing is not null)
        {
            var answer = MessageBox.Show(this,
                "重新生成会覆盖这份已保存的复盘文字和其中的限额建议（已应用到设置里的限额不会回退）。\n\n要继续吗？",
                "锚点 · 重新生成复盘", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        _reviewBusy = true;
        _reviewStatusMessage = mode == "week"
            ? "正在生成上一周复盘，请稍候。会发送该周期的用量与解锁记录/理由。"
            : "正在生成月度复盘，请稍候。会发送该周期的用量与解锁记录/理由。";
        _reviewStatusOk = true;
        ApplyReviewStatus();
        ReviewGenerateButton.IsEnabled = false;
        ReviewGenerateButton.Content = "正在生成…";
        try
        {
            var payload = ReviewPayloadBuilder.Build(cfg, current, previous, mode, period.Label, period.PreviousLabel, now);
            var request = new AiReviewRequest
            {
                Kind = mode, PeriodLabel = period.Label, PreviousLabel = period.PreviousLabel, PayloadJson = payload,
                Settings = cfg.Ai, Config = cfg, Now = now,
            };
            var result = await _service.ReviewUsageAsync(request);
            if (!result.Available || result.Draft is null)
            {
                _reviewStatusOk = false;
                _reviewStatusMessage = "AI 复盘失败：" + (string.IsNullOrWhiteSpace(result.Error) ? "未知错误" : result.Error) + "（没有改变任何限额，也没有覆盖之前的复盘）";
                return;
            }
            var draft = result.Draft;
            var saved = new SavedReview
            {
                Kind = mode, PeriodStart = period.Start, PeriodEnd = period.End, PeriodLabel = period.Label,
                GeneratedAt = now, Model = result.Model, Summary = draft.Summary,
                Highlights = draft.Highlights.ToList(), Improvements = draft.Improvements.ToList(),
                UnlockReasons = draft.UnlockReasons, Suggestions = draft.Suggestions.ToList(),
            };
            _service.SaveReview(saved);
            _reviewStatusOk = true;
            _reviewStatusMessage = $"{(mode == "week" ? "上周" : "月度")}复盘已生成并保存在本机。限额建议需要你点击应用后才会生效。";
            InvalidateReviewCache();
        }
        catch (Exception ex)
        {
            AppLog.Write("generate review failed: " + ex);
            _reviewStatusOk = false;
            _reviewStatusMessage = "生成复盘出错：" + ex.Message + "（没有改变任何限额）";
        }
        finally
        {
            _reviewBusy = false;
            if (_currentSection == "review") RefreshDashboard();
            else ApplyReviewStatus();
        }
    }

    private ReviewSuggestion? FindReviewSuggestion(ReviewSuggestionVm vm)
        => _reviewCachedReview?.Suggestions.FirstOrDefault(s => s.Id == vm.Id);

    private void ApplyReviewSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReviewSuggestionVm vm || _reviewCachedReview is null) return;
        var suggestion = FindReviewSuggestion(vm);
        if (suggestion is null || suggestion.Applied || suggestion.Ignored) return;
        var answer = MessageBox.Show(this,
            $"应用这条限额建议？\n\n{vm.KindLabel} · {vm.Name}\n{vm.ChangeText}\n\n依据：{suggestion.Reason}\n\n只会修改这一项每日限额，不会改动规则开关、禁用时段或夜间范围。",
            "锚点 · 应用 AI 限额建议", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var error = "";
        try
        {
            var applied = _service.UpdateConfig(config => ReviewSuggestionRules.TryApply(config, suggestion, out error));
            if (!applied)
            {
                suggestion.Applied = false;
                _reviewStatusOk = true;
                _reviewStatusMessage = "已加入冷却：这条放宽限额的建议约 15 分钟后生效；当前仍按原限额运行。";
                ApplyReviewStatus();
                RefreshDashboard();
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("apply review suggestion failed: " + ex);
            error = ex.Message;
        }
        if (!suggestion.Applied)
        {
            _reviewStatusOk = false;
            _reviewStatusMessage = "无法应用这条建议：" + (string.IsNullOrWhiteSpace(error) ? "当前设置可能已变化，请重新生成复盘。" : error);
            ApplyReviewStatus();
            MessageBox.Show(this, _reviewStatusMessage, "锚点 · 应用限额建议失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var saveWarning = "";
        try { _service.SaveReview(_reviewCachedReview); }
        catch (Exception ex)
        {
            AppLog.Write("save applied review state failed: " + ex);
            saveWarning = "（限额已生效，但复盘里的“已应用”状态保存失败：" + ex.Message + "）";
        }
        if (saveWarning.Length == 0) InvalidateReviewCache();
        _reviewStatusOk = saveWarning.Length == 0;
        _reviewStatusMessage = "已应用限额建议：" + vm.Name + " · " + vm.ChangeText + saveWarning;
        if (_currentSection == "review") RefreshDashboard();
        else ApplyReviewStatus();
    }

    private void IgnoreReviewSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReviewSuggestionVm vm || _reviewCachedReview is null) return;
        var suggestion = FindReviewSuggestion(vm);
        if (suggestion is null || suggestion.Applied || suggestion.Ignored) return;
        suggestion.Ignored = true;
        try
        {
            _service.SaveReview(_reviewCachedReview);
            _reviewStatusOk = true;
            _reviewStatusMessage = "已忽略这条建议；它不会自动生效。";
            InvalidateReviewCache();
        }
        catch (Exception ex)
        {
            suggestion.Ignored = false;
            AppLog.Write("ignore review suggestion failed: " + ex);
            _reviewStatusOk = false;
            _reviewStatusMessage = "保存忽略状态失败：" + ex.Message;
        }
        RefreshDashboard();
    }

    private void UsageCategory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not UsageVm vm) return;
        ShowCategoryMenu(element, vm.CategoryDisplay, category => ApplyUsageCategory(vm, category));
    }

    private void RuleCategory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not RuleVm vm) return;
        var target = (vm.IsSite ? "site:" : "app:") + vm.TargetHint;
        var current = RuleEvaluator.GetCategoryForService(_service.Config, target);
        ShowCategoryMenu(element, string.IsNullOrWhiteSpace(current) ? "未分类" : current, category => ApplyRuleCategory(vm, category));
    }

    private void ShowCategoryMenu(FrameworkElement element, string currentDisplay, Action<string> onPick)
    {
        try
        {
            var menu = new ContextMenu
            {
                PlacementTarget = element,
                Placement = PlacementMode.Bottom,
                HorizontalOffset = -8,
                VerticalOffset = 2,
                Style = (Style)FindResource("DarkCategoryMenu"),
            };
            foreach (var cat in _categoryOptions.ToList())
            {
                var category = cat;
                var item = new MenuItem
                {
                    Style = (Style)FindResource("DarkCategoryMenuItem"),
                    Header = BuildCategoryMenuHeader(category, string.Equals(category, currentDisplay, StringComparison.OrdinalIgnoreCase)),
                };
                item.Click += (_, _) => onPick(category);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }
        catch (Exception ex)
        {
            AppLog.Write("category menu failed: " + ex);
        }
    }

    private static UIElement BuildCategoryMenuHeader(string category, bool selected)
    {
        var grid = new Grid { MinWidth = 146, Height = 20 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new TextBlock
        {
            Text = selected ? "✓" : "", FontSize = 12, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var dot = new Ellipse
        {
            Width = 7, Height = 7, Fill = BadgeForCategory(category).Foreground,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(2, 0, 0, 0),
        };
        var label = new TextBlock
        {
            Text = category, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0),
        };
        // Foreground is a MenuItem property so the hover/pressed trigger recolours the header text too.
        foreach (var text in new[] { check, label })
            text.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(MenuItem), 1),
            });
        Grid.SetColumn(check, 0);
        Grid.SetColumn(dot, 1);
        Grid.SetColumn(label, 2);
        grid.Children.Add(check);
        grid.Children.Add(dot);
        grid.Children.Add(label);
        return grid;
    }

    private void ApplyRuleCategory(RuleVm vm, string category)
    {
        try
        {
            var target = (vm.IsSite ? "site:" : "app:") + vm.TargetHint;
            var cat = (category ?? "").Trim();
            var applied = _service.UpdateConfig(cfg =>
            {
                var serviceId = RuleEvaluator.ServiceId(cfg, target);
                cfg.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (cat.Length == 0 || cat == "未分类") cfg.ServiceCategories.Remove(serviceId);
                else cfg.ServiceCategories[serviceId] = cat;
            });
            if (!applied) NotifyRelaxationQueued();
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save rule category failed: " + ex);
        }
    }

    private void ApplyUsageCategory(UsageVm vm, string category)
    {
        try
        {
            var cat = (category ?? "").Trim();
            var applied = _service.UpdateConfig(cfg =>
            {
                cfg.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (cat.Length == 0 || cat == "未分类") cfg.ServiceCategories.Remove(vm.ServiceId);
                else cfg.ServiceCategories[vm.ServiceId] = cat;
            });
            if (!applied) NotifyRelaxationQueued();
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save usage category failed: " + ex);
        }
    }

    private void SyncUnlockRecords(DailyUsage usage)
    {
        var last = usage.Unlocks.Count > 0 ? usage.Unlocks[^1] : null;
        var signature = $"{usage.Unlocks.Count}|{last?.At.Ticks ?? 0}|{last?.Reason}";
        if (signature != _unlockSignature)
        {
            _unlockSignature = signature;
            _overviewUnlocks.Clear();
            foreach (var u in usage.Unlocks.OrderByDescending(x => x.At))
            {
                var aiNote = !string.IsNullOrWhiteSpace(u.AiComment)
                    ? (u.AiChecked ? $"AI 审核通过 · {u.AiComment}" : u.AiComment)
                    : "";
                var entry = new UnlockVm
                {
                    TimeText = u.At.ToString("HH:mm"),
                    TargetName = u.TargetName,
                    TargetKey = u.Target,
                    Reason = u.Reason,
                    DurationText = $"+{u.DurationMinutes} 分钟",
                    AiNote = aiNote,
                    AiNoteVisibility = aiNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
                };
                _overviewUnlocks.Add(entry);
            }
        }
        var count = usage.Unlocks.Count;
        OverviewUnlockSummary.Text = count > 0 ? $"已用 {count} 张" : "";
        OverviewUnlockEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ unlock records: search, filter, export

    private string CurrentUnlockScope()
    {
        if (UnlockScope7.IsChecked == true) return "7d";
        if (UnlockScope30.IsChecked == true) return "30d";
        if (UnlockScopeAll.IsChecked == true) return "all";
        return "today";
    }

    private string CurrentUnlockType()
    {
        if (UnlockTypeApp.IsChecked == true) return "app";
        if (UnlockTypeSite.IsChecked == true) return "site";
        if (UnlockTypeGroup.IsChecked == true) return "group";
        return "all";
    }

    private void UnlockFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        UnlockExportStatus.Text = "";
        RefreshDashboard();
    }

    private void UnlockSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded) return;
        UnlockExportStatus.Text = "";
        RefreshDashboard();
    }

    /// <summary>
    /// Rebuilds the unlock-record page for the selected time range / kind / keyword. Today's records come from the
    /// live snapshot; past days are read-only from usage files and cached until the scope, the local day or today's
    /// record count changes. Export always uses exactly the filtered records shown here.
    /// </summary>
    private void RefreshUnlockRecords(DailyUsage usage, DateTime now)
    {
        var scope = CurrentUnlockScope();
        var typeKey = CurrentUnlockType();
        var keyword = (UnlockSearchBox.Text ?? "").Trim();
        var lastTicks = usage.Unlocks.Count > 0 ? usage.Unlocks[^1].At.Ticks : 0;
        var loadSignature = $"{scope}|{now:yyyy-MM-dd}|{usage.Unlocks.Count}|{lastTicks}";
        if (loadSignature != _unlockRecordsSignature)
        {
            _unlockRecordsSignature = loadSignature;
            _unlockRecords.Clear();
            if (scope == "today")
                _unlockRecords.AddRange(usage.Unlocks.OrderByDescending(r => r.At));
            else if (scope == "all")
                _unlockRecords.AddRange(_service.GetAllUnlockRecords());
            else
            {
                var days = scope == "30d" ? 30 : 7;
                _unlockRecords.AddRange(_service.GetUnlockRecords(now.Date.AddDays(-(days - 1)), now.Date));
            }
        }

        var filtered = UnlockLog.Filter(_unlockRecords, keyword, typeKey);
        var renderSignature = loadSignature + "|" + typeKey + "|" + keyword + "|" + filtered.Count;
        if (renderSignature == _unlockRenderSignature) return;
        _unlockRenderSignature = renderSignature;

        _unlockVms.Clear();
        foreach (var u in filtered)
        {
            var aiNote = !string.IsNullOrWhiteSpace(u.AiComment)
                ? (u.AiChecked ? $"AI 审核通过 · {u.AiComment}" : u.AiComment)
                : "";
            var dateText = u.At.Date == now.Date
                ? "今天"
                : (u.At.Year == now.Year ? u.At.ToString("MM-dd") : u.At.ToString("yyyy-MM-dd"));
            _unlockVms.Add(new UnlockVm
            {
                TimeText = u.At.ToString("HH:mm"),
                DateText = dateText,
                TargetName = u.TargetName,
                TargetKey = u.Target,
                Reason = u.Reason,
                DurationText = $"+{u.DurationMinutes} 分钟",
                AiNote = aiNote,
                AiNoteVisibility = aiNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            });
        }

        var scopeLabel = scope switch { "7d" => "近 7 天", "30d" => "近 30 天", "all" => "全部历史", _ => "今天" };
        UnlockSummaryText.Text = _unlockRecords.Count == 0
            ? $"{scopeLabel}没有解锁记录"
            : $"{scopeLabel}共 {_unlockRecords.Count} 条记录"
              + (filtered.Count != _unlockRecords.Count ? $"，筛选后 {filtered.Count} 条" : "");
        UnlockExportButton.IsEnabled = filtered.Count > 0;
        UnlockRecordsEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0)
        {
            if (_unlockRecords.Count == 0 && scope == "today")
            {
                UnlockEmptyTitle.Text = "今天还没有用过解锁券";
                UnlockEmptyHint.Text = "每一次解锁都会连同写下的理由记录在这里，只保存在本机。";
            }
            else if (_unlockRecords.Count == 0)
            {
                UnlockEmptyTitle.Text = "这个时间范围内没有解锁记录";
                UnlockEmptyHint.Text = "可以换一个时间范围，或等下一次解锁之后再来看。";
            }
            else
            {
                UnlockEmptyTitle.Text = "没有符合筛选条件的记录";
                UnlockEmptyHint.Text = "试试换个关键词，或把类型或时间范围放宽一些（例如「全部历史」）。";
            }
        }
    }

    private void ExportUnlocks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var usage = _service.Usage;
            var now = _service.Now;
            RefreshUnlockRecords(usage, now);
            var filtered = UnlockLog.Filter(_unlockRecords, (UnlockSearchBox.Text ?? "").Trim(), CurrentUnlockType());
            if (filtered.Count == 0)
            {
                UnlockExportStatus.Foreground = (Brush)FindResource("DangerBrush");
                UnlockExportStatus.Text = "当前筛选结果为空，没有可导出的记录。";
                return;
            }
            var dialog = new SaveFileDialog
            {
                Title = "导出解锁记录（CSV）",
                FileName = $"anchor-unlocks-{now:yyyyMMdd-HHmm}.csv",
                DefaultExt = ".csv",
                Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(this) != true) return;
            ExportUnlocksToFile(dialog.FileName, filtered);
            UnlockExportStatus.Foreground = (Brush)FindResource("SuccessBrush");
            UnlockExportStatus.Text = $"已导出筛选后的 {filtered.Count} 条记录：{dialog.FileName}";
            AppLog.Write($"unlock records exported: {filtered.Count} rows");
        }
        catch (Exception ex)
        {
            AppLog.Write("export unlock records failed: " + ex);
            UnlockExportStatus.Foreground = (Brush)FindResource("DangerBrush");
            UnlockExportStatus.Text = "导出失败：" + ex.Message;
        }
    }

    /// <summary>Writes the CSV as UTF-8 with BOM (so spreadsheet apps read Chinese correctly). Internal for the UI tour.</summary>
    internal static void ExportUnlocksToFile(string path, List<UnlockRecord> records)
    {
        var csv = UnlockLog.BuildCsv(records);
        File.WriteAllText(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    // ------------------------------------------------------------------ rule actions

    private void OnRuleToggleRequested(RuleVm vm, bool enabled)
    {
        try
        {
            var applied = _service.UpdateConfig(cfg =>
            {
                if (vm.IsSite)
                {
                    var rule = cfg.SiteRules.FirstOrDefault(r => r.Id == vm.Id);
                    if (rule is not null) rule.Enabled = enabled;
                }
                else
                {
                    var rule = cfg.AppRules.FirstOrDefault(r => r.Id == vm.Id);
                    if (rule is not null) rule.Enabled = enabled;
                }
            });
            if (!applied) NotifyRelaxationQueued();
            AppLog.Write($"rule {(vm.IsSite ? "site" : "app")} {vm.TargetHint} enabled={enabled}");
        }
        catch (Exception ex)
        {
            AppLog.Write("toggle rule failed: " + ex);
            MessageBox.Show(this, "保存规则状态失败：" + ex.Message, "锚点", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshDashboard();
    }

    private void AddApp_Click(object sender, RoutedEventArgs e)
    {
        var picker = new AppPickerWindow { Owner = this };
        picker.ShowDialog();
        if (picker.SelectedApp is null && !picker.ManualEntry) return;
        RuleEditorWindow editor;
        if (picker.SelectedApp is { } selected)
        {
            // Picking an already configured (or preset) app opens that rule for editing instead of failing on save.
            var normalized = RuleEvaluator.NormalizeProcessName(selected.ProcessName);
            var existing = _service.Config.AppRules.FirstOrDefault(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == normalized);
            if (existing is not null)
            {
                OpenAppEditor(existing);
                return;
            }
            editor = new RuleEditorWindow(isSite: false, existingApp: null, existingSite: null,
                existingTargets: _service.Config.AppRules.Select(r => r.ProcessName),
                initialName: selected.DisplayName, initialTarget: selected.ProcessName) { Owner = this };
        }
        else
        {
            editor = new RuleEditorWindow(isSite: false, existingApp: null, existingSite: null,
                existingTargets: _service.Config.AppRules.Select(r => r.ProcessName)) { Owner = this };
        }
        if (editor.ShowDialog() == true && editor.ResultApp is not null)
        {
            var newRule = editor.ResultApp;
            if (!_service.UpdateConfig(cfg => cfg.AppRules.Add(newRule))) NotifyRelaxationQueued();
            RefreshDashboard();
        }
    }

    private void EditApp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RuleVm vm) return;
        var existing = _service.Config.AppRules.FirstOrDefault(r => r.Id == vm.Id);
        if (existing is null) return;
        OpenAppEditor(existing);
    }

    private void OpenAppEditor(AppRule existing)
    {
        var editor = new RuleEditorWindow(isSite: false, existingApp: existing, existingSite: null,
            existingTargets: _service.Config.AppRules.Where(r => r.Id != existing.Id).Select(r => r.ProcessName)) { Owner = this };
        if (editor.ShowDialog() == true && editor.ResultApp is not null)
        {
            var updated = editor.ResultApp;
            var applied = _service.UpdateConfig(cfg =>
            {
                var index = cfg.AppRules.FindIndex(r => r.Id == updated.Id);
                if (index >= 0) cfg.AppRules[index] = updated;
            });
            if (!applied) NotifyRelaxationQueued();
            RefreshDashboard();
        }
    }

    private void DeleteApp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RuleVm vm) return;
        var answer = MessageBox.Show(this,
            $"删除后不再受这条规则约束，今天已统计的时长会保留。\n\n确定删除「{vm.Name}」吗？", "锚点",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        if (!_service.UpdateConfig(cfg => cfg.AppRules.RemoveAll(r => r.Id == vm.Id))) NotifyRelaxationQueued();
        RefreshDashboard();
    }

    private void AddSite_Click(object sender, RoutedEventArgs e)
    {
        var editor = new RuleEditorWindow(isSite: true, existingApp: null, existingSite: null,
            existingTargets: _service.Config.SiteRules.Select(r => r.Domain)) { Owner = this };
        if (editor.ShowDialog() == true && editor.ResultSite is not null)
        {
            var newRule = editor.ResultSite;
            if (!_service.UpdateConfig(cfg => cfg.SiteRules.Add(newRule))) NotifyRelaxationQueued();
            RefreshDashboard();
        }
    }

    private void EditSite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RuleVm vm) return;
        var existing = _service.Config.SiteRules.FirstOrDefault(r => r.Id == vm.Id);
        if (existing is null) return;
        var editor = new RuleEditorWindow(isSite: true, existingApp: null, existingSite: existing,
            existingTargets: _service.Config.SiteRules.Where(r => r.Id != vm.Id).Select(r => r.Domain)) { Owner = this };
        if (editor.ShowDialog() == true && editor.ResultSite is not null)
        {
            var updated = editor.ResultSite;
            var applied = _service.UpdateConfig(cfg =>
            {
                var index = cfg.SiteRules.FindIndex(r => r.Id == updated.Id);
                if (index >= 0) cfg.SiteRules[index] = updated;
            });
            if (!applied) NotifyRelaxationQueued();
            RefreshDashboard();
        }
    }

    private void DeleteSite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RuleVm vm) return;
        var answer = MessageBox.Show(this,
            $"删除后不再限制这个网站，今天已统计的时长会保留。\n\n确定删除「{vm.Name}」吗？", "锚点",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        if (!_service.UpdateConfig(cfg => cfg.SiteRules.RemoveAll(r => r.Id == vm.Id))) NotifyRelaxationQueued();
        RefreshDashboard();
    }

    // ------------------------------------------------------------------ version check & safe update

    private static string CurrentAppVersion()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    private void RefreshUpdateUi()
    {
        var current = CurrentAppVersion();
        UpdateCurrentText.Text = $"当前版本 v{current}。点击「检查更新」会访问 GitHub 上的最新发布（只查询版本信息，不上传本机数据）；锚点不会在后台自动联网检查。";
        var hasUpdate = _availableUpdate is { HasUpdate: true };
        UpdateAvailablePanel.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;
        UpdateReleaseButton.Visibility = Visibility.Visible;
        UpdateCheckButton.IsEnabled = !_updateBusy;
        UpdateReleaseButton.IsEnabled = !_updateBusy;
        UpdateProgress.Visibility = _updateDownloading ? Visibility.Visible : Visibility.Collapsed;
        if (!_updateDownloading) UpdateProgressText.Text = "";
        if (!hasUpdate) return;

        var info = _availableUpdate!;
        UpdateHeadlineText.Text = $"发现新版本 v{info.LatestVersion}";
        var meta = new List<string>();
        if (DateTimeOffset.TryParse(info.PublishedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var publishedAt))
            meta.Add($"发布于 {publishedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (info.Installer is not null)
        {
            meta.Add(info.Installer.Name);
            if (info.Installer.Size > 0) meta.Add($"{info.Installer.Size / 1048576.0:0.0} MB");
        }
        if (meta.Count == 0) meta.Add($"当前版本 v{current}");
        UpdateMetaText.Text = string.Join(" · ", meta);
        UpdateNotesText.Text = BuildReleaseNotesExcerpt(info.Notes);

        var downloaded = _downloadedInstallerPath is not null;
        UpdateDownloadButton.Content = downloaded ? "重新下载" : "下载更新";
        UpdateDownloadButton.IsEnabled = !_updateBusy && info.Installer is not null;
        UpdateOpenFolderButton.Visibility = downloaded ? Visibility.Visible : Visibility.Collapsed;
        UpdateOpenFolderButton.IsEnabled = !_updateBusy;
        UpdateInstallButton.Visibility = downloaded && _installerSignature == UpdateSignatureState.Trusted ? Visibility.Visible : Visibility.Collapsed;
        UpdateInstallButton.IsEnabled = !_updateBusy;
        if (!downloaded)
        {
            UpdateVerifiedText.Text = "";
            UpdateSignatureText.Text = "";
            return;
        }

        UpdateVerifiedText.Text = $"已下载并校验：{Path.GetFileName(_downloadedInstallerPath)}（SHA-256 与发布一致：{_downloadedInstallerHash}）";
        switch (_installerSignature)
        {
            case UpdateSignatureState.Trusted:
                UpdateSignatureText.Foreground = (Brush)FindResource("SuccessBrush");
                UpdateSignatureText.Text = "数字签名有效且受信任。点击「安装更新」会先备份本机配置和用量，再静默安装并重新启动锚点。";
                break;
            case UpdateSignatureState.Invalid:
                UpdateSignatureText.Foreground = (Brush)FindResource("DangerBrush");
                UpdateSignatureText.Text = "数字签名无效或不受信任，无法验证发布者。为安全起见，锚点不会自动运行它；如你信任该文件，请点「打开安装包所在文件夹」手动运行。";
                break;
            default:
                UpdateSignatureText.Foreground = (Brush)FindResource("AmberBrush");
                UpdateSignatureText.Text = "此安装包未经过数字签名，无法验证发布者。为安全起见，锚点不会自动运行它；请确认你信任下载来源后，点「打开安装包所在文件夹」手动运行安装程序。";
                break;
        }
    }

    private static string BuildReleaseNotesExcerpt(string? notes)
    {
        var text = (notes ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0) return "（这次发布没有附带更新说明，详情请点「打开发布页面」。）";
        text = string.Join("\n", text.Split('\n').Select(l => l.TrimEnd()));
        const int max = 520;
        return text.Length <= max ? text : text[..max] + "…\n（完整说明请点「打开发布页面」。）";
    }

    private async void UpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        RefreshUpdateUi();
        UpdateStatusText.Foreground = (Brush)FindResource("TextSoftBrush");
        UpdateStatusText.Text = "正在检查 GitHub 上的最新版本…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var info = await UpdateChecker.CheckLatestAsync(CurrentAppVersion(), cancellationToken: cts.Token);
            _availableUpdate = info;
            _downloadedInstallerPath = null;
            _downloadedInstallerHash = null;
            _installerSignature = UpdateSignatureState.Unsigned;
            if (info.HasUpdate)
            {
                UpdateStatusText.Foreground = (Brush)FindResource("AmberBrush");
                UpdateStatusText.Text = $"发现新版本 v{info.LatestVersion}（当前 v{CurrentAppVersion()}）。";
                AppLog.Write($"update check: current={CurrentAppVersion()} latest={info.LatestVersion} installer={info.Installer?.Name ?? "(none)"}");
            }
            else
            {
                UpdateStatusText.Foreground = (Brush)FindResource("SuccessBrush");
                UpdateStatusText.Text = $"已是最新版本 v{CurrentAppVersion()}。";
                AppLog.Write($"update check: current={CurrentAppVersion()} latest={info.LatestVersion} up-to-date");
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "检查更新超时，请稍后重试，或打开发布页面手动下载。";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "检查更新失败：" + ex.Message;
            AppLog.Write("update check failed: " + ex);
        }
        finally
        {
            _updateBusy = false;
            RefreshUpdateUi();
        }
    }

    private void UpdateOpenRelease_Click(object sender, RoutedEventArgs e)
    {
        var url = _availableUpdate?.ReleaseUrl ?? UpdateChecker.ReleasesPageUrl;
        if (!url.StartsWith(UpdateChecker.OfficialRepoPrefix, StringComparison.OrdinalIgnoreCase)) url = UpdateChecker.ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("open release page failed: " + ex);
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "无法打开浏览器：" + ex.Message;
        }
    }

    private async void UpdateDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is not { HasUpdate: true } info) return;
        if (info.Installer is null)
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "这次发布里没有找到安装包，请打开发布页面手动下载。";
            return;
        }
        _updateBusy = true;
        _updateDownloading = true;
        UpdateProgress.Value = 0;
        RefreshUpdateUi();
        UpdateProgressText.Text = "正在获取 SHA-256 校验值…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var expected = await UpdateChecker.ResolveExpectedHashAsync(info, cancellationToken: cts.Token);
            if (string.IsNullOrEmpty(expected))
            {
                UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
                UpdateStatusText.Text = "这次发布没有提供可用的 SHA-256 校验值，出于安全考虑不下载。请打开发布页面手动下载。";
                return;
            }
            var version = UpdateChecker.NormalizeVersion(info.LatestVersion);
            if (!Version.TryParse(version, out _))
            {
                UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
                UpdateStatusText.Text = "发布版本号格式不正确，已停止下载。";
                return;
            }
            var directory = Path.Combine(_service.RootDir, "updates");
            var destination = Path.Combine(directory, $"Anchor-Setup-{version}.exe");
            UpdateProgressText.Text = "正在下载安装包…";
            var progress = new Progress<double>(p =>
            {
                if (!_updateDownloading) return;
                UpdateProgress.Value = p * 100;
                UpdateProgressText.Text = $"正在下载安装包… {p:P0}";
            });
            var actual = await UpdateChecker.DownloadVerifiedAsync(info, destination, expected, progress, cancellationToken: cts.Token);
            _downloadedInstallerPath = destination;
            _downloadedInstallerHash = actual;
            _installerSignature = AuthenticodeVerifier.VerifyForUpdate(destination);
            UpdateStatusText.Foreground = (Brush)FindResource(_installerSignature == UpdateSignatureState.Trusted ? "SuccessBrush" : "AmberBrush");
            UpdateStatusText.Text = _installerSignature == UpdateSignatureState.Trusted
                ? $"已下载并校验 v{info.LatestVersion}，可以安装。"
                : $"已下载并校验 v{info.LatestVersion}；安装包未通过受信任的数字签名验证，不会自动运行。";
            AppLog.Write($"update download: version={info.LatestVersion} sha256={actual} signature={_installerSignature} file={destination}");
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "下载超时，请稍后重试。";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "下载更新失败：" + ex.Message;
            AppLog.Write("update download failed: " + ex);
        }
        finally
        {
            _updateDownloading = false;
            _updateBusy = false;
            RefreshUpdateUi();
        }
    }

    private void UpdateOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = _downloadedInstallerPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                var directory = Path.GetDirectoryName(path) ?? _service.RootDir;
                Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("open update folder failed: " + ex);
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "无法打开文件夹：" + ex.Message;
        }
    }

    private bool RecheckInstallerBeforeInstall(out string error)
    {
        error = "";
        try
        {
            if (_downloadedInstallerPath is null || string.IsNullOrEmpty(_downloadedInstallerHash))
            {
                error = "没有可核验的下载记录，请重新下载更新。";
                return false;
            }
            using (var stream = File.OpenRead(_downloadedInstallerPath))
            using (var sha = SHA256.Create())
            {
                var actual = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
                if (!string.Equals(actual, _downloadedInstallerHash, StringComparison.OrdinalIgnoreCase))
                {
                    error = "安装包内容与下载时不一致，可能已被改动；已取消安装，请重新下载。";
                    return false;
                }
            }
            _installerSignature = AuthenticodeVerifier.VerifyForUpdate(_downloadedInstallerPath);
            if (_installerSignature != UpdateSignatureState.Trusted)
            {
                error = "安装包数字签名复核未通过，已取消自动安装。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "复核安装包失败：" + ex.Message;
            return false;
        }
    }

    private void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is not { HasUpdate: true } info || _downloadedInstallerPath is null || _installerSignature != UpdateSignatureState.Trusted) return;
        if (!File.Exists(_downloadedInstallerPath))
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "安装包文件不存在，请点「重新下载」。";
            return;
        }
        if (!RecheckInstallerBeforeInstall(out var verifyError))
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = verifyError;
            RefreshUpdateUi();
            return;
        }
        var answer = MessageBox.Show(this,
            $"即将安装 v{info.LatestVersion}。\n\n安装前会把本机配置和用量备份到数据目录的 updates\\backup-v{CurrentAppVersion()}-<时间> 子文件夹。\n\n随后安装程序会关闭当前锚点、静默安装并重新启动。\n\n确定继续吗？",
            "锚点 · 安装更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            var backupDirectory = BackupBeforeUpdate();
            // Re-check after the confirmation/backup steps too: the file must still be byte-identical
            // and validly signed immediately before it is executed.
            if (!RecheckInstallerBeforeInstall(out var finalVerifyError))
            {
                UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
                UpdateStatusText.Text = finalVerifyError;
                RefreshUpdateUi();
                return;
            }
            var startInfo = new ProcessStartInfo(_downloadedInstallerPath) { UseShellExecute = false };
            startInfo.ArgumentList.Add("/VERYSILENT");
            startInfo.ArgumentList.Add("/SUPPRESSMSGBOXES");
            startInfo.ArgumentList.Add("/NORESTART");
            startInfo.ArgumentList.Add("/ANCHORRESTART=1");
            startInfo.ArgumentList.Add("/ANCHOREXITTOKEN=" + _app.CreateMaintenanceToken());
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR")))
                startInfo.ArgumentList.Add("/ANCHORDATADIR=" + _service.RootDir);
            Process.Start(startInfo);
            _updateBusy = true;
            UpdateStatusText.Foreground = (Brush)FindResource("SuccessBrush");
            UpdateStatusText.Text = $"已备份到 {backupDirectory}，安装程序已启动；锚点会短暂退出并在安装完成后自动重新启动。";
            AppLog.Write($"update install started: installer={_downloadedInstallerPath} backup={backupDirectory}");
            RefreshUpdateUi();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "无法开始安装：" + ex.Message;
            AppLog.Write("update install failed: " + ex);
        }
    }

    private string BackupBeforeUpdate()
    {
        var root = _service.RootDir;
        var updatesDirectory = Path.Combine(root, "updates");
        Directory.CreateDirectory(updatesDirectory);
        var backupDirectory = Path.Combine(updatesDirectory, $"backup-v{CurrentAppVersion()}-{_service.Now:yyyyMMdd-HHmmss}");
        if (Directory.Exists(backupDirectory)) backupDirectory += "-" + Guid.NewGuid().ToString("N")[..4];
        Directory.CreateDirectory(backupDirectory);
        var config = Path.Combine(root, "config.json");
        // Update backups are meant for rollback of rules/usage, not for preserving secrets. The
        // disk config already holds only DPAPI ciphertext; strip even that from the backup copy.
        if (File.Exists(config)) AnchorStore.WriteRedactedConfigCopy(config, Path.Combine(backupDirectory, "config.json"));
        var usage = Path.Combine(root, "usage");
        if (Directory.Exists(usage))
        {
            var destination = Path.Combine(backupDirectory, "usage");
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(usage, "*.json"))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
        if (File.Exists(config) && !File.Exists(Path.Combine(backupDirectory, "config.json")))
            throw new IOException("备份 config.json 失败，已取消安装。");
        return backupDirectory;
    }

    /// <summary>Development tour helper: shows a synthetic "update downloaded but unsigned" state without network or files.</summary>
    internal void ShowUpdateForTour(UpdateInfo info, string installerPath, string sha256)
    {
        _availableUpdate = info;
        _downloadedInstallerPath = installerPath;
        _downloadedInstallerHash = sha256;
        _installerSignature = UpdateSignatureState.Unsigned;
        UpdateStatusText.Foreground = (Brush)FindResource("AmberBrush");
        UpdateStatusText.Text = $"发现新版本 v{info.LatestVersion}（当前 v{CurrentAppVersion()}）。";
        RefreshUpdateUi();
    }

    // ------------------------------------------------------------------ settings actions

    private void LoadSettingsFields()
    {
        var cfg = _service.Config;
        _suppressAutoStart = true;
        AutoStartCheck.IsChecked = cfg.AutoStart;
        _suppressAutoStart = false;
        AutoStartHint.Text = "";
        UnlockSavedText.Text = "";
        CopyHint.Text = "";
        RefreshUpdateUi();
        LoadPairingFields();
        // The settings card has just become visible; assign the field values after WPF has
        // completed a layout pass, otherwise a never-rendered TextBox can show up blank.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_loaded || _currentSection != "settings") return;
            var latest = _service.Config;
            TicketCountBox.Text = latest.UnlockTicketsPerDay.ToString();
            WaitSecondsBox.Text = latest.UnlockWaitSeconds.ToString();
            UnlockMinutesBox.Text = latest.UnlockDurationMinutes.ToString();
            var ai = latest.Ai ?? new AiJudgeConfig();
            AiEnabledCheck.IsChecked = ai.Enabled;
            AiReviewCheck.IsChecked = ai.ReviewEnabled;
            AiEndpointBox.Text = ai.Endpoint;
            AiModelBox.Text = ai.Model;
            AiKeyBox.Password = ai.ApiKey ?? "";
            AiFallbackCheck.IsChecked = ai.AllowWhenUnavailable;
            AiFallbackMinutesBox.Text = Math.Clamp(ai.FallbackUnlockMinutes, 1, 30).ToString();
            AiMaxRoundsBox.Text = Math.Clamp(ai.MaxRounds, 1, 10).ToString();
            AiSavedText.Text = "";
            AiTestText.Text = "";
            if (_service.ApiKeyUnavailable)
                ShowAiResult("之前保存的 API Key 无法在当前 Windows 用户下解密。原密文已保留，请重新填写 API Key；在填写前 AI 审核/复盘会视为未配置 Key。", false);
            else if (_service.ApiKeyMigrated)
            {
                AiSavedText.Text = "旧版明文 API Key 已在本机自动迁移为 Windows DPAPI 加密；如果它曾经以明文落盘，建议到 AI 服务商处重置一次旧 Key。";
                AiSavedText.Foreground = (Brush)FindResource("AmberBrush");
            }
            QuotaReminderPercentBox.Text = Math.Clamp(latest.QuotaReminderPercent, 0, 99).ToString();
            UnlockReminderSecondsBox.Text = Math.Clamp(latest.UnlockReminderSeconds, 0, 600).ToString();
            ReminderSoundCheck.IsChecked = latest.ReminderSound;
            ReminderSavedText.Text = "";
            UsageCategoriesBox.Text = string.Join(", ", latest.UsageCategories ?? new List<string>());
            CategoryLimitsBox.Text = string.Join(Environment.NewLine,
                (latest.CategoryLimits ?? new Dictionary<string, int>())
                    .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(p => $"{p.Key}={p.Value}"));
            UsageCategoriesSavedText.Text = "";
        }));
    }

    private void LoadPairingFields()
    {
        PairingSavedText.Text = "";
        PairingActionText.Text = "";
        if (_app.IsTourMode && _tourPairingInvite is not null)
        {
            _pairingInvite = _tourPairingInvite;
            _pairingClientId = "client-tour-000001";
            _pairingInviteExpiresUtc = DateTime.UtcNow.AddSeconds(90);
            SetPairingInviteText(_tourPairingInvite);
            PairingExpiryText.Text = "有效期还剩 90 秒";
            PairingSavedText.Text = "配对串已生成：复制后粘贴到浏览器扩展弹窗，再点「导入配对串」。首次认证需在 2 分钟内完成。";
            CreatePairingCodeButton.IsEnabled = true;
            RefreshPairingList(force: true);
            return;
        }
        var server = _app.Server;
        CreatePairingCodeButton.IsEnabled = server is not null && server.IsRunning;
        if (server is null || !server.IsRunning)
        {
            _pairingInvite = "";
            _pairingInviteExpiresUtc = null;
            SetPairingInviteText("");
            PairingExpiryText.Text = _app.IsTourMode ? "界面巡检模式不启动本机接口。" : "本机接口未运行。";
            PairingActionText.Text = _app.IsTourMode ? "" : ("本机接口未启动：" + (_app.ServerError ?? "未知原因"));
        }
        else if (_pairingInviteExpiresUtc is { } expires && expires > DateTime.UtcNow && _pairingInvite.Length > 0)
        {
            SetPairingInviteText(_pairingInvite);
            UpdatePairingCountdown();
        }
        else
        {
            _pairingInvite = "";
            _pairingInviteExpiresUtc = null;
            SetPairingInviteText("");
            PairingExpiryText.Text = "";
        }
        RefreshPairingList(force: true);
    }

    private void UpdatePairingCountdown()
    {
        if (_pairingInvite.Length == 0 || _pairingInviteExpiresUtc is null) return;
        var remaining = _pairingInviteExpiresUtc.Value - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            ClearPairingClipboardIfMatches(_pairingInvite);
            _pairingInvite = "";
            _pairingInviteExpiresUtc = null;
            SetPairingInviteText("");
            PairingExpiryText.Text = "配对串已过期，请重新生成。";
            return;
        }
        SetPairingInviteText(_pairingInvite);
        PairingExpiryText.Text = $"有效期还剩 {(int)Math.Ceiling(remaining.TotalSeconds)} 秒";
    }

    private void SetPairingInviteText(string text)
    {
        PairingInviteText.Text = text;
        PairingInviteText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearPairingClipboardIfMatches(string invite)
    {
        if (_app.IsTourMode || string.IsNullOrEmpty(invite)) return;
        try
        {
            if (Clipboard.ContainsText() && string.Equals(Clipboard.GetText().Trim(), invite, StringComparison.Ordinal))
                Clipboard.Clear();
        }
        catch { /* clipboard may be busy; it is best effort */ }
    }

    private void RefreshPairingList(bool force = false)
    {
        var server = _app.Server;
        var tour = _app.IsTourMode && _tourPairingClients is not null;
        IReadOnlyList<PairingClientInfo> clients = tour ? _tourPairingClients! : server?.PairedClients ?? Array.Empty<PairingClientInfo>();
        if (!tour && _pairingInvite.Length > 0
            && clients.Any(c => string.Equals(c.Id, _pairingClientId, StringComparison.Ordinal) && c.LastSeenUtc != default))
        {
            ClearPairingClipboardIfMatches(_pairingInvite);
            _pairingInvite = "";
            _pairingInviteExpiresUtc = null;
            SetPairingInviteText("");
            PairingExpiryText.Text = "";
            PairingSavedText.Text = "配对串已被浏览器导入，配对成功。";
        }
        var signature = string.Join("|", clients.Select(c => c.Id + ":" + c.LastSeenUtc.Ticks));
        if (!force && signature == _pairingListSignature) return;
        _pairingListSignature = signature;
        PairedClientsList.ItemsSource = clients;
        PairedClientsList.Visibility = clients.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PairingEmptyText.Visibility = clients.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (tour)
        {
            PairingEmptyText.Visibility = Visibility.Collapsed;
        }
        else if (server is null || !server.IsRunning)
        {
            PairingEmptyText.Text = _app.IsTourMode ? "界面巡检模式不启动本机接口，无法配对。" : "本机接口未运行，无法查看或生成配对。";
        }
        else
        {
            PairingEmptyText.Text = "还没有配对任何浏览器。";
            if (!string.IsNullOrEmpty(server.PairingWarning)) PairingActionText.Text = server.PairingWarning;
        }
    }

    /// <summary>Synthetic pairing state for the UI screenshot tour only; never contacts the API.</summary>
    internal void ShowPairingForTour()
    {
        _tourPairingInvite = "ANCHORPAIR1.client-tour-000001.tourSecret-tourSecret-tourSecret-1234";
        _tourPairingClients = new List<PairingClientInfo>
        {
            new()
            {
                Id = "tour-client", Name = "Microsoft Edge 扩展",
                CreatedUtc = DateTime.UtcNow.AddMinutes(-18), LastSeenUtc = DateTime.UtcNow.AddSeconds(-8),
            },
            new()
            {
                Id = "tour-client-2", Name = "Chrome 扩展",
                CreatedUtc = DateTime.UtcNow.AddDays(-2), LastSeenUtc = DateTime.UtcNow.AddHours(-3),
            },
        };
    }

    private void CreatePairingCode_Click(object sender, RoutedEventArgs e)
    {
        var server = _app.Server;
        if (server is null || !server.IsRunning)
        {
            PairingActionText.Text = "本机接口未运行，无法生成配对串：" + (_app.ServerError ?? "未知原因");
            return;
        }
        if (!server.TryCreatePairingInvite(out var info, out var error) || info is null)
        {
            PairingActionText.Text = error;
            return;
        }
        _pairingInvite = info.Invite;
        _pairingClientId = info.ClientId;
        _pairingInviteExpiresUtc = info.ExpiresUtc;
        SetPairingInviteText(info.Invite);
        PairingExpiryText.Text = "有效期还剩 " + (int)Math.Ceiling((info.ExpiresUtc - DateTime.UtcNow).TotalSeconds) + " 秒";
        PairingSavedText.Text = "配对串已生成：点「复制配对串」，在浏览器扩展弹窗里粘贴导入。首次认证需在 2 分钟内完成；成功后绑定当前浏览器配置并长期有效，请勿分享给别的浏览器。";
        PairingActionText.Text = "";
        RefreshPairingList(force: true);
    }

    private void CopyPairing_Click(object sender, RoutedEventArgs e)
    {
        if (_pairingInvite.Length == 0)
        {
            PairingActionText.Text = "先点「生成配对串」。";
            return;
        }
        try
        {
            Clipboard.SetText(_pairingInvite);
            PairingSavedText.Text = "配对串已复制到剪贴板：粘贴到浏览器扩展弹窗的配对框，再点「导入配对串」。";
            PairingActionText.Text = "";
        }
        catch (Exception ex)
        {
            PairingActionText.Text = "复制失败，请手动选中上面的配对串复制：" + ex.Message;
        }
    }

    private void RevokePairing_Click(object sender, RoutedEventArgs e)
    {
        var server = _app.Server;
        if (server is null || !server.IsRunning)
        {
            PairingActionText.Text = "本机接口未运行，无法撤销配对。";
            return;
        }
        if (PairedClientsList.SelectedItem is not PairingClientInfo client)
        {
            PairingActionText.Text = "先在列表里选中要撤销的浏览器。";
            return;
        }
        if (MessageBox.Show(this, $"撤销「{client.Name}」的配对？\n\n撤销后这个浏览器扩展需要重新导入配对串才能继续上报网站时长。", "锚点 · 撤销浏览器配对",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        var removed = server.RevokePairingClient(client.Id);
        PairingActionText.Text = removed
            ? $"已撤销「{client.Name}」的配对。"
            : (server.PairingWarning ?? "这个浏览器已经不在配对列表里，或撤销信息保存失败。");
        RefreshPairingList(force: true);
    }

    private void RefreshPairing_Click(object sender, RoutedEventArgs e)
    {
        PairingActionText.Text = "";
        RefreshPairingList(force: true);
    }

    private void LoadNightFields()
    {
        var cfg = _service.Config;
        var night = cfg.NightLock ?? new NightLockConfig();
        NightLockCheck.IsChecked = night.Enabled;
        NightIncludeRulelessCheck.IsChecked = night.IncludeRuleless;
        NightStartBox.Text = night.Start;
        NightEndBox.Text = night.End;
        NightSavedText.Text = "";
        LoadNightScopeOptions(cfg, night);
    }

    private void LoadNightScopeOptions(AnchorConfig cfg, NightLockConfig night)
    {
        var selectedCategories = new HashSet<string>(night.ScopeCategories ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var selectedTargets = new HashSet<string>(night.ScopeTargets ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        _nightCategoryVms.Clear();
        foreach (var category in (cfg.UsageCategories ?? new List<string>())
                     .Select(c => (c ?? "").Trim())
                     .Where(c => c.Length > 0 && c != "未分类")
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var enabledCount = CountEnabledRulesInCategory(cfg, category);
            _nightCategoryVms.Add(new NightScopeOptionVm
            {
                Key = category,
                Label = enabledCount > 0 ? $"{category}（{enabledCount} 条启用规则）" : $"{category}（暂无启用规则）",
                IsSelected = selectedCategories.Contains(category),
            });
        }
        _nightRuleVms.Clear();
        foreach (var option in BuildNightRuleOptions(cfg))
        {
            _nightRuleVms.Add(new NightScopeOptionVm
            {
                Key = option.Key,
                Label = option.Label,
                Detail = option.Detail,
                IsSelected = selectedTargets.Contains(option.Key),
            });
        }
        NightScopeAll.IsChecked = night.ScopeAll;
        NightScopeAll.Content = night.IncludeRuleless ? "全部（含已分类未设限）" : "全部已启用规则";
        NightScopeSelected.IsChecked = !night.ScopeAll;
        NightScopePanel.Visibility = night.ScopeAll ? Visibility.Collapsed : Visibility.Visible;
        NightScopeEmpty.Visibility = _nightCategoryVms.Count == 0 && _nightRuleVms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NightScope_Changed(object sender, RoutedEventArgs e)
    {
        if (NightScopePanel is null || NightScopeSelected is null) return;
        NightScopePanel.Visibility = NightScopeSelected.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NightIncludeRuleless_Changed(object sender, RoutedEventArgs e)
    {
        if (NightScopeAll is null || NightIncludeRulelessCheck is null) return;
        NightScopeAll.Content = NightIncludeRulelessCheck.IsChecked == true ? "全部（含已分类未设限）" : "全部已启用规则";
    }

    private static int CountEnabledRulesInCategory(AnchorConfig cfg, string category)
    {
        var count = 0;
        foreach (var rule in cfg.AppRules)
        {
            if (!rule.Enabled) continue;
            var key = RuleEvaluator.ServiceId(cfg, "app:" + RuleEvaluator.NormalizeProcessName(rule.ProcessName));
            if (string.Equals(RuleEvaluator.GetCategoryForService(cfg, key), category, StringComparison.OrdinalIgnoreCase)) count++;
        }
        foreach (var rule in cfg.SiteRules)
        {
            if (!rule.Enabled) continue;
            var key = RuleEvaluator.ServiceId(cfg, "site:" + RuleEvaluator.NormalizeDomain(rule.Domain));
            if (string.Equals(RuleEvaluator.GetCategoryForService(cfg, key), category, StringComparison.OrdinalIgnoreCase)) count++;
        }
        return count;
    }

    private sealed class NightRuleAcc
    {
        public List<string> Names { get; } = new();
        public bool HasApp;
        public bool HasSite;
        public bool Enabled;
    }

    private static List<(string Key, string Label, string Detail)> BuildNightRuleOptions(AnchorConfig cfg)
    {
        var map = new Dictionary<string, NightRuleAcc>(StringComparer.OrdinalIgnoreCase);
        void Add(string rawTarget, bool isApp, string name, bool enabled)
        {
            var key = RuleEvaluator.ServiceId(cfg, rawTarget);
            if (key.Length == 0) return;
            if (!map.TryGetValue(key, out var acc)) map[key] = acc = new NightRuleAcc();
            var trimmed = (name ?? "").Trim();
            if (trimmed.Length > 0 && !acc.Names.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) acc.Names.Add(trimmed);
            acc.HasApp |= isApp;
            acc.HasSite |= !isApp;
            acc.Enabled |= enabled;
        }
        foreach (var rule in cfg.AppRules)
        {
            var process = RuleEvaluator.NormalizeProcessName(rule.ProcessName);
            if (process.Length == 0) continue;
            Add("app:" + process, true, string.IsNullOrWhiteSpace(rule.DisplayName) ? process : rule.DisplayName, rule.Enabled);
        }
        foreach (var rule in cfg.SiteRules)
        {
            var domain = RuleEvaluator.NormalizeDomain(rule.Domain);
            if (domain.Length == 0) continue;
            Add("site:" + domain, false, string.IsNullOrWhiteSpace(rule.DisplayName) ? domain : rule.DisplayName, rule.Enabled);
        }
        var result = new List<(string Key, string Label, string Detail)>();
        foreach (var pair in map)
        {
            var acc = pair.Value;
            var kind = acc.HasApp && acc.HasSite ? "应用 + 网站" : acc.HasApp ? "应用" : "网站";
            var state = acc.Enabled ? "已启用" : "未启用，启用后生效";
            var category = RuleEvaluator.GetCategoryForService(cfg, pair.Key);
            var categoryText = string.IsNullOrWhiteSpace(category) ? "未分类" : category;
            var label = acc.Names.Count > 0 ? string.Join(" / ", acc.Names) : pair.Key;
            result.Add((pair.Key, label, $"{kind} · {state} · 分类：{categoryText}"));
        }
        return result.OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void SaveReminderSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(QuotaReminderPercentBox.Text.Trim(), out var percent) || percent < 0 || percent > 99)
        {
            ShowReminderResult("每日额度提醒阈值需要是 0–99 的整数（0 表示关闭）。", false);
            return;
        }
        if (!int.TryParse(UnlockReminderSecondsBox.Text.Trim(), out var lead) || lead < 0 || lead > 600)
        {
            ShowReminderResult("解锁到期提前提醒需要是 0–600 的整数秒（0 表示关闭）。", false);
            return;
        }
        try
        {
            var sound = ReminderSoundCheck.IsChecked == true;
            var applied = _service.UpdateConfig(cfg =>
            {
                cfg.QuotaReminderPercent = percent;
                cfg.UnlockReminderSeconds = lead;
                cfg.ReminderSound = sound;
            });
            ShowReminderResult(applied ? "已保存提醒设置" : "已加入冷却：提醒设置约 15 分钟后生效", true);
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save reminder settings failed: " + ex);
            ShowReminderResult("保存失败：" + ex.Message, false);
        }
    }

    private void ShowReminderResult(string text, bool ok)
    {
        ReminderSavedText.Text = text;
        ReminderSavedText.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush");
    }

    private void SaveUsageCategories_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var parts = (UsageCategoriesBox.Text ?? "")
                .Split(new[] { ',', '，', '、', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0 && s != "未分类")
                .Select(s => s.Length > 30 ? s[..30] : s)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(30)
                .ToList();

            var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var badLines = new List<string>();
            foreach (var rawLine in (CategoryLimitsBox.Text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                var separator = line.IndexOfAny(new[] { '=', '＝', ':', '：' });
                if (separator <= 0)
                {
                    badLines.Add(line);
                    continue;
                }
                var name = line[..separator].Trim();
                var valueText = line[(separator + 1)..].Trim();
                if (name.Length == 0 || name == "未分类" || !int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) || minutes < 0)
                {
                    badLines.Add(line);
                    continue;
                }
                if (minutes == 0) continue; // 0 or a removed line = no category limit
                if (name.Length > 30) name = name[..30];
                limits[name] = Math.Min(minutes, 1440);
            }
            if (badLines.Count > 0)
            {
                UsageCategoriesSavedText.Foreground = (Brush)FindResource("DangerBrush");
                UsageCategoriesSavedText.Text = $"总限额格式不对：{badLines[0]}（应为“分类名=分钟”，例如 娱乐=60）";
                return;
            }

            var defaultCategories = new List<string> { "学习", "工作", "娱乐", "社交", "游戏", "其他" };
            var nextNames = new List<string>(parts.Count > 0 ? parts : defaultCategories);
            // Make sure a category that has a limit is also offered in the per-row category menu.
            foreach (var name in limits.Keys)
                if (!nextNames.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)))
                    nextNames.Add(name);
            var nextSet = new HashSet<string>(nextNames, StringComparer.OrdinalIgnoreCase);
            var current = _service.Config;
            var oldNames = DistinctCategoryNames(
                (current.UsageCategories ?? new List<string>())
                    .Concat((current.CategoryLimits ?? new Dictionary<string, int>()).Keys)
                    .Concat((current.ServiceCategories ?? new Dictionary<string, string>()).Values));
            var removed = oldNames.Where(n => !nextSet.Contains(n)).ToList();
            var impactful = removed
                .Select(n => (Name: n, Services: RuleEvaluator.CountCategoryServices(current, n), Limit: RuleEvaluator.GetCategoryLimitMinutes(current, n)))
                .Where(x => x.Services > 0 || x.Limit > 0)
                .ToList();
            if (impactful.Count > 0)
            {
                var lines = impactful.Select(x =>
                {
                    var bits = new List<string>();
                    if (x.Services > 0) bits.Add($"{x.Services} 个服务会回到「未分类」");
                    if (x.Limit > 0) bits.Add($"每日总限额 {x.Limit} 分钟会被移除");
                    return $"· {x.Name}：" + string.Join("，", bits);
                });
                var warning = $"保存后会删除以下 {impactful.Count} 个仍在使用的分类：\n\n{string.Join("\n", lines)}\n\n规则本身不会被删除；如果只想换名字，请取消后在下方「分类管理」里点「改名」，服务和限额会一起迁移。\n\n确定继续保存吗？";
                if (MessageBox.Show(this, warning, "锚点 · 确认删除分类", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }
            var removedSet = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
            var applied = _service.UpdateConfig(cfg =>
            {
                cfg.UsageCategories = nextNames;
                cfg.CategoryLimits = limits;
                // Removing a category from the text boxes also moves its services back to 未分类.
                if (removedSet.Count > 0 && cfg.ServiceCategories is not null)
                {
                    foreach (var key in cfg.ServiceCategories.Keys.ToList())
                        if (removedSet.Contains((cfg.ServiceCategories[key] ?? "").Trim())) cfg.ServiceCategories.Remove(key);
                }
            });
            if (!applied)
            {
                ShowCategoryMessage("已加入冷却：分类/总限额修改约 15 分钟后生效，当前仍按原设置运行。", true);
                RefreshDashboard();
                return;
            }
            RefreshCategorySettingsFields();
            ShowCategoryMessage(
                (parts.Count > 0 ? $"已保存 {_service.Config.UsageCategories.Count} 个分类" : "已恢复默认分类")
                + (_service.Config.CategoryLimits.Count > 0 ? $"，{_service.Config.CategoryLimits.Count} 个分类设有总限额" : "，未设置分类总限额")
                + (removed.Count > 0 ? $"；已移除 {removed.Count} 个分类" : ""), true);
            _categoryLimitDirty = false; // the settings save replaces the category-limit editor's values too
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save usage categories failed: " + ex);
            UsageCategoriesSavedText.Foreground = (Brush)FindResource("DangerBrush");
            UsageCategoriesSavedText.Text = "保存失败：" + ex.Message;
        }
    }

    private void SaveNightLock_Click(object sender, RoutedEventArgs e)
    {
        var startText = NightStartBox.Text.Trim();
        var endText = NightEndBox.Text.Trim();
        if (!RuleEvaluator.TryParseClock(startText, out var start) || !RuleEvaluator.TryParseClock(endText, out var end))
        {
            ShowNightResult("时间格式不对，请用 24 小时制 HH:mm，例如 00:00 和 07:00。", false);
            return;
        }
        if (start == end)
        {
            ShowNightResult("开始时间和结束时间不能相同。", false);
            return;
        }
        var scopeAll = NightScopeAll.IsChecked == true;
        var selectedCategories = _nightCategoryVms.Where(v => v.IsSelected).Select(v => v.Key).ToList();
        var selectedTargets = _nightRuleVms.Where(v => v.IsSelected).Select(v => v.Key).ToList();
        if (!scopeAll && selectedCategories.Count == 0 && selectedTargets.Count == 0)
        {
            ShowNightResult("已选择只对部分软件/分类生效，请至少勾选一个分类或软件/网站；想全部生效请选择上面的「全部」范围。", false);
            return;
        }
        try
        {
            var normalizedStart = start.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            var normalizedEnd = end.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            var enabled = NightLockCheck.IsChecked == true;
            var applied = _service.UpdateConfig(cfg =>
            {
                cfg.NightLock ??= new NightLockConfig();
                cfg.NightLock.Enabled = enabled;
                cfg.NightLock.Start = normalizedStart;
                cfg.NightLock.End = normalizedEnd;
                cfg.NightLock.ScopeAll = scopeAll;
                cfg.NightLock.IncludeRuleless = NightIncludeRulelessCheck.IsChecked == true;
                cfg.NightLock.ScopeCategories = selectedCategories.ToList();
                cfg.NightLock.ScopeTargets = selectedTargets.ToList();
            });
            if (!applied)
            {
                ShowNightResult("已加入冷却：放宽夜间保护的修改约 15 分钟后生效，当前仍按原夜间设置运行。", true);
                RefreshDashboard();
                return;
            }
            NightStartBox.Text = normalizedStart;
            NightEndBox.Text = normalizedEnd;
            var savedNight = _service.Config.NightLock ?? new NightLockConfig();
            LoadNightScopeOptions(_service.Config, savedNight);
            var scopeNote = scopeAll
                ? (savedNight.IncludeRuleless ? "全部（含已分类未设限）" : "全部已启用规则")
                : $"{savedNight.ScopeCategories.Count} 个分类 · {savedNight.ScopeTargets.Count} 个软件/网站";
            ShowNightResult(enabled ? $"已保存：每天 {normalizedStart}–{normalizedEnd} 统一夜间禁用（{scopeNote}）" : "已保存（统一夜间禁用关闭）", true);
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save night lock failed: " + ex);
            ShowNightResult("保存失败：" + ex.Message, false);
        }
    }

    private void ShowNightResult(string text, bool ok)
    {
        NightSavedText.Text = text;
        NightSavedText.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush");
    }

    /// <summary>Validates and builds an AI config from the fields currently in the form (unsaved changes included).</summary>
    private bool TryReadAiSettings(out AiJudgeConfig ai, out string error)
    {
        ai = new AiJudgeConfig();
        error = "";
        var endpoint = AiEndpointBox.Text.Trim();
        var model = AiModelBox.Text.Trim();
        if (endpoint.Length == 0)
        {
            error = "请填写 API 地址，例如 https://api.deepseek.com/chat/completions。";
            return false;
        }
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "API 地址需要是 http(s) 开头的完整地址，例如 https://api.deepseek.com/chat/completions。";
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            error = "除本机模型（127.0.0.1 / localhost）外，请使用 https，避免理由和 API Key 明文经过网络。";
            return false;
        }
        if (model.Length == 0)
        {
            error = "请填写模型名称，例如 deepseek-chat。";
            return false;
        }
        if (!int.TryParse(AiMaxRoundsBox.Text.Trim(), out var maxRounds) || maxRounds < 1 || maxRounds > 10)
        {
            error = "最多协商轮数需要是 1–10 的整数。";
            return false;
        }
        if (!int.TryParse(AiFallbackMinutesBox.Text.Trim(), out var fallbackMinutes) || fallbackMinutes < 1 || fallbackMinutes > 30)
        {
            error = "AI 不可用备用分钟数需要是 1–30 的整数。";
            return false;
        }
        ai = new AiJudgeConfig
        {
            Enabled = AiEnabledCheck.IsChecked == true,
            ReviewEnabled = AiReviewCheck.IsChecked == true,
            Endpoint = endpoint,
            Model = model,
            ApiKey = AiKeyBox.Password.Trim(),
            AllowWhenUnavailable = AiFallbackCheck.IsChecked == true,
            FallbackUnlockMinutes = fallbackMinutes,
            MaxRounds = maxRounds,
            TimeoutSeconds = _service.Config.Ai?.TimeoutSeconds ?? 30,
        };
        return true;
    }

    private void SaveAiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadAiSettings(out var ai, out var error))
        {
            ShowAiResult(error, false);
            return;
        }
        try
        {
            var applied = _service.UpdateConfig(cfg =>
            {
                cfg.Ai ??= new AiJudgeConfig();
                cfg.Ai.Enabled = ai.Enabled;
                cfg.Ai.ReviewEnabled = ai.ReviewEnabled;
                cfg.Ai.Endpoint = ai.Endpoint;
                cfg.Ai.Model = ai.Model;
                cfg.Ai.ApiKey = ai.ApiKey;
                cfg.Ai.AllowWhenUnavailable = ai.AllowWhenUnavailable;
                cfg.Ai.FallbackUnlockMinutes = ai.FallbackUnlockMinutes;
                cfg.Ai.MaxRounds = ai.MaxRounds;
            });
            if (!applied)
            {
                ShowAiResult("已加入冷却：放宽 AI 审核的修改约 15 分钟后生效，当前仍按原 AI 设置运行。", true);
                RefreshDashboard();
                return;
            }
            ShowAiResult($"已保存（AI 解锁审核{(ai.Enabled ? "开启" : "关闭")} · AI 复盘{(ai.ReviewEnabled ? "开启" : "关闭")}）"
                + (_service.ApiKeyUnavailable ? "；之前的 Key 仍无法解密，请重新填写 API Key" : ""), true);
            AiTestText.Text = "";
            InvalidateReviewCache();
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save AI settings failed: " + ex);
            ShowAiResult("保存失败：" + ex.Message, false);
        }
    }

    private async void TestAiConnection_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadAiSettings(out var ai, out var error))
        {
            ShowAiTestResult(error, false);
            return;
        }
        TestAiButton.IsEnabled = false;
        ShowAiTestResult("正在向 AI 服务发送一条小测试请求，请稍候…", true);
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await _service.TestAiConnectionAsync(ai);
            watch.Stop();
            if (result.Success)
                ShowAiTestResult($"连接成功（{watch.ElapsedMilliseconds} ms）：{result.Message}。此测试不会保存设置、扣券或生成解锁记录。", true);
            else
                ShowAiTestResult("连接失败：" + (string.IsNullOrWhiteSpace(result.Error) ? "未知错误" : result.Error), false);
        }
        catch (Exception ex)
        {
            AppLog.Write("test AI connection failed: " + ex);
            ShowAiTestResult("连接测试出错：" + ex.Message, false);
        }
        finally
        {
            TestAiButton.IsEnabled = true;
        }
    }

    private void ShowAiTestResult(string text, bool ok)
    {
        AiTestText.Text = text;
        AiTestText.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush");
    }

    private void ShowAiResult(string text, bool ok)
    {
        AiSavedText.Text = text;
        AiSavedText.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush");
    }

    private void SaveUnlockSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TicketCountBox.Text.Trim(), out var tickets) || tickets < 0 || tickets > 20)
        {
            ShowSettingResult("每天张数需要是 0–20 的整数。", false);
            return;
        }
        if (!int.TryParse(WaitSecondsBox.Text.Trim(), out var wait) || wait < 0 || wait > 3600)
        {
            ShowSettingResult("等待秒数需要是 0–3600 的整数。", false);
            return;
        }
        if (!int.TryParse(UnlockMinutesBox.Text.Trim(), out var duration) || duration < 1 || duration > 480)
        {
            ShowSettingResult("每次解锁分钟数需要是 1–480 的整数。", false);
            return;
        }
        try
        {
            var applied = _service.UpdateConfig(cfg =>
            {
                cfg.UnlockTicketsPerDay = tickets;
                cfg.UnlockWaitSeconds = wait;
                cfg.UnlockDurationMinutes = duration;
            });
            ShowSettingResult(applied ? "已保存" : "已加入冷却：放宽解锁规则约 15 分钟后生效，当前仍按原设置运行", true);
            RefreshDashboard();
        }
        catch (Exception ex)
        {
            AppLog.Write("save unlock settings failed: " + ex);
            ShowSettingResult("保存失败：" + ex.Message, false);
        }
    }

    private void ShowSettingResult(string text, bool ok)
    {
        UnlockSavedText.Text = text;
        UnlockSavedText.Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush");
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoStart || !_loaded) return;
        var enabled = AutoStartCheck.IsChecked == true;
        try
        {
            AutoStartManager.Apply(enabled);
            _service.UpdateConfig(cfg => cfg.AutoStart = enabled);
            AutoStartHint.Text = enabled
                ? "已加入当前用户启动项：下次登录 Windows 后自动运行。"
                : "已从当前用户启动项移除。";
        }
        catch (Exception ex)
        {
            AppLog.Write("auto start failed: " + ex);
            _suppressAutoStart = true;
            AutoStartCheck.IsChecked = !enabled;
            _suppressAutoStart = false;
            MessageBox.Show(this, "设置开机自启失败：" + ex.Message, "锚点", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_service.RootDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("open data dir failed: " + ex);
            MessageBox.Show(this, "打开目录失败：" + ex.Message, "锚点", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopyDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_service.RootDir);
            CopyHint.Text = "已复制到剪贴板";
        }
        catch (Exception ex)
        {
            AppLog.Write("copy data dir failed: " + ex);
            CopyHint.Text = "复制失败";
        }
    }

    private void OpenExtensionFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _app.ExtensionDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            MessageBox.Show(this, "没有找到扩展目录。发布包中它位于 Anchor.exe 同级的 extension 文件夹。", "锚点",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("open extension dir failed: " + ex);
            MessageBox.Show(this, "打开扩展目录失败：" + ex.Message, "锚点", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static int GetSeconds(Dictionary<string, int> map, string key)
    {
        if (map.TryGetValue(key, out var exact)) return exact;
        foreach (var pair in map)
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return 0;
    }

    private void UpdateNightHero(AnchorConfig cfg, DateTime now)
    {
        var night = cfg.NightLock ?? new NightLockConfig();
        var affectedApps = cfg.AppRules.Count(r => r.Enabled
            && RuleEvaluator.IsNightLockInScope(cfg, "app:" + RuleEvaluator.NormalizeProcessName(r.ProcessName)));
        var affectedSites = cfg.SiteRules.Count(r => r.Enabled
            && RuleEvaluator.IsNightLockInScope(cfg, "site:" + RuleEvaluator.NormalizeDomain(r.Domain)));
        var scopeText = night.ScopeAll
            ? "全部已启用规则"
            : $"{night.ScopeCategories?.Count ?? 0} 个分类 · {night.ScopeTargets?.Count ?? 0} 个软件/网站";
        if (night.IncludeRuleless)
            scopeText += "（含已分类未设限）";
        NightHeroRules.Text = $"受影响的已启用规则：{affectedApps} 条应用 · {affectedSites} 条网站 · 范围：{scopeText}";
        var scopePhrase = night.ScopeAll ? "所有已启用的规则" : "范围内的已启用规则";
        if (night.IncludeRuleless) scopePhrase += "以及范围内已分类的未设限程序/网站";
        if (!night.Enabled)
        {
            NightHeroBadge.Background = (Brush)FindResource("SurfaceAltBrush");
            NightHeroBadgeText.Foreground = (Brush)FindResource("MutedBrush");
            NightHeroBadgeText.Text = "NIGHT · 已关闭";
            NightHeroTitle.Text = "统一夜间禁用已关闭。";
            NightHeroSubtitle.Text = $"开启后，{scopePhrase}会在设定时段被拦截（范围可选全部，或只选部分软件/分类），不管当天额度是否用完。";
            return;
        }
        if (RuleEvaluator.IsNightLockActive(cfg, now))
        {
            NightHeroBadge.Background = (Brush)FindResource("AmberBgBrush");
            NightHeroBadgeText.Foreground = (Brush)FindResource("AmberBrush");
            NightHeroBadgeText.Text = "NIGHT · 生效中";
            NightHeroTitle.Text = "现在是统一夜间禁用时段。";
            NightHeroSubtitle.Text = $"每天 {night.Start}–{night.End}，{scopePhrase}都会被拦截。到 {night.End} 结束；能否临时继续由多轮 AI 协商或普通解锁券决定，批准的分钟数一到会再次拦截。";
        }
        else
        {
            NightHeroBadge.Background = (Brush)FindResource("AccentDimBrush");
            NightHeroBadgeText.Foreground = (Brush)FindResource("AccentSoftBrush");
            NightHeroBadgeText.Text = "NIGHT · 已就绪";
            NightHeroTitle.Text = $"每天 {night.Start}–{night.End}，一起休息。";
            NightHeroSubtitle.Text = $"下一个夜间时段从 {night.Start} 开始：届时{scopePhrase}都会被拦截，不管当天额度还剩多少。到 {night.End} 后恢复各规则自己的判断。";
        }
    }

    /// <summary>Compact duration for the four narrow overview cards (e.g. "1 小时 12 分").</summary>
    private static string FormatStat(int seconds)
    {
        if (seconds <= 0) return "0 分钟";
        if (seconds < 60) return "<1 分钟";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes} 分钟";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} 小时" : $"{hours} 小时 {rest} 分";
    }
}
