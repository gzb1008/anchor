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
}

/// <summary>Everything tracked for one local calendar day. Files never leave the machine.</summary>
public sealed class DailyUsage
{
    public string Date { get; set; } = "";
    /// <summary>Lower-case process file name (steam.exe) → active seconds.</summary>
    public Dictionary<string, int> AppSeconds { get; set; } = new();
    /// <summary>Lower-case domain or rule domain → active seconds.</summary>
    public Dictionary<string, int> SiteSeconds { get; set; } = new();
    /// <summary>Target key (app:steam.exe / site:youtube.com) → moment the grant expires.</summary>
    public Dictionary<string, DateTime> UnlockGrants { get; set; } = new();
    public List<UnlockRecord> Unlocks { get; set; } = new();
    public int BlocksToday { get; set; }
}

public enum DecisionCode
{
    Allowed,
    LimitReached,
    ScheduleBlocked,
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

public sealed class UnlockStartResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string Target { get; init; } = "";
    public DateTime EligibleAt { get; init; }
    public int WaitSeconds { get; init; }
    public int TicketsRemaining { get; init; }
}

public sealed class UnlockCompleteResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string Target { get; init; } = "";
    public DateTime UnlockUntil { get; init; }
    public int DurationMinutes { get; init; }
    public int TicketsRemaining { get; init; }
    public UnlockRecord? Record { get; init; }
}
