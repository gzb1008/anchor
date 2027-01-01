using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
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
    private readonly ObservableCollection<HistoryServiceVm> _historyServices = new();
    private readonly ObservableCollection<HistoryCategoryVm> _historyCategories = new();
    private readonly ObservableCollection<CategoryManagerVm> _categoryManagerVms = new();
    private readonly ObservableCollection<NightScopeOptionVm> _nightCategoryVms = new();
    private readonly ObservableCollection<NightScopeOptionVm> _nightRuleVms = new();
    private readonly Dictionary<DateTime, DailyUsage?> _historyPastCache = new();
    private DateTime _historyCacheDay = DateTime.MinValue;
    private DateTime? _historySelectedDate;
    private string _historySignature = "";
    private string _historyDetailSignature = "";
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

    public MainWindow(AnchorService service, App app)
    {
        _service = service;
        _app = app;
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
        HistoryServiceList.ItemsSource = _historyServices;
        HistoryCategoryList.ItemsSource = _historyCategories;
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

    private void SelectNav(string section)
    {
        var target = section switch
        {
            "history" => NavHistory,
            "apps" => NavApps,
            "sites" => NavSites,
            "night" => NavNight,
            "unlocks" => NavUnlocks,
            "settings" => NavSettings,
            _ => NavOverview,
        };
        section = section == "history" || section == "apps" || section == "sites" || section == "night" || section == "unlocks" || section == "settings" ? section : "overview";
        if (target.IsChecked == true) ApplySection(section);
        else target.IsChecked = true;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (ReferenceEquals(sender, NavApps)) ApplySection("apps");
        else if (ReferenceEquals(sender, NavHistory)) ApplySection("history");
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
        AppRulesPanel.Visibility = section == "apps" ? Visibility.Visible : Visibility.Collapsed;
        SiteRulesPanel.Visibility = section == "sites" ? Visibility.Visible : Visibility.Collapsed;
        NightPanel.Visibility = section == "night" ? Visibility.Visible : Visibility.Collapsed;
        UnlockPanel.Visibility = section == "unlocks" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = section == "settings" ? Visibility.Visible : Visibility.Collapsed;
        switch (section)
        {
            case "history":
                PageTitle.Text = "历史用量";
                PageSubtitle.Text = "最近 7 天的节奏，和每一天的细节。";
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
                PageSubtitle.Text = "解锁成本、开机自启与本地数据。";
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
                MessageBox.Show(this, warning, "锚点 · 数据恢复", MessageBoxButton.OK, MessageBoxImage.Information)));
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

            SyncCategoryOptions(cfg);
            SyncCategoryLimitEditor(cfg, usage);
            SyncCategoryManager(cfg);
            SyncAppRules(cfg, usage, now);
            SyncSiteRules(cfg, usage, now);
            SyncActiveRules();
            SyncUsageReport(cfg, usage);
            if (_currentSection == "history") RefreshHistory(cfg, usage);
            if (_currentSection == "unlocks") RefreshUnlockRecords(usage, now);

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
            var nightLine = night.Enabled
                ? $"统一夜间禁用：已开启（每天 {night.Start}–{night.End}）—— 时段内所有已启用规则都被拦截，AI 协商并接受报价或普通解锁券扣券后才可临时继续，分钟数到点或时段结束后按规则重新判断。"
                : "统一夜间禁用：未开启。";
            var aiLine = cfg.Ai is not null && cfg.Ai.Enabled
                ? $"AI 审核：已开启（{cfg.Ai.Model}，最多 {Math.Clamp(cfg.Ai.MaxRounds, 1, 10)} 轮协商）—— 你写理由和期望时长，AI 给出报价、还价或拒绝；接受报价并消耗一张券才解锁，本次时长按 AI 最终报价（1–{cfg.UnlockDurationMinutes} 分钟）到点重新拦截；AI 不可用时{(cfg.Ai.AllowWhenUnavailable ? "提出按单次上限放行的备用报价" : "暂停解锁且不扣券")}。"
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
        }
        catch (Exception ex)
        {
            AppLog.Write("RefreshDashboard failed: " + ex);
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

    // Windows shell/system helper processes are noise in a "how did I spend my time" list.
    private static readonly HashSet<string> NoiseUsageProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "searchhost.exe", "searchapp.exe", "shellexperiencehost.exe", "startmenuexperiencehost.exe",
        "textinputhost.exe", "lockapp.exe", "applicationframehost.exe", "shellhost.exe", "widgets.exe",
        "widgetservice.exe", "widgetshost.exe", "runtimebroker.exe", "sihost.exe", "taskhostw.exe",
        "dwm.exe", "ctfmon.exe",
    };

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
    {
        return RuleEvaluator.BuildServiceUsage(cfg, usage)
            .Where(r => r.UsedSeconds > 0)
            .Where(r => !(r.ServiceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase)
                          && NoiseUsageProcesses.Contains(r.ServiceId[4..])))
            .ToList();
    }

    private static string DisplayUsageName(ServiceUsageInfo row)
    {
        if (row.HasAppRule || row.HasSiteRule) return row.Name;
        if (row.ServiceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase)) return FriendlyUsageName(row.ServiceId[4..]);
        if (row.ServiceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) return row.ServiceId[5..];
        return row.Name;
    }

    private static string FriendlyUsageName(string processName)
    {
        var p = RuleEvaluator.NormalizeProcessName(processName);
        return p switch
        {
            "msedge.exe" => "Microsoft Edge",
            "chrome.exe" => "Google Chrome",
            "firefox.exe" => "Mozilla Firefox",
            "explorer.exe" => "文件资源管理器",
            "bilibili.exe" => "哔哩哔哩",
            "steam.exe" => "Steam",
            "code.exe" => "Visual Studio Code",
            "pycharm64.exe" => "PyCharm",
            "idea64.exe" => "IntelliJ IDEA",
            "wechat.exe" => "微信",
            "weixin.exe" => "微信",
            "qq.exe" => "QQ",
            "windowsterminal.exe" => "Windows Terminal",
            "snippingtool.exe" => "截图工具",
            "devenv.exe" => "Visual Studio",
            _ => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p,
        };
    }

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
            _service.UpdateConfig(c => ok = RuleEvaluator.TryRenameCategory(c, vm.Name, newName, out error));
            if (!ok)
            {
                ShowCategoryMessage(string.IsNullOrWhiteSpace(error) ? "改名失败。" : error, false);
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
            _service.UpdateConfig(c => ok = RuleEvaluator.TryDeleteCategory(c, vm.Name, out affected, out error));
            if (!ok)
            {
                ShowCategoryMessage(string.IsNullOrWhiteSpace(error) ? "删除失败。" : error, false);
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
            _service.UpdateConfig(cfg => cfg.CategoryLimits = limits);
            _categoryLimitDirty = false;
            RefreshDashboard();
            SetCategoryLimitStatus("已保存分类总限额", "SuccessBrush");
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

    /// <summary>
    /// Builds the 7-day trend and the selected day's detail. Past days come from their usage files (loaded once
    /// and cached until the local day rolls over); today uses the live snapshot. Historical files are never written.
    /// </summary>
    private void RefreshHistory(AnchorConfig cfg, DailyUsage todayUsage)
    {
        var today = _service.Now.Date;
        if (_historyCacheDay != today)
        {
            _historyCacheDay = today;
            _historyPastCache.Clear();
            _historySignature = "";
            _historyDetailSignature = "";
            if (_historySelectedDate is null || _historySelectedDate > today || _historySelectedDate < today.AddDays(-6))
                _historySelectedDate = today;
        }
        var selected = (_historySelectedDate ?? today).Date;
        if (selected > today || selected < today.AddDays(-6)) selected = today;
        _historySelectedDate = selected;

        var stats = new List<(DateTime Date, DailyUsage? Usage, List<ServiceUsageInfo> Rows, int App, int Site, int Total)>();
        for (var i = 6; i >= 0; i--)
        {
            var date = today.AddDays(-i);
            DailyUsage? usage;
            if (date == today) usage = todayUsage;
            else if (!_historyPastCache.TryGetValue(date, out usage))
            {
                usage = _service.GetUsageForDate(date);
                _historyPastCache[date] = usage;
            }
            var rows = usage is null ? new List<ServiceUsageInfo>() : DisplayUsageRows(cfg, usage);
            var app = rows.Where(r => !r.ServiceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase)).Sum(r => r.UsedSeconds);
            var site = rows.Where(r => r.ServiceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase)).Sum(r => r.UsedSeconds);
            stats.Add((date, usage, rows, app, site, app + site));
        }

        var maxTotal = stats.Count == 0 ? 0 : stats.Max(s => s.Total);
        const double chartHeight = 130;
        var dayVms = stats.Select(s => new HistoryDayVm
        {
            Date = s.Date,
            DateLabel = s.Date.ToString("M/d", CultureInfo.InvariantCulture),
            WeekLabel = s.Date == today ? "今天" : s.Date.ToString("ddd", CultureInfo.GetCultureInfo("zh-CN")),
            TotalText = s.Total > 0 ? RuleVm.FormatMinutes(s.Total) : "—",
            AppBarHeight = maxTotal > 0 && s.App > 0 ? Math.Max(3, s.App * chartHeight / maxTotal) : 0,
            SiteBarHeight = maxTotal > 0 && s.Site > 0 ? Math.Max(3, s.Site * chartHeight / maxTotal) : 0,
            AppBarVisibility = s.App > 0 ? Visibility.Visible : Visibility.Collapsed,
            SiteBarVisibility = s.Site > 0 ? Visibility.Visible : Visibility.Collapsed,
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
        var recorded = stats.Count(s => s.Total > 0);
        var best = stats.OrderByDescending(s => s.Total).ThenBy(s => s.Date).FirstOrDefault();
        HistoryTotalText.Text = RuleVm.FormatMinutes(total7);
        HistoryAvgText.Text = RuleVm.FormatMinutes(total7 / 7);
        HistoryDaysText.Text = $"{recorded} / 7 天";
        HistoryBestText.Text = best.Total > 0
            ? $"{best.Date.ToString("M/d", CultureInfo.InvariantCulture)} · {RuleVm.FormatMinutes(best.Total)}"
            : "—";
        HistoryTrendSummary.Text = total7 > 0 ? $"7 天合计 {RuleVm.FormatMinutes(total7)}" : "";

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
        HistoryDetailSub.Text = $"应用 {RuleVm.FormatMinutes(appSeconds)} · 网站 {RuleVm.FormatMinutes(siteSeconds)} · 拦截 {blocks} 次 · 解锁 {unlocks} 次";
        HistoryDetailSummary.Text = totalSeconds > 0 ? $"合计 {RuleVm.FormatMinutes(totalSeconds)}" : "";
        var hasData = rows.Count > 0;
        HistoryDetailBody.Visibility = hasData ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmptyText.Visibility = hasData ? Visibility.Collapsed : Visibility.Visible;

        var detailSignature = $"{date:yyyyMMdd}|{blocks}|{unlocks}|" + string.Join("|", rows.Select(r => $"{r.ServiceId}:{r.UsedSeconds}:{r.Category}"));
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
            _service.UpdateConfig(cfg =>
            {
                var serviceId = RuleEvaluator.ServiceId(cfg, target);
                cfg.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (cat.Length == 0 || cat == "未分类") cfg.ServiceCategories.Remove(serviceId);
                else cfg.ServiceCategories[serviceId] = cat;
            });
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
            _service.UpdateConfig(cfg =>
            {
                cfg.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (cat.Length == 0 || cat == "未分类") cfg.ServiceCategories.Remove(vm.ServiceId);
                else cfg.ServiceCategories[vm.ServiceId] = cat;
            });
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
            AppLog.Write($"unlock records exported: {filtered.Count} rows -> {dialog.FileName}");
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
            _service.UpdateConfig(cfg =>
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
            _service.UpdateConfig(cfg => cfg.AppRules.Add(newRule));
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
            _service.UpdateConfig(cfg =>
            {
                var index = cfg.AppRules.FindIndex(r => r.Id == updated.Id);
                if (index >= 0) cfg.AppRules[index] = updated;
            });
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
        _service.UpdateConfig(cfg => cfg.AppRules.RemoveAll(r => r.Id == vm.Id));
        RefreshDashboard();
    }

    private void AddSite_Click(object sender, RoutedEventArgs e)
    {
        var editor = new RuleEditorWindow(isSite: true, existingApp: null, existingSite: null,
            existingTargets: _service.Config.SiteRules.Select(r => r.Domain)) { Owner = this };
        if (editor.ShowDialog() == true && editor.ResultSite is not null)
        {
            var newRule = editor.ResultSite;
            _service.UpdateConfig(cfg => cfg.SiteRules.Add(newRule));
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
            _service.UpdateConfig(cfg =>
            {
                var index = cfg.SiteRules.FindIndex(r => r.Id == updated.Id);
                if (index >= 0) cfg.SiteRules[index] = updated;
            });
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
        _service.UpdateConfig(cfg => cfg.SiteRules.RemoveAll(r => r.Id == vm.Id));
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
            _installerSignature = AuthenticodeVerifier.Verify(destination);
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

    private void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is not { HasUpdate: true } info || _downloadedInstallerPath is null || _installerSignature != UpdateSignatureState.Trusted) return;
        if (!File.Exists(_downloadedInstallerPath))
        {
            UpdateStatusText.Foreground = (Brush)FindResource("DangerBrush");
            UpdateStatusText.Text = "安装包文件不存在，请点「重新下载」。";
            return;
        }
        var answer = MessageBox.Show(this,
            $"即将安装 v{info.LatestVersion}。\n\n安装前会把本机配置和用量备份到数据目录的 updates\\backup-v{CurrentAppVersion()}-<时间> 子文件夹。\n\n随后安装程序会关闭当前锚点、静默安装并重新启动。\n\n确定继续吗？",
            "锚点 · 安装更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            var backupDirectory = BackupBeforeUpdate();
            var startInfo = new ProcessStartInfo(_downloadedInstallerPath) { UseShellExecute = false };
            startInfo.ArgumentList.Add("/VERYSILENT");
            startInfo.ArgumentList.Add("/SUPPRESSMSGBOXES");
            startInfo.ArgumentList.Add("/NORESTART");
            startInfo.ArgumentList.Add("/ANCHORRESTART=1");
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
        if (File.Exists(config)) File.Copy(config, Path.Combine(backupDirectory, "config.json"), overwrite: true);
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
            AiEndpointBox.Text = ai.Endpoint;
            AiModelBox.Text = ai.Model;
            AiKeyBox.Password = ai.ApiKey ?? "";
            AiFallbackCheck.IsChecked = ai.AllowWhenUnavailable;
            AiMaxRoundsBox.Text = Math.Clamp(ai.MaxRounds, 1, 10).ToString();
            AiSavedText.Text = "";
            AiTestText.Text = "";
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

    private void LoadNightFields()
    {
        var cfg = _service.Config;
        var night = cfg.NightLock ?? new NightLockConfig();
        NightLockCheck.IsChecked = night.Enabled;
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
        NightScopeSelected.IsChecked = !night.ScopeAll;
        NightScopePanel.Visibility = night.ScopeAll ? Visibility.Collapsed : Visibility.Visible;
        NightScopeEmpty.Visibility = _nightCategoryVms.Count == 0 && _nightRuleVms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NightScope_Changed(object sender, RoutedEventArgs e)
    {
        if (NightScopePanel is null || NightScopeSelected is null) return;
        NightScopePanel.Visibility = NightScopeSelected.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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
            _service.UpdateConfig(cfg =>
            {
                cfg.QuotaReminderPercent = percent;
                cfg.UnlockReminderSeconds = lead;
                cfg.ReminderSound = sound;
            });
            ShowReminderResult("已保存提醒设置", true);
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
            _service.UpdateConfig(cfg =>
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
            ShowNightResult("已选择只对部分软件/分类生效，请至少勾选一个分类或软件/网站；想全部生效请选择「全部已启用规则」。", false);
            return;
        }
        try
        {
            var normalizedStart = start.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            var normalizedEnd = end.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            var enabled = NightLockCheck.IsChecked == true;
            _service.UpdateConfig(cfg =>
            {
                cfg.NightLock ??= new NightLockConfig();
                cfg.NightLock.Enabled = enabled;
                cfg.NightLock.Start = normalizedStart;
                cfg.NightLock.End = normalizedEnd;
                cfg.NightLock.ScopeAll = scopeAll;
                cfg.NightLock.ScopeCategories = selectedCategories.ToList();
                cfg.NightLock.ScopeTargets = selectedTargets.ToList();
            });
            NightStartBox.Text = normalizedStart;
            NightEndBox.Text = normalizedEnd;
            var savedNight = _service.Config.NightLock ?? new NightLockConfig();
            LoadNightScopeOptions(_service.Config, savedNight);
            var scopeNote = scopeAll
                ? "全部已启用规则"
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
        ai = new AiJudgeConfig
        {
            Enabled = AiEnabledCheck.IsChecked == true,
            Endpoint = endpoint,
            Model = model,
            ApiKey = AiKeyBox.Password.Trim(),
            AllowWhenUnavailable = AiFallbackCheck.IsChecked == true,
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
            _service.UpdateConfig(cfg =>
            {
                cfg.Ai ??= new AiJudgeConfig();
                cfg.Ai.Enabled = ai.Enabled;
                cfg.Ai.Endpoint = ai.Endpoint;
                cfg.Ai.Model = ai.Model;
                cfg.Ai.ApiKey = ai.ApiKey;
                cfg.Ai.AllowWhenUnavailable = ai.AllowWhenUnavailable;
                cfg.Ai.MaxRounds = ai.MaxRounds;
            });
            ShowAiResult(ai.Enabled ? "已保存并开启 AI 审核" : "已保存（AI 审核关闭）", true);
            AiTestText.Text = "";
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
            _service.UpdateConfig(cfg =>
            {
                cfg.UnlockTicketsPerDay = tickets;
                cfg.UnlockWaitSeconds = wait;
                cfg.UnlockDurationMinutes = duration;
            });
            ShowSettingResult("已保存", true);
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
        NightHeroRules.Text = $"受影响的已启用规则：{affectedApps} 条应用 · {affectedSites} 条网站 · 范围：{scopeText}";
        var scopePhrase = night.ScopeAll ? "所有已启用的规则" : "范围内的已启用规则";
        if (!night.Enabled)
        {
            NightHeroBadge.Background = (Brush)FindResource("SurfaceAltBrush");
            NightHeroBadgeText.Foreground = (Brush)FindResource("MutedBrush");
            NightHeroBadgeText.Text = "NIGHT · 已关闭";
            NightHeroTitle.Text = "统一夜间禁用已关闭。";
            NightHeroSubtitle.Text = "开启后，已启用的应用和网站规则会在设定时段被拦截（范围可选全部，或只选部分软件/分类），不管当天额度是否用完。";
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
