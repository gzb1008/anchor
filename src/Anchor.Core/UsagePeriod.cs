namespace Anchor.Core;

/// <summary>Shared presentation rules for usage rows: which rows are shown and what to call them.</summary>
public static class UsageDisplay
{
    private static readonly IReadOnlySet<string> BrowserProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "msedge.exe", "chrome.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "chromium.exe",
        "360se.exe", "qqbrowser.exe", "sogouexplorer.exe", "2345explorer.exe", "arc.exe", "waterfox.exe",
        "librewolf.exe", "iexplore.exe", "zen.exe", "floorp.exe", "thorium.exe", "operagx.exe",
        "yandex.exe", "browser.exe", "centbrowser.exe", "mullvad.exe", "torbrowser.exe", "palemoon.exe",
        "seamonkey.exe", "duckduckgo.exe", "naverwhale.exe", "whale.exe", "maxthon.exe", "icecat.exe",
    };

    // Windows shell/system helper processes are noise in a "how did I spend my time" list.
    public static readonly IReadOnlySet<string> NoiseProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "searchhost.exe", "searchapp.exe", "shellexperiencehost.exe", "startmenuexperiencehost.exe",
        "textinputhost.exe", "lockapp.exe", "applicationframehost.exe", "shellhost.exe", "widgets.exe",
        "widgetservice.exe", "widgetshost.exe", "runtimebroker.exe", "sihost.exe", "taskhostw.exe",
        "dwm.exe", "ctfmon.exe",
    };

    public static bool IsNoiseApp(string serviceId)
        => serviceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase)
           && NoiseProcesses.Contains(serviceId[4..]);

    public static bool IsBrowserProcess(string serviceId)
        => serviceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase)
           && IsBrowserProcessName(serviceId[4..]);

    private static bool IsBrowserProcessName(string processName)
    {
        var p = RuleEvaluator.NormalizeProcessName(processName);
        if (BrowserProcesses.Contains(p)) return true;
        var stem = p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p;
        // Cover renamed/forked browser builds (e.g. "something-browser.exe", "msedge-beta.exe")
        // without matching unrelated apps that merely happen to be Chromium-based.
        return stem.EndsWith("browser", StringComparison.OrdinalIgnoreCase)
               || stem.StartsWith("msedge", StringComparison.OrdinalIgnoreCase)
               || stem.StartsWith("chrome", StringComparison.OrdinalIgnoreCase)
               || stem.StartsWith("chromium", StringComparison.OrdinalIgnoreCase)
               || stem.StartsWith("firefox", StringComparison.OrdinalIgnoreCase)
               || stem.StartsWith("zen-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for a row the dashboard/history should display: positive time and not an unruled shell helper.</summary>
    public static bool IsDisplayRow(ServiceUsageInfo row)
        => row.UsedSeconds > 0 && !IsNoiseApp(row.ServiceId);

    public static List<ServiceUsageInfo> VisibleRows(AnchorConfig config, DailyUsage usage)
        => RuleEvaluator.BuildServiceUsage(config, usage).Where(IsDisplayRow).ToList();

    public static string NameOf(ServiceUsageInfo row)
    {
        if (row.HasAppRule || row.HasSiteRule) return row.Name;
        if (row.ServiceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase)) return FriendlyName(row.ServiceId[4..]);
        if (row.ServiceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) return row.ServiceId[5..];
        return row.Name;
    }

    public static string FriendlyName(string processName)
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

    /// <summary>Rows that belong in a period report: everything shown plus enabled rules that had no usage yet.</summary>
    public static bool IsReportRow(ServiceUsageInfo row)
    {
        if (row.UsedSeconds > 0) return !IsNoiseApp(row.ServiceId) || row.HasAppRule || row.HasSiteRule;
        return row.Enabled && (row.HasAppRule || row.HasSiteRule);
    }
}

public sealed class PeriodDayInfo
{
    public DateTime Date { get; init; }
    /// <summary>True when a usage file (or today's live snapshot) existed for this date.</summary>
    public bool HasFile { get; init; }
    /// <summary>Foreground desktop process seconds. This is the primary total for the day.</summary>
    public int AppSeconds { get; init; }
    /// <summary>Browser-extension website seconds (a subset of browser foreground time; never added to AppSeconds).</summary>
    public int SiteSeconds { get; init; }
    /// <summary>Primary total = foreground desktop process time. SiteSeconds is reported separately.</summary>
    public int TotalSeconds { get; init; }
    public int Blocks { get; init; }
    public int Unlocks { get; init; }
}

public sealed class PeriodServiceTotal
{
    /// <summary>Service id: app:xxx / site:xxx / group:xxx.</summary>
    public string ServiceId { get; init; } = "";
    public string Name { get; init; } = "";
    public string KindLabel { get; init; } = "";
    public string Category { get; init; } = "";
    public string GroupKey { get; init; } = "";
    public bool HasRule { get; init; }
    public bool Enabled { get; init; }
    /// <summary>Total used seconds for rule limits/display (app + site for merged groups).</summary>
    public int UsedSeconds { get; init; }
    /// <summary>Foreground app portion (desktop process time).</summary>
    public int AppSeconds { get; init; }
    /// <summary>Website portion reported by the browser extension (not additive to AppSeconds overall).</summary>
    public int SiteSeconds { get; init; }
    public int DaysUsed { get; init; }
    /// <summary>Effective daily limit, 0 = unlimited / not configured.</summary>
    public int LimitMinutes { get; init; }
    /// <summary>Days on which an enabled finite limit was used up (used seconds reached the limit).</summary>
    public int LimitHitDays { get; init; }
    /// <summary>"app_limit" / "site_limit" when a single enabled, ungrouped rule can be adjusted safely; otherwise null.</summary>
    public string? AdjustableKind { get; init; }
    public bool Adjustable => AdjustableKind is not null;
}

public sealed class PeriodCategoryTotal
{
    public string Name { get; init; } = "";
    public int UsedSeconds { get; init; }
    public int LimitMinutes { get; init; }
    public int LimitHitDays { get; init; }
    public bool Listed { get; init; }
    /// <summary>"category_limit" when the category is in the configured category list and can receive a limit.</summary>
    public string? AdjustableKind { get; init; }
    public bool Adjustable => AdjustableKind is not null;
}

public sealed class PeriodUnlockRecord
{
    public DateTime At { get; init; }
    public string Target { get; init; } = "";
    public string TargetName { get; init; } = "";
    public int DurationMinutes { get; init; }
    public string Reason { get; init; } = "";
    public bool AiChecked { get; init; }
    public bool AiApproved { get; init; }
    public string AiComment { get; init; } = "";
    public string AiModel { get; init; } = "";
    public string TargetKind { get; init; } = "";
}

/// <summary>Read-only aggregate of a whole natural week or calendar month, including gaps in the records.</summary>
public sealed class UsagePeriodReport
{
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public int DayCount { get; init; }
    public bool Partial { get; init; }
    public List<PeriodDayInfo> Days { get; init; } = new();
    public List<DateTime> MissingDates { get; init; } = new();
    public int RecordedDays { get; init; }
    public int ActiveDays { get; init; }
    public int AppSeconds { get; init; }
    public int SiteSeconds { get; init; }
    public int TotalSeconds { get; init; }
    public int BlocksTotal { get; init; }
    public int UnlockCount { get; init; }
    public List<PeriodServiceTotal> Services { get; init; } = new();
    public List<PeriodCategoryTotal> Categories { get; init; } = new();
    public List<PeriodUnlockRecord> Unlocks { get; init; } = new();
    /// <summary>Daily average over days that actually have a usage file, not missing days.</summary>
    public int DailyAverageSeconds => RecordedDays <= 0 ? 0 : TotalSeconds / RecordedDays;
    /// <summary>Calendar-day average including days without a usage file (kept separately for transparency).</summary>
    public int CalendarAverageSeconds => DayCount <= 0 ? 0 : TotalSeconds / DayCount;
}

public static class UsagePeriodBuilder
{
    /// <summary>Monday-based start of the natural week containing <paramref name="date"/>.</summary>
    public static DateTime WeekStart(DateTime date)
    {
        var day = date.Date;
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    public static (DateTime Start, DateTime End) WeekRange(DateTime date)
    {
        var start = WeekStart(date);
        return (start, start.AddDays(6));
    }

    /// <summary>The last complete Monday–Sunday week before <paramref name="today"/>.</summary>
    public static (DateTime Start, DateTime End) LastCompletedWeek(DateTime today)
    {
        var start = WeekStart(today).AddDays(-7);
        return (start, start.AddDays(6));
    }

    /// <summary>First day of the month and its effective end: the last day, capped at today for the current month.</summary>
    public static (DateTime Start, DateTime End) MonthRange(DateTime month, DateTime today)
    {
        var first = new DateTime(month.Year, month.Month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        return (first, last < today.Date ? last : today.Date);
    }

    public static bool IsPartialMonth(DateTime month, DateTime today)
    {
        var first = new DateTime(month.Year, month.Month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        return first <= today.Date && today.Date < last;
    }

    /// <summary>
    /// The comparison period immediately before [start, end]. Weeks compare with the previous 7 days; a full month
    /// compares with the previous full month, and a month-to-date compares with the same day span last month.
    /// </summary>
    public static (DateTime Start, DateTime End) PreviousRange(string kind, DateTime start, DateTime end)
    {
        if (string.Equals(kind, "week", StringComparison.OrdinalIgnoreCase))
            return (start.AddDays(-7), start.AddDays(-1));
        var previousFirst = start.AddMonths(-1);
        var previousLast = new DateTime(previousFirst.Year, previousFirst.Month,
            DateTime.DaysInMonth(previousFirst.Year, previousFirst.Month));
        var monthEnd = new DateTime(start.Year, start.Month, DateTime.DaysInMonth(start.Year, start.Month));
        if (end.Date < monthEnd)
        {
            var day = Math.Min(end.Day, previousLast.Day);
            previousLast = new DateTime(previousFirst.Year, previousFirst.Month, day);
        }
        return (previousFirst, previousLast);
    }

    public static string RangeLabel(DateTime start, DateTime end)
        => $"{start:yyyy-MM-dd} 至 {end:yyyy-MM-dd}";

    public static string MonthLabel(DateTime month) => $"{month:yyyy年M月}";

    public static UsagePeriodReport Build(AnchorConfig config, DateTime start, DateTime end,
        IReadOnlyDictionary<DateTime, DailyUsage?> byDate, bool partial = false)
    {
        start = start.Date;
        end = end.Date;
        if (end < start) throw new ArgumentException("Period end must not be before its start.");
        var days = new List<PeriodDayInfo>();
        var missing = new List<DateTime>();
        var services = new Dictionary<string, ServiceAcc>(StringComparer.OrdinalIgnoreCase);
        var categories = new Dictionary<string, CategoryAcc>(StringComparer.OrdinalIgnoreCase);
        var unlocks = new List<PeriodUnlockRecord>();
        var appSeconds = 0;
        var siteSeconds = 0;
        var blocksTotal = 0;
        var unlockedTotal = 0;

        for (var date = start; date <= end; date = date.AddDays(1))
        {
            byDate.TryGetValue(date, out var usage);
            if (usage is null)
            {
                missing.Add(date);
                days.Add(new PeriodDayInfo { Date = date, HasFile = false });
                continue;
            }

            var rows = RuleEvaluator.BuildServiceUsage(config, usage);
            var displayRows = rows.Where(UsageDisplay.IsDisplayRow).ToList();
            // One physical foreground minute is counted once. Website seconds are a browser-internal
            // breakdown of that foreground time and are shown separately, never added to the total.
            var dayApp = displayRows.Sum(r => r.AppUsedSeconds);
            var daySite = displayRows.Sum(r => r.SiteUsedSeconds);
            var dayTotal = dayApp;
            appSeconds += dayApp;
            siteSeconds += daySite;
            blocksTotal += usage.BlocksToday;
            unlockedTotal += usage.Unlocks.Count;
            days.Add(new PeriodDayInfo
            {
                Date = date, HasFile = true, AppSeconds = dayApp, SiteSeconds = daySite, TotalSeconds = dayTotal,
                Blocks = usage.BlocksToday, Unlocks = usage.Unlocks.Count,
            });

            foreach (var row in rows.Where(UsageDisplay.IsReportRow))
            {
                if (!services.TryGetValue(row.ServiceId, out var acc))
                {
                    acc = new ServiceAcc
                    {
                        ServiceId = row.ServiceId, Name = UsageDisplay.NameOf(row), KindLabel = row.KindLabel,
                        Category = CanonicalCategory(config, string.IsNullOrWhiteSpace(row.Category) ? "未分类" : row.Category),
                        GroupKey = row.GroupKey, HasRule = row.HasAppRule || row.HasSiteRule, Enabled = row.Enabled,
                        LimitMinutes = row.LimitMinutes,
                    };
                    services[row.ServiceId] = acc;
                }
                else
                {
                    // A service's name/category can change while a rule is disabled; current settings win.
                    if (row.HasAppRule || row.HasSiteRule) acc.Name = UsageDisplay.NameOf(row);
                    acc.Enabled |= row.Enabled;
                    if (row.Enabled && row.LimitMinutes > 0)
                        acc.LimitMinutes = acc.LimitMinutes > 0 ? Math.Min(acc.LimitMinutes, row.LimitMinutes) : row.LimitMinutes;
                    acc.HasRule |= row.HasAppRule || row.HasSiteRule;
                    acc.GroupKey = acc.GroupKey.Length > 0 ? acc.GroupKey : row.GroupKey;
                }
                acc.UsedSeconds += row.UsedSeconds;
                acc.AppSeconds += row.AppUsedSeconds;
                acc.SiteSeconds += row.SiteUsedSeconds;
                if (row.UsedSeconds > 0) acc.DaysUsed++;
                if (row.Enabled && row.LimitMinutes > 0 && row.UsedSeconds >= row.LimitMinutes * 60) acc.LimitHitDays++;
            }

            foreach (var cat in RuleEvaluator.BuildCategoryUsage(config, usage))
            {
                var name = CanonicalCategory(config, string.IsNullOrWhiteSpace(cat.Name) ? "未分类" : cat.Name);
                if (!categories.TryGetValue(name, out var acc))
                    acc = categories[name] = new CategoryAcc { Name = name };
                acc.UsedSeconds += cat.UsedSeconds;
                if (name != "未分类" && cat.LimitMinutes > 0 && cat.UsedSeconds >= cat.LimitMinutes * 60) acc.LimitHitDays++;
            }

            foreach (var record in usage.Unlocks)
            {
                unlocks.Add(new PeriodUnlockRecord
                {
                    At = record.At, Target = record.Target, TargetName = record.TargetName,
                    DurationMinutes = record.DurationMinutes, Reason = record.Reason ?? "",
                    AiChecked = record.AiChecked, AiApproved = record.AiApproved,
                    AiComment = record.AiComment ?? "", AiModel = record.AiModel ?? "",
                    TargetKind = TargetKindOf(record.Target),
                });
            }
        }

        // Every configured category is present, even with no usage, because the AI may suggest a limit for it.
        foreach (var category in (config.UsageCategories ?? new List<string>())
                     .Select(c => (c ?? "").Trim())
                     .Where(c => c.Length > 0)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!categories.ContainsKey(category)) categories[category] = new CategoryAcc { Name = category };
        }
        foreach (var category in (config.CategoryLimits ?? new Dictionary<string, int>()).Keys)
        {
            var name = (category ?? "").Trim();
            if (name.Length > 0 && name != "未分类" && !categories.ContainsKey(name))
                categories[name] = new CategoryAcc { Name = name };
        }

        var categoryTotals = categories.Values
            .Select(c =>
            {
                var listed = (config.UsageCategories ?? new List<string>())
                    .Any(x => string.Equals((x ?? "").Trim(), c.Name, StringComparison.OrdinalIgnoreCase));
                return new PeriodCategoryTotal
                {
                    Name = c.Name, UsedSeconds = c.UsedSeconds,
                    LimitMinutes = RuleEvaluator.GetCategoryLimitMinutes(config, c.Name),
                    LimitHitDays = c.LimitHitDays, Listed = listed,
                    AdjustableKind = listed && c.Name != "未分类" ? "category_limit" : null,
                };
            })
            .OrderByDescending(c => c.UsedSeconds)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var serviceTotals = services.Values
            .Select(s =>
            {
                var adjustable = AdjustableKindForService(config, s);
                var currentLimit = adjustable is null ? s.LimitMinutes : CurrentRuleLimit(config, s.ServiceId);
                return new PeriodServiceTotal
                {
                    ServiceId = s.ServiceId, Name = s.Name, KindLabel = s.KindLabel, Category = s.Category,
                    GroupKey = s.GroupKey, HasRule = s.HasRule, Enabled = s.Enabled, UsedSeconds = s.UsedSeconds,
                    AppSeconds = s.AppSeconds, SiteSeconds = s.SiteSeconds,
                    DaysUsed = s.DaysUsed, LimitMinutes = currentLimit, LimitHitDays = s.LimitHitDays,
                    AdjustableKind = adjustable,
                };
            })
            .OrderByDescending(s => s.UsedSeconds)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        unlocks.Sort((a, b) => a.At.CompareTo(b.At));
        var recorded = days.Count(d => d.HasFile);
        var active = days.Count(d => d.TotalSeconds > 0);
        return new UsagePeriodReport
        {
            Start = start, End = end, DayCount = (end - start).Days + 1, Partial = partial,
            Days = days, MissingDates = missing, RecordedDays = recorded, ActiveDays = active,
            AppSeconds = appSeconds, SiteSeconds = siteSeconds, TotalSeconds = appSeconds,
            BlocksTotal = blocksTotal, UnlockCount = unlockedTotal, Services = serviceTotals,
            Categories = categoryTotals, Unlocks = unlocks,
        };
    }

    /// <summary>Current daily limit for a single enabled, ungrouped rule; 0 when it is unlimited.</summary>
    public static int CurrentRuleLimit(AnchorConfig config, string serviceId)
    {
        var id = (serviceId ?? "").Trim();
        if (id.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var p = RuleEvaluator.NormalizeProcessName(id[4..]);
            var matches = config.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == p).ToList();
            return matches.Count == 1 ? Math.Clamp(matches[0].DailyLimitMinutes, 0, 1440) : 0;
        }
        if (id.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var d = RuleEvaluator.NormalizeDomain(id[5..]);
            var matches = config.SiteRules.Where(r => RuleEvaluator.NormalizeDomain(r.Domain) == d).ToList();
            return matches.Count == 1 ? Math.Clamp(matches[0].DailyLimitMinutes, 0, 1440) : 0;
        }
        return 0;
    }

    private static string? AdjustableKindForService(AnchorConfig config, ServiceAcc s)
    {
        if (!s.HasRule || !s.Enabled || s.GroupKey.Length > 0) return null;
        if (s.ServiceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var p = RuleEvaluator.NormalizeProcessName(s.ServiceId[4..]);
            var matches = config.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == p).ToList();
            if (matches.Count == 1 && matches[0].Enabled && RuleEvaluator.NormalizeServiceGroup(matches[0].ServiceGroup).Length == 0)
                return "app_limit";
        }
        else if (s.ServiceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var d = RuleEvaluator.NormalizeDomain(s.ServiceId[5..]);
            var matches = config.SiteRules.Where(r => RuleEvaluator.NormalizeDomain(r.Domain) == d).ToList();
            if (matches.Count == 1 && matches[0].Enabled && RuleEvaluator.NormalizeServiceGroup(matches[0].ServiceGroup).Length == 0)
                return "site_limit";
        }
        return null;
    }

    private static string CanonicalCategory(AnchorConfig config, string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0 || trimmed == "未分类") return "未分类";
        var listed = (config.UsageCategories ?? new List<string>())
            .Select(c => (c ?? "").Trim())
            .FirstOrDefault(c => string.Equals(c, trimmed, StringComparison.OrdinalIgnoreCase));
        return listed ?? trimmed;
    }

    private static string TargetKindOf(string? target)
    {
        var key = (target ?? "").Trim();
        if (key.StartsWith("app:", StringComparison.OrdinalIgnoreCase)) return "应用";
        if (key.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) return "网站";
        if (key.StartsWith("group:", StringComparison.OrdinalIgnoreCase)) return "服务组";
        return "其他";
    }

    private sealed class ServiceAcc
    {
        public string ServiceId { get; init; } = "";
        public string Name { get; set; } = "";
        public string KindLabel { get; init; } = "";
        public string Category { get; set; } = "未分类";
        public string GroupKey { get; set; } = "";
        public bool HasRule { get; set; }
        public bool Enabled { get; set; }
        public int LimitMinutes { get; set; }
        public int UsedSeconds { get; set; }
        public int AppSeconds { get; set; }
        public int SiteSeconds { get; set; }
        public int DaysUsed { get; set; }
        public int LimitHitDays { get; set; }
    }

    private sealed class CategoryAcc
    {
        public string Name { get; init; } = "";
        public int UsedSeconds { get; set; }
        public int LimitHitDays { get; set; }
    }
}
