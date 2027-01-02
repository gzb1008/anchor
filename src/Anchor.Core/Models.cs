namespace Anchor.Core;

/// <summary>A daily recurring clock window such as 22:00–08:00 (overnight windows are supported).</summary>
public sealed class TimeWindow
{
    public string Start { get; set; } = "22:00";
    public string End { get; set; } = "08:00";
}

public sealed class AppRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProcessName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>0 means no daily quota.</summary>
    public int DailyLimitMinutes { get; set; } = 60;
    public List<TimeWindow> BlockedWindows { get; set; } = new();
    /// <summary>Optional service group shared with other app/site rules (e.g. "bilibili" for app + website).</summary>
    public string ServiceGroup { get; set; } = "";
}

public sealed class SiteRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Domain { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>0 means no daily quota.</summary>
    public int DailyLimitMinutes { get; set; } = 30;
    public List<TimeWindow> BlockedWindows { get; set; } = new();
    /// <summary>Optional service group shared with other app/site rules (e.g. "bilibili" for app + website).</summary>
    public string ServiceGroup { get; set; } = "";
}

/// <summary>Optional AI gate for unlock requests. Disabled by default; when enabled, reasons are sent to the configured endpoint.</summary>
public sealed class AiJudgeConfig
{
    public const string DefaultEndpoint = "https://api.deepseek.com/chat/completions";
    public const string DefaultModel = "deepseek-chat";

    public bool Enabled { get; set; }
    /// <summary>Independent switch for weekly/monthly usage reviews. Sending data still requires a click in the app.</summary>
    public bool ReviewEnabled { get; set; }
    /// <summary>OpenAI-compatible chat completions endpoint (DeepSeek, Ollama, etc.).</summary>
    public string Endpoint { get; set; } = DefaultEndpoint;
    public string Model { get; set; } = DefaultModel;
    /// <summary>
    /// Optional bearer token. When empty, ANCHOR_AI_API_KEY is used instead. In memory this is
    /// plain text; AnchorStore encrypts it with the current-user Windows DPAPI before writing
    /// config.json. A value starting with "dpapi:v1:" is the stored ciphertext form.
    /// </summary>
    public string ApiKey { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 20;
    /// <summary>When the judge is unreachable or answers garbage: true = let the written reason through (still costs a ticket), false = keep blocking.</summary>
    public bool AllowWhenUnavailable { get; set; }
    /// <summary>Fixed smaller fallback offer when AI review is unavailable and fallback is enabled (1–30 minutes).</summary>
    public int FallbackUnlockMinutes { get; set; } = 10;
    /// <summary>Maximum number of user messages in one negotiation before only accepting the latest offer or giving up remains.</summary>
    public int MaxRounds { get; set; } = 5;
}

/// <summary>
/// A daily blocked window applied to enabled rules (on top of per-rule windows/quotas). By default every enabled
/// rule is covered; ScopeAll=false narrows it to the selected service ids and/or categories.
/// </summary>
public sealed class NightLockConfig
{
    public bool Enabled { get; set; } = true;
    public string Start { get; set; } = "00:00";
    public string End { get; set; } = "07:00";
    /// <summary>True (default) = all enabled rules. False = only ScopeTargets and ScopeCategories are covered.</summary>
    public bool ScopeAll { get; set; } = true;
    /// <summary>Service ids (app:xxx / site:domain / group:name) covered when ScopeAll=false.</summary>
    public List<string> ScopeTargets { get; set; } = new();
    /// <summary>Category names whose enabled rules are covered when ScopeAll=false.</summary>
    public List<string> ScopeCategories { get; set; } = new();
    /// <summary>
    /// True by default: inside the night window, the selected scope also covers classified or explicitly
    /// selected services that have no enabled rule (including disabled rules). With ScopeAll, only
    /// classified unruled services are added; unclassified apps are not swept in. Windows shell helpers,
    /// Anchor and browsers without an enabled app rule are exempt (sites are handled by the extension).
    /// </summary>
    public bool IncludeRuleless { get; set; } = true;
}

public sealed class AnchorConfig
{
    public int Version { get; set; } = 1;
    public List<AppRule> AppRules { get; set; } = new();
    public List<SiteRule> SiteRules { get; set; } = new();
    public int UnlockTicketsPerDay { get; set; } = 2;
    public int UnlockWaitSeconds { get; set; } = 60;
    public int UnlockDurationMinutes { get; set; } = 15;
    public bool AutoStart { get; set; }
    public int IdleThresholdSeconds { get; set; } = 60;
    /// <summary>Daily quota usage percentage at which a tray reminder is shown; 0 disables it.</summary>
    public int QuotaReminderPercent { get; set; } = 80;
    /// <summary>How many seconds before an unlock grant expires to show a tray reminder; 0 disables it.</summary>
    public int UnlockReminderSeconds { get; set; } = 60;
    /// <summary>Play a short system beep together with tray reminder balloons.</summary>
    public bool ReminderSound { get; set; }
    /// <summary>User-editable categories available on the daily usage list; empty/blank entries are ignored.</summary>
    public List<string> UsageCategories { get; set; } = new() { "学习", "工作", "娱乐", "社交", "游戏", "其他" };
    /// <summary>Service id (app:foo.exe / site:example.com / group:foo) → category name. Categories are optional.</summary>
    public Dictionary<string, string> ServiceCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Category name → shared daily total limit in minutes. The limit covers every app, site and service group assigned to that category; absent/0 = no limit.</summary>
    public Dictionary<string, int> CategoryLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public AiJudgeConfig Ai { get; set; } = new();
    public NightLockConfig NightLock { get; set; } = new();

    public static AnchorConfig CreateDefault()
    {
        // Presets start disabled: nothing is blocked until the owner opts in.
        return new AnchorConfig
        {
            AppRules = new List<AppRule>
            {
                PresetApp("steam.exe", "Steam", 60),
                PresetApp("wegame.exe", "WeGame", 60),
                PresetApp("leagueclientux.exe", "英雄联盟", 60),
                PresetApp("genshinimpact.exe", "原神", 60),
                PresetApp("starrail.exe", "崩坏：星穹铁道", 60),
                PresetApp("epicgameslauncher.exe", "Epic Games", 60),
            },
            SiteRules = new List<SiteRule>
            {
                PresetSite("douyin.com", "抖音", 30),
                PresetSite("bilibili.com", "哔哩哔哩", 30),
                PresetSite("youtube.com", "YouTube", 30),
                PresetSite("weibo.com", "微博", 30),
                PresetSite("xiaohongshu.com", "小红书", 30),
                PresetSite("zhihu.com", "知乎", 30),
            },
        };
    }

    private static AppRule PresetApp(string processName, string displayName, int limitMinutes) => new()
    {
        ProcessName = processName,
        DisplayName = displayName,
        Enabled = false,
        DailyLimitMinutes = limitMinutes,
    };

    private static SiteRule PresetSite(string domain, string displayName, int limitMinutes) => new()
    {
        Domain = domain,
        DisplayName = displayName,
        Enabled = false,
        DailyLimitMinutes = limitMinutes,
    };
}

public sealed class UnlockRecord
{
    public DateTime At { get; set; }
    public string Target { get; set; } = "";
    public string TargetName { get; set; } = "";
    public string Reason { get; set; } = "";
    public int DurationMinutes { get; set; }
    /// <summary>True when the AI judge returned a usable verdict for this unlock.</summary>
    public bool AiChecked { get; set; }
    public bool AiApproved { get; set; }
    public string AiComment { get; set; } = "";
    public string AiModel { get; set; } = "";
}

/// <summary>Everything tracked for one local calendar day. Files never leave the machine.</summary>
public sealed class DailyUsage
{
    public string Date { get; set; } = "";
    /// <summary>Lower-case process file name (steam.exe) → active seconds.</summary>
    public Dictionary<string, int> AppSeconds { get; set; } = new();
    /// <summary>Lower-case domain or rule domain → active seconds.</summary>
    public Dictionary<string, int> SiteSeconds { get; set; } = new();
    /// <summary>
    /// Website seconds attributed to the browser process that was foreground when the extension
    /// reported them. Key format: "chrome.exe|youtube.com". Used to subtract each browser's own
    /// website time from that browser's foreground row without shifting time across categories.
    /// Older files do not have this field and fall back to the aggregate allocation.
    /// </summary>
    public Dictionary<string, int> BrowserSiteSeconds { get; set; } = new();
    /// <summary>Target key (app:steam.exe / site:youtube.com) → moment the grant expires.</summary>
    public Dictionary<string, DateTime> UnlockGrants { get; set; } = new();
    public List<UnlockRecord> Unlocks { get; set; } = new();
    public int BlocksToday { get; set; }
    /// <summary>This day's file was entered by moving the clock backwards; grants may not be carried forward from it.</summary>
    public bool Backdated { get; set; }
    /// <summary>Absolute monotonic deadlines for the grants in this file, valid while the same boot period is detected.</summary>
    public Dictionary<string, long> UnlockGrantDeadlinesMono { get; set; } = new();
    /// <summary>System uptime when this snapshot was written; used to decide whether persisted monotonic deadlines are comparable.</summary>
    public long MonotonicUptimeAtWrite { get; set; }
}

public enum DecisionCode
{
    Allowed,
    LimitReached,
    /// <summary>A category's shared daily total limit is exhausted; every service assigned to it is blocked.</summary>
    CategoryLimitReached,
    ScheduleBlocked,
    NightBlocked,
}

public sealed class RuleDecision
{
    public bool Allowed { get; init; }
    public DecisionCode Code { get; init; }
    /// <summary>Stable key such as app:steam.exe or site:youtube.com.</summary>
    public string Target { get; init; } = "";
    public string RuleName { get; init; } = "";
    public string Message { get; init; } = "";
    public int UsedSeconds { get; init; }
    /// <summary>0 means unlimited.</summary>
    public int LimitSeconds { get; init; }
    /// <summary>-1 means unlimited.</summary>
    public int RemainingSeconds { get; init; } = -1;
    public bool ActiveUnlock { get; init; }
    public DateTime? UnlockUntil { get; init; }
}

/// <summary>One merged daily-usage row: an app, a site, or an explicit service group combining both.</summary>
public sealed class ServiceUsageInfo
{
    /// <summary>Stable key for categories: app:foo.exe / site:example.com / group:foo.</summary>
    public string ServiceId { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>"应用" / "网站" / "应用 + 网站".</summary>
    public string KindLabel { get; init; } = "";
    public string GroupKey { get; init; } = "";
    public bool HasAppRule { get; init; }
    public bool HasSiteRule { get; init; }
    public bool Enabled { get; init; }
    /// <summary>Total used seconds (app + site for a merged service group). Kept for rule limits and display.</summary>
    public int UsedSeconds { get; init; }
    /// <summary>Seconds observed as a foreground desktop process. This is the primary time ledger.</summary>
    public int AppUsedSeconds { get; init; }
    /// <summary>Website seconds reported by the browser extension (a subset of browser foreground time, not additive).</summary>
    public int SiteUsedSeconds { get; init; }
    /// <summary>Effective daily limit; 0 = unlimited / not configured.</summary>
    public int LimitMinutes { get; init; }
    public string Category { get; init; } = "";
}

/// <summary>Today's combined usage for one category plus that category's shared daily total limit (0 = no limit).</summary>
public sealed class CategoryUsageInfo
{
    public string Name { get; init; } = "";
    public int UsedSeconds { get; init; }
    public int LimitMinutes { get; init; }
}

public sealed class UnlockStartResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string Target { get; init; } = "";
    public DateTime EligibleAt { get; init; }
    public int WaitSeconds { get; init; }
    public int TicketsRemaining { get; init; }
    public bool AiEnabled { get; init; }
    /// <summary>Upper bound for one unlock, in minutes. AI may grant any whole number from 1 to this value.</summary>
    public int MaxGrantMinutes { get; init; }
    public int AiMaxRounds { get; init; }
    /// <summary>Existing negotiation state when the unlock page is reopened within the same attempt.</summary>
    public int Round { get; init; }
    public bool HasOffer { get; init; }
    public int OfferedMinutes { get; init; }
    public string AiComment { get; init; } = "";
    public bool AiChecked { get; init; }
}

public sealed class UnlockCompleteResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string ErrorCode { get; init; } = "";
    public string Target { get; init; } = "";
    public DateTime UnlockUntil { get; init; }
    public int DurationMinutes { get; init; }
    public int TicketsRemaining { get; init; }
    public UnlockRecord? Record { get; init; }
    /// <summary>True when the AI judge considered the request and refused it. No ticket is consumed in that case.</summary>
    public bool AiRejected { get; init; }
    public bool AiChecked { get; init; }
    public string AiComment { get; init; } = "";
}

/// <summary>One round of the optional AI negotiation. Receiving an offer does NOT consume a ticket until AcceptNegotiationOffer.</summary>
public sealed class NegotiationReply
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string ErrorCode { get; init; } = "";
    public string Target { get; init; } = "";
    public bool AiEnabled { get; init; }
    /// <summary>Number of completed user→AI exchanges in this negotiation (only valid AI replies count).</summary>
    public int Round { get; init; }
    public int MaxRounds { get; init; }
    public bool RoundLimitReached { get; init; }
    public bool HasOffer { get; init; }
    public int OfferedMinutes { get; init; }
    public string AiComment { get; init; } = "";
    /// <summary>False when the offer came from the explicit "allow when AI unavailable" fallback instead of an actual AI reply.</summary>
    public bool AiChecked { get; init; }
    public int TicketsRemaining { get; init; }
}
