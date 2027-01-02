using Anchor.Core;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var tests = new List<(string Name, Action Run)>();
var passed = 0;
var failed = 0;
var baseDir = Path.Combine(AppContext.BaseDirectory, "testdata");
if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
Directory.CreateDirectory(baseDir);

void Test(string name, Action run) => tests.Add((name, run));

// ---------- helpers ----------
string NewRoot(string name)
{
    var dir = Path.Combine(baseDir, name + "-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    return dir;
}

AnchorService NewService(Clock clock, string? name = null, IAiJudge? aiJudge = null)
{
    var root = NewRoot(name ?? "svc");
    return new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now, aiJudge);
}

void EnableAi(AnchorService svc, bool allowWhenUnavailable = false)
{
    svc.UpdateConfig(c =>
    {
        c.Ai.Enabled = true;
        c.Ai.Endpoint = "https://ai.example.test/v1/chat/completions";
        c.Ai.Model = "test-model";
        c.Ai.ApiKey = "sk-test-key";
        c.Ai.TimeoutSeconds = 5;
        c.Ai.AllowWhenUnavailable = allowWhenUnavailable;
    });
}

AiVerdict ApprovedVerdict(string comment = "理由具体，可以解锁。", int minutes = 5, string model = "test-model")
    => new() { Available = true, Approved = true, Minutes = minutes, Comment = comment, Model = model };

AiVerdict RefusedVerdict(string comment = "理由太笼统。") => new() { Available = true, Approved = false, Comment = comment };

string ChatCompletionResponse(string content)
    => JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content } } } });

void EnableApp(AnchorService svc, string exe, int limitMinutes, params TimeWindow[] windows)
{
    var p = RuleEvaluator.NormalizeProcessName(exe);
    svc.UpdateConfig(c =>
    {
        c.AppRules.RemoveAll(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == p);
        c.AppRules.Add(new AppRule
        {
            ProcessName = p, DisplayName = p, Enabled = true, DailyLimitMinutes = limitMinutes,
            BlockedWindows = windows.ToList(),
        });
    });
}

void EnableSite(AnchorService svc, string domain, string name, int limitMinutes, params TimeWindow[] windows)
{
    var d = RuleEvaluator.NormalizeDomain(domain);
    svc.UpdateConfig(c =>
    {
        c.SiteRules.RemoveAll(r => RuleEvaluator.NormalizeDomain(r.Domain) == d);
        c.SiteRules.Add(new SiteRule
        {
            Domain = d, DisplayName = name, Enabled = true, DailyLimitMinutes = limitMinutes,
            BlockedWindows = windows.ToList(),
        });
    });
}

// ---------- normalization & time windows ----------
Test("normalize process names and domains", () =>
{
    Eq("steam.exe", RuleEvaluator.NormalizeProcessName(@"C:\Program Files\Steam\Steam.EXE"));
    Eq("steam.exe", RuleEvaluator.NormalizeProcessName("steam"));
    Eq("", RuleEvaluator.NormalizeProcessName("  "));
    Eq("youtube.com", RuleEvaluator.NormalizeDomain("https://www.YouTube.com/watch?v=1"));
    Eq("bilibili.com", RuleEvaluator.NormalizeDomain("www.bilibili.com"));
    Eq("music.youtube.com", RuleEvaluator.NormalizeDomain("music.youtube.com/path"));
    Eq("site:youtube.com", RuleEvaluator.SiteKey("https://www.youtube.com/"));
});

Test("launcher children inherit the nearest enabled ancestor rule while direct rules win", () =>
{
    var config = AnchorConfig.CreateDefault();
    config.AppRules.Clear();
    config.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true, DailyLimitMinutes = 60, ServiceGroup = "steam" });
    config.AppRules.Add(new AppRule { ProcessName = "game.exe", DisplayName = "Game", Enabled = true, DailyLimitMinutes = 10 });
    config.AppRules.Add(new AppRule { ProcessName = "disabled.exe", Enabled = false, DailyLimitMinutes = 5 });
    config.AppRules.Add(new AppRule { ProcessName = "epicgameslauncher.exe", Enabled = true, DailyLimitMinutes = 20 });
    config.AppRules.Add(new AppRule { ProcessName = "wegame.exe", Enabled = true, DailyLimitMinutes = 15 });
    config.AppRules.Add(new AppRule { ProcessName = "origin.exe", Enabled = false, DailyLimitMinutes = 15 });
    config.AppRules.Add(new AppRule { ProcessName = "code.exe", Enabled = true, DailyLimitMinutes = 30 });
    config.AppRules.Add(new AppRule { ProcessName = "explorer.exe", Enabled = true, DailyLimitMinutes = 5 });
    config.ServiceCategories["group:steam"] = "游戏";

    // A game launched by Steam inherits Steam when it has no enabled rule of its own.
    Eq("steam.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "game-child.exe",
        () => new[] { "steam.exe", "explorer.exe" }));
    // A direct enabled rule is more specific and always wins over any ancestor.
    Eq("game.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "game.exe",
        () => new[] { "steam.exe" }));
    // A direct disabled rule explicitly opts out of launcher inheritance.
    Eq("disabled.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "disabled.exe",
        () => new[] { "steam.exe" }));
    // Verify the effective launcher keeps its group and category mapping.
    Eq("group:steam", RuleEvaluator.ServiceId(config, "app:steam.exe"));
    Eq("游戏", RuleEvaluator.GetCategoryForService(config, "app:steam.exe"));
    // Only known game launchers can pass a rule down; an enabled rule on an editor or terminal
    // must not cover every GUI/debug target it starts.
    Eq("child.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "child.exe",
        () => new[] { "code.exe" }));
    Eq("child.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "child.exe",
        () => new[] { "some-old-launcher.exe" }));
    // Disabled launcher ancestors are skipped; the nearest enabled whitelisted launcher wins.
    Eq("wegame.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "child.exe",
        () => new[] { "wegame.exe", "epicgameslauncher.exe" }));
    Eq("epicgameslauncher.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "child.exe",
        () => new[] { "origin.exe", "epicgameslauncher.exe" }));
    // Explorer/system hosts are not inheritance sources, but a direct rule on Explorer still applies.
    Eq("child.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "child.exe",
        () => new[] { "explorer.exe", "svchost.exe" }));
    Eq("explorer.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "explorer.exe"));
    Eq("child.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "child.exe",
        () => Array.Empty<string>()));
    // Browsers never inherit app rules; sites are handled by the extension.
    Eq("msedge.exe", AppProcessInheritance.ResolveEffectiveProcess(config, "msedge.exe",
        () => new[] { "steam.exe" }));
    // With no enabled app rules at all, do not even ask for the process tree.
    var noEnabled = AnchorConfig.CreateDefault(); // presets are disabled
    var ancestorCalls = 0;
    Eq("child.exe", AppProcessInheritance.ResolveEffectiveProcess(noEnabled, "child.exe",
        () => { ancestorCalls++; return new[] { "steam.exe" }; }));
    Eq(0, ancestorCalls);
});

Test("process tree inspector finds a live child's parent chain", () =>
{
    if (!OperatingSystem.IsWindows()) return;
    using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 15 127.0.0.1 >nul")
    {
        CreateNoWindow = true,
        UseShellExecute = false,
    });
    True(child is not null);
    try
    {
        IReadOnlyList<string> ancestors = Array.Empty<string>();
        for (var i = 0; i < 20 && ancestors.Count == 0; i++)
        {
            Thread.Sleep(100);
            ancestors = ProcessTreeInspector.GetAncestorProcessNames(child!.Id);
        }
        True(ancestors.Count > 0);
        var self = Path.GetFileName(Environment.ProcessPath ?? "");
        if (!ancestors.Any(a => string.Equals(a, self, StringComparison.OrdinalIgnoreCase)))
            throw new Exception($"expected {self} in [{string.Join(", ", ancestors)}]");
    }
    finally
    {
        try { if (!child!.HasExited) child.Kill(entireProcessTree: true); } catch { /* best effort */ }
        try { child!.Dispose(); } catch { /* best effort */ }
    }
    Eq(0, ProcessTreeInspector.GetAncestorProcessNames(0).Count);
    Eq(0, ProcessTreeInspector.GetAncestorProcessNames(int.MaxValue).Count);
});

Test("time windows including midnight boundaries", () =>
{
    var overnight = new TimeWindow { Start = "22:00", End = "08:00" };
    True(RuleEvaluator.IsInWindow(new TimeSpan(23, 0, 0), overnight));
    True(RuleEvaluator.IsInWindow(new TimeSpan(0, 0, 0), overnight));
    True(RuleEvaluator.IsInWindow(new TimeSpan(7, 59, 59), overnight));
    False(RuleEvaluator.IsInWindow(new TimeSpan(8, 0, 0), overnight));
    False(RuleEvaluator.IsInWindow(new TimeSpan(21, 59, 59), overnight));
    False(RuleEvaluator.IsInWindow(new TimeSpan(12, 0, 0), overnight));

    var midday = new TimeWindow { Start = "12:00", End = "13:00" };
    True(RuleEvaluator.IsInWindow(new TimeSpan(12, 0, 0), midday));
    False(RuleEvaluator.IsInWindow(new TimeSpan(13, 0, 0), midday));
    False(RuleEvaluator.IsInWindow(new TimeSpan(11, 59, 59), midday));

    var alwaysInvalid = new TimeWindow { Start = "09:00", End = "09:00" };
    False(RuleEvaluator.IsInWindow(new TimeSpan(9, 30, 0), alwaysInvalid));
    False(RuleEvaluator.TryParseClock("25:00", out _));
    False(RuleEvaluator.TryParseClock("abc", out _));
    True(RuleEvaluator.TryParseClock(" 7:05 ", out var parsed) && parsed == new TimeSpan(7, 5, 0));
});

// ---------- defaults & rule evaluation ----------
Test("defaults block nothing until opted in", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "defaults");
    True(svc.Config.AppRules.Count > 0 && svc.Config.SiteRules.Count > 0);
    True(svc.Config.AppRules.All(r => !r.Enabled));
    True(svc.Config.SiteRules.All(r => !r.Enabled));
    True(svc.GetAppDecision("steam.exe").Allowed);
    True(svc.GetSiteDecision("douyin.com").Allowed);
    Eq(2, svc.TicketsRemaining);
    Eq("steam.exe", RuleEvaluator.NormalizeProcessName(svc.Config.AppRules.First(r => r.DisplayName == "Steam").ProcessName));
});

Test("app daily limit blocks exactly at the boundary", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "applimit");
    EnableApp(svc, "steam.exe", 1);

    RuleDecision d = svc.GetAppDecision("steam.exe");
    True(d.Allowed);
    Eq(60, d.RemainingSeconds);

    for (var i = 0; i < 11; i++) d = svc.RecordAppTick("steam.exe", 5);
    True(d.Allowed);
    Eq(55, d.UsedSeconds);
    Eq(5, d.RemainingSeconds);

    d = svc.RecordAppTick("steam.exe", 5);
    False(d.Allowed);
    Eq(DecisionCode.LimitReached, d.Code);
    Eq(60, d.UsedSeconds);
    Eq(0, d.RemainingSeconds);
    Eq("app:steam.exe", d.Target);
    True(d.Message.Contains("额度"));

    d = svc.RecordAppTick("notepad.exe", 5);
    True(d.Allowed);
    d = svc.RecordAppTick("steam.exe", 5);
    False(d.Allowed);
    Eq(65, d.UsedSeconds);
});

Test("zero daily limit means unlimited and disabled rule does not block", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "unlimited");
    EnableApp(svc, "study.exe", 0);
    RuleDecision d = svc.GetAppDecision("study.exe");
    True(d.Allowed);
    Eq(-1, d.RemainingSeconds);
    for (var i = 0; i < 30; i++) d = svc.RecordAppTick("study.exe", 5);
    True(d.Allowed);
    Eq(150, d.UsedSeconds);

    EnableApp(svc, "blocked.exe", 1);
    for (var i = 0; i < 12; i++) svc.RecordAppTick("blocked.exe", 5);
    False(svc.GetAppDecision("blocked.exe").Allowed);
    svc.UpdateConfig(c => c.AppRules.First(r => r.ProcessName == "blocked.exe").Enabled = false);
    True(svc.GetAppDecision("blocked.exe").Allowed);
});

Test("per-process tick seconds are clamped", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "clamp");
    EnableApp(svc, "game.exe", 0);
    svc.RecordAppTick("game.exe", 9999);
    Eq(5, svc.Usage.AppSeconds["game.exe"]);
    svc.RecordAppTick("game.exe", -50);
    Eq(5, svc.Usage.AppSeconds["game.exe"]);
});

Test("app schedule blocks overnight and releases on time", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 21, 59, 0));
    var svc = NewService(clock, "schedule");
    EnableApp(svc, "late.exe", 0, new TimeWindow { Start = "22:00", End = "08:00" });

    True(svc.GetAppDecision("late.exe").Allowed);
    clock.Now = new DateTime(2026, 12, 26, 22, 0, 0);
    var d = svc.GetAppDecision("late.exe");
    False(d.Allowed);
    Eq(DecisionCode.ScheduleBlocked, d.Code);
    True(d.Message.Contains("22:00"));

    clock.Now = new DateTime(2026, 12, 27, 7, 59, 59);
    False(svc.GetAppDecision("late.exe").Allowed);
    clock.Now = new DateTime(2026, 12, 27, 8, 0, 0);
    True(svc.GetAppDecision("late.exe").Allowed);
});

Test("schedule wins before the daily limit is reached", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 22, 30, 0));
    var svc = NewService(clock, "schedule-first");
    EnableApp(svc, "both.exe", 120, new TimeWindow { Start = "22:00", End = "08:00" });
    Eq(DecisionCode.ScheduleBlocked, svc.GetAppDecision("both.exe").Code);
});

// ---------- websites & heartbeat ----------
Test("site subdomains share their rule quota and heartbeat clamps seconds", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "site");
    EnableSite(svc, "www.douyin.com", "抖音", 1);
    Eq("douyin.com", RuleEvaluator.NormalizeDomain(svc.Config.SiteRules.Last().Domain));

    RuleDecision d = svc.HeartbeatSite("www.douyin.com", 5);
    True(d.Allowed);
    Eq("site:douyin.com", d.Target);
    Eq(5, d.UsedSeconds);
    for (var i = 0; i < 10; i++) d = svc.HeartbeatSite("live.douyin.com", 5);
    True(d.Allowed);
    Eq(55, d.UsedSeconds);
    d = svc.HeartbeatSite("douyin.com", 5);
    False(d.Allowed);
    Eq(DecisionCode.LimitReached, d.Code);
    Eq(60, d.UsedSeconds);
    Eq("抖音", d.RuleName);
    Eq(60, svc.Usage.SiteSeconds["douyin.com"]);

    d = svc.HeartbeatSite("example.org", 500);
    True(d.Allowed);
    Eq(120, svc.Usage.SiteSeconds["example.org"]);
    d = svc.HeartbeatSite("   ", 5);
    True(d.Allowed);
});

Test("audible browser heartbeats keep the desktop media clock active until playback stops", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "media-active");
    EnableSite(svc, "youtube.com", "YouTube", 1);
    svc.NoteForegroundProcess("msedge.exe");
    svc.HeartbeatSite("youtube.com", 5, audible: true);
    True(svc.IsMediaActiveForProcess("msedge.exe"));
    False(svc.IsMediaActiveForProcess("chrome.exe"));
    svc.HeartbeatSite("youtube.com", 0, audible: false);
    False(svc.IsMediaActiveForProcess("msedge.exe"));
    svc.HeartbeatSite("youtube.com", 5, audible: true);
    clock.Now = clock.Now.AddSeconds(136);
    False(svc.IsMediaActiveForProcess("msedge.exe"));
});

Test("website heartbeat is attributed only to matched rules", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "site-matched");
    EnableSite(svc, "youtube.com", "YouTube", 1);
    svc.HeartbeatSite("notyoutube.com", 5);
    True(svc.GetSiteDecision("notyoutube.com").Allowed);
    False(svc.GetSiteDecision("youtube.com").Allowed == false); // still untouched
    svc.HeartbeatSite("www.youtube.com", 5);
    Eq(5, svc.Usage.SiteSeconds["youtube.com"]);
    True(!svc.Usage.SiteSeconds.ContainsKey("notyoutube.com") || svc.Usage.SiteSeconds["notyoutube.com"] == 5);
});

// ---------- unlock tickets ----------
Test("unlock ticket: wait, reason, grant, expiry and persistence", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var root = NewRoot("tickets");
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    Eq(1, svc.Usage.BlocksToday);
    svc.HeartbeatSite("youtube.com", 5); // still blocked: no double count
    Eq(1, svc.Usage.BlocksToday);
    Eq(2, svc.TicketsRemaining);

    var start = svc.StartUnlock("site:www.youtube.com");
    True(start.Success);
    Eq("site:youtube.com", start.Target);
    Eq(new DateTime(2026, 12, 26, 10, 1, 0), start.EligibleAt);
    Eq(2, start.TicketsRemaining);

    // Asking again while waiting keeps the same countdown instead of resetting it.
    var again = svc.StartUnlock("site:youtube.com");
    True(again.Success);
    Eq(start.EligibleAt, again.EligibleAt);

    var early = svc.CompleteUnlockWithoutAi("site:youtube.com", "查资料");
    False(early.Success);
    True(early.Error!.Contains("还差"));
    Eq(2, svc.TicketsRemaining);

    clock.Now = new DateTime(2026, 12, 26, 10, 0, 59);
    False(svc.CompleteUnlockWithoutAi("site:youtube.com", "查资料").Success);
    clock.Now = new DateTime(2026, 12, 26, 10, 1, 0);
    var blank = svc.CompleteUnlockWithoutAi("site:youtube.com", "   ");
    False(blank.Success);
    True(blank.Error!.Contains("理由"));
    Eq(2, svc.TicketsRemaining);

    var ok = svc.CompleteUnlockWithoutAi("site:youtube.com", "  查资料写周报  ");
    True(ok.Success);
    Eq(1, ok.TicketsRemaining);
    Eq(new DateTime(2026, 12, 26, 10, 16, 0), ok.UnlockUntil);
    Eq(15, ok.DurationMinutes);
    Eq("查资料写周报", ok.Record!.Reason);
    Eq("YouTube", ok.Record.TargetName);
    Eq(1, svc.TicketsRemaining);

    var during = svc.HeartbeatSite("youtube.com", 5);
    True(during.Allowed);
    True(during.ActiveUnlock);
    Eq(ok.UnlockUntil, during.UnlockUntil!.Value);
    Eq(70, during.UsedSeconds); // usage still accumulates while unlocked
    Eq(1, svc.Usage.BlocksToday);

    // A fresh service instance (app restart) keeps both the grant and the spent ticket.
    svc.FlushUsage();
    var restarted = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now);
    True(restarted.GetSiteDecision("youtube.com").Allowed);
    True(restarted.GetSiteDecision("youtube.com").ActiveUnlock);
    Eq(1, restarted.TicketsRemaining);
    Eq(70, restarted.Usage.SiteSeconds["youtube.com"]);
    Eq(1, restarted.Usage.Unlocks.Count);
    Eq("查资料写周报", restarted.Usage.Unlocks[0].Reason);

    clock.Now = new DateTime(2026, 12, 26, 10, 15, 59);
    True(svc.GetSiteDecision("youtube.com").Allowed);
    clock.Now = new DateTime(2026, 12, 26, 10, 16, 0);
    var expired = svc.GetSiteDecision("youtube.com");
    False(expired.Allowed);
    False(expired.ActiveUnlock);
    Eq(DecisionCode.LimitReached, expired.Code);
    svc.HeartbeatSite("youtube.com", 5);
    Eq(2, svc.Usage.BlocksToday);

    // Second ticket works after waiting again.
    var s2 = svc.StartUnlock("site:youtube.com");
    True(s2.Success);
    clock.Now = clock.Now.AddSeconds(60);
    var second = svc.CompleteUnlockWithoutAi("site:youtube.com", "把剩下的教程看完");
    True(second.Success);
    Eq(0, second.TicketsRemaining);

    clock.Now = clock.Now.AddMinutes(16);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    var s3 = svc.StartUnlock("site:youtube.com");
    False(s3.Success);
    True(s3.Error!.Contains("用完"));
    clock.Now = clock.Now.AddSeconds(60);
    var third = svc.CompleteUnlockWithoutAi("site:youtube.com", "第三次");
    False(third.Success);
    True(third.Error!.Contains("用完") || third.Error!.Contains("先点"));
    Eq(0, svc.TicketsRemaining);
    False(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("unlock works for apps and rejects unknown targets", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 15, 0, 0));
    var svc = NewService(clock, "appunlock");
    EnableApp(svc, "steam.exe", 1);
    for (var i = 0; i < 12; i++) svc.RecordAppTick("steam.exe", 5);
    False(svc.GetAppDecision("steam.exe").Allowed);

    var bad1 = svc.StartUnlock("app:unknown.exe");
    False(bad1.Success);
    Eq("找不到对应的规则，无法使用解锁券。", bad1.Error);
    False(svc.StartUnlock("site:youtube.com").Success); // no such rule in this service
    False(svc.StartUnlock("garbage").Success);
    False(svc.CompleteUnlockWithoutAi("app:unknown.exe", "x").Success);

    True(svc.StartUnlock("app:C:\\Games\\Steam.EXE").Success);
    clock.Now = clock.Now.AddSeconds(60);
    var ok = svc.CompleteUnlockWithoutAi("app:steam.exe", "和朋友约好打一局");
    True(ok.Success);
    Eq("app:steam.exe", ok.Target);
    var d = svc.GetAppDecision("steam.exe");
    True(d.Allowed);
    True(d.ActiveUnlock);
    svc.UpdateConfig(c => c.UnlockDurationMinutes = 5);
    var recorded = svc.Usage.Unlocks[0];
    Eq(15, recorded.DurationMinutes);
    clock.Now = clock.Now.AddMinutes(16);
    False(svc.GetAppDecision("steam.exe").Allowed);
});

Test("per-day tickets and usage reset at rollover", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 23, 50, 0));
    var svc = NewService(clock, "rollover");
    svc.UpdateConfig(c => c.NightLock.Enabled = false); // this test isolates daily quota/ticket rollover
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    svc.StartUnlock("site:youtube.com");
    clock.Now = clock.Now.AddSeconds(60);
    True(svc.CompleteUnlockWithoutAi("site:youtube.com", "看完这个视频").Success);
    True(svc.GetSiteDecision("youtube.com").Allowed);
    Eq(1, svc.TicketsRemaining);
    Eq("2026-12-26", svc.Usage.Date);

    clock.Now = new DateTime(2026, 12, 27, 0, 0, 1);
    var d = svc.GetSiteDecision("youtube.com");
    True(d.Allowed);
    Eq(0, d.UsedSeconds);
    Eq(2, svc.TicketsRemaining);
    Eq("2026-12-27", svc.Usage.Date);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.SiteSeconds.Values.Sum());
    Eq(0, svc.Usage.BlocksToday);
    True(File.Exists(Path.Combine(svc.RootDir, "usage", "usage-2026-12-26.json")));
    True(File.Exists(Path.Combine(svc.RootDir, "usage", "usage-2026-12-27.json")));
});

// ---------- storage resilience ----------
Test("config round-trips and survives corruption with a backup", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var root = NewRoot("storage");
    var svc = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now);
    EnableSite(svc, "example.com", "示例", 45, new TimeWindow { Start = "22:30", End = "07:15" });
    svc.UpdateConfig(c => { c.UnlockTicketsPerDay = 3; c.UnlockWaitSeconds = 90; c.UnlockDurationMinutes = 10; });

    var reloaded = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now);
    var site = reloaded.Config.SiteRules.First(r => r.Domain == "example.com");
    Eq("示例", site.DisplayName);
    Eq(45, site.DailyLimitMinutes);
    Eq("22:30", site.BlockedWindows[0].Start);
    Eq("07:15", site.BlockedWindows[0].End);
    Eq(3, reloaded.Config.UnlockTicketsPerDay);
    Eq(90, reloaded.Config.UnlockWaitSeconds);
    Eq(10, reloaded.Config.UnlockDurationMinutes);
    True(File.Exists(Path.Combine(root, "usage", "usage-2026-12-26.json")));

    File.WriteAllText(Path.Combine(root, "config.json"), "{ this is not json");
    var store = new AnchorStore(new AnchorPaths(root));
    var fallback = store.LoadConfig();
    True(fallback.AppRules.Count > 0);
    True(!string.IsNullOrEmpty(store.LastLoadWarning));
    True(Directory.GetFiles(root, "config.corrupt-*.json").Length == 1);
    // Permission-free invariant: every persisted byte stays inside the data directory.
    True(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length >= 3);
});

Test("transient config read errors never overwrite the file and fall back to the last-known-good copy", () =>
{
    var root = NewRoot("config-io");
    var store = new AnchorStore(new AnchorPaths(root));
    var saved = AnchorConfig.CreateDefault();
    saved.UnlockTicketsPerDay = 4;
    store.SaveConfig(saved);
    var path = store.Paths.ConfigFile;
    var before = File.ReadAllBytes(path);
    True(File.Exists(store.Paths.ConfigBackupFile));

    using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var blocked = new AnchorStore(new AnchorPaths(root));
        var loaded = blocked.LoadConfig();
        Eq(4, loaded.UnlockTicketsPerDay);
        True(!string.IsNullOrEmpty(blocked.LastLoadWarning));
        True(blocked.LastLoadWarning!.Contains("暂时无法读取"));
        var refused = false;
        try { blocked.SaveConfig(loaded); }
        catch (IOException) { refused = true; }
        True(refused); // a transiently unreadable config must not be overwritten this session
    }

    True(before.SequenceEqual(File.ReadAllBytes(path))); // the original config bytes must be untouched while locked
    var reopened = new AnchorStore(new AnchorPaths(root)).LoadConfig();
    Eq(4, reopened.UnlockTicketsPerDay);
});

Test("transient usage read errors preserve the file and later writes recover", () =>
{
    var root = NewRoot("usage-io");
    var store = new AnchorStore(new AnchorPaths(root));
    var date = "2026-12-26";
    store.SaveUsage(new DailyUsage { Date = date, AppSeconds = new() { ["steam.exe"] = 300 } });
    var path = store.Paths.UsageFile(date);
    var before = File.ReadAllBytes(path);
    True(File.Exists(store.Paths.UsageBackupFile(date)));

    var blocked = new AnchorStore(new AnchorPaths(root));
    DailyUsage? loaded;
    using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        loaded = blocked.LoadUsage(date);
        True(loaded is not null);
        Eq(300, loaded!.AppSeconds["steam.exe"]);
        True(!string.IsNullOrEmpty(blocked.LastLoadWarning));
        True(blocked.LastLoadWarning!.Contains("暂时无法读取"));
        loaded.AppSeconds["steam.exe"] = 999;
        False(blocked.SaveUsage(loaded)); // while still locked, no saved revision may advance
    }

    True(before.SequenceEqual(File.ReadAllBytes(path))); // a locked usage file must never be replaced with empty/partial data
    True(blocked.SaveUsage(loaded!)); // retry after the lock is released
    var reopened = new AnchorStore(new AnchorPaths(root)).LoadUsage(date);
    Eq(999, reopened!.AppSeconds["steam.exe"]);
    True(new AnchorStore(new AnchorPaths(root)).ListUsageDates().SequenceEqual(new[] { new DateTime(2026, 12, 26) }));
});

Test("block counting never prevents the overlay and recovers when the usage file unlocks", () =>
{
    var root = NewRoot("usage-block-lock");
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    var path = store.Paths.UsageFile(svc.Usage.Date);
    using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        svc.NoteBlockState("site:youtube.com", true);
        Eq(1, svc.Usage.BlocksToday);
        svc.NoteBlockState("site:youtube.com", true);
        Eq(1, svc.Usage.BlocksToday);
        svc.FlushUsage(); // locked; must not throw or falsely mark the state saved
    }
    svc.FlushUsage();
    var reopened = new AnchorStore(new AnchorPaths(root)).LoadUsage(svc.Usage.Date);
    Eq(1, reopened!.BlocksToday);
});

Test("a missing main usage file is restored from last-good instead of overwriting it with empty data", () =>
{
    var root = NewRoot("usage-missing-main");
    var store = new AnchorStore(new AnchorPaths(root));
    var date = "2026-12-26";
    store.SaveUsage(new DailyUsage { Date = date, AppSeconds = new() { ["steam.exe"] = 300 } });
    File.Delete(store.Paths.UsageFile(date));
    var reopened = new AnchorStore(new AnchorPaths(root));
    var restored = reopened.LoadUsage(date);
    True(restored is not null);
    Eq(300, restored!.AppSeconds["steam.exe"]);
    True(!string.IsNullOrEmpty(reopened.LastLoadWarning));
    True(File.Exists(reopened.Paths.UsageFile(date)));
    Eq(300, new AnchorStore(new AnchorPaths(root)).LoadUsage(date)!.AppSeconds["steam.exe"]);
});

Test("midnight rollover flushes the old day's debounced usage before switching files", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 23, 59, 59));
    var root = NewRoot("usage-rollover-flush");
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    svc.RecordAppTick("steam.exe", 5); // queued, not written immediately
    clock.Now = new DateTime(2026, 12, 27, 0, 0, 5);
    _ = svc.Usage; // triggers Rollover into 12-27
    var oldDay = store.LoadUsage("2026-12-26");
    True(oldDay is not null);
    Eq(5, oldDay!.AppSeconds["steam.exe"]);
    var newDay = store.LoadUsage("2026-12-27");
    True(newDay is not null);
});

Test("API key is encrypted with current-user DPAPI on disk and decrypted in memory", () =>
{
    var root = NewRoot("dpapi-roundtrip");
    var store = new AnchorStore(new AnchorPaths(root));
    var config = AnchorConfig.CreateDefault();
    config.Ai.Enabled = true;
    config.Ai.ApiKey = "sk-dpapi-secret-123";
    store.SaveConfig(config);
    var raw = File.ReadAllText(store.Paths.ConfigFile);
    True(!raw.Contains("sk-dpapi-secret-123"));
    True(raw.Contains(DpapiSecretProtector.Prefix));
    var backupRaw = File.ReadAllText(store.Paths.ConfigBackupFile);
    True(!backupRaw.Contains("sk-dpapi-secret-123"));
    True(backupRaw.Contains(DpapiSecretProtector.Prefix));
    var reopened = new AnchorStore(new AnchorPaths(root));
    var loaded = reopened.LoadConfig();
    Eq("sk-dpapi-secret-123", loaded.Ai.ApiKey);
    False(reopened.ApiKeyUnavailable);
    True(DpapiSecretProtector.IsProtected(DpapiSecretProtector.Protect("x")));
    Eq("秘密-🔑", DpapiSecretProtector.Unprotect(DpapiSecretProtector.Protect("秘密-🔑")));
    True(!string.IsNullOrEmpty(config.Ai.ApiKey)); // storage must not mutate the live config
    Eq("sk-dpapi-secret-123", config.Ai.ApiKey);
});

Test("legacy plaintext API key migrates to DPAPI on first load", () =>
{
    var root = NewRoot("dpapi-legacy");
    var store = new AnchorStore(new AnchorPaths(root));
    var config = AnchorConfig.CreateDefault();
    config.Ai.Enabled = true;
    config.Ai.ApiKey = "sk-legacy-plaintext";
    File.WriteAllText(store.Paths.ConfigFile, JsonSerializer.Serialize(config));
    True(File.ReadAllText(store.Paths.ConfigFile).Contains("sk-legacy-plaintext"));
    var reopened = new AnchorStore(new AnchorPaths(root));
    var loaded = reopened.LoadConfig();
    Eq("sk-legacy-plaintext", loaded.Ai.ApiKey);
    True(reopened.ApiKeyMigrated);
    True(string.IsNullOrEmpty(reopened.LastLoadWarning)); // routine migration is a settings note, not a recovery warning
    var raw = File.ReadAllText(store.Paths.ConfigFile);
    False(raw.Contains("sk-legacy-plaintext"));
    True(raw.Contains(DpapiSecretProtector.Prefix));
    var backupRaw = File.ReadAllText(store.Paths.ConfigBackupFile);
    False(backupRaw.Contains("sk-legacy-plaintext"));
    True(backupRaw.Contains(DpapiSecretProtector.Prefix));
    Eq("sk-legacy-plaintext", new AnchorStore(new AnchorPaths(root)).LoadConfig().Ai.ApiKey);
});

Test("an unreadable API key ciphertext is preserved on save and replaced only by a new key", () =>
{
    var root = NewRoot("dpapi-unreadable");
    var store = new AnchorStore(new AnchorPaths(root));
    var config = AnchorConfig.CreateDefault();
    config.Ai.ApiKey = "sk-before-tamper";
    store.SaveConfig(config);
    var badToken = DpapiSecretProtector.Prefix + "AAAA";
    var node = JsonNode.Parse(File.ReadAllText(store.Paths.ConfigFile))!.AsObject();
    node["Ai"]!["ApiKey"] = badToken;
    File.WriteAllText(store.Paths.ConfigFile, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    var reopened = new AnchorStore(new AnchorPaths(root));
    var loaded = reopened.LoadConfig();
    Eq("", loaded.Ai.ApiKey);
    True(reopened.ApiKeyUnavailable);
    True(!string.IsNullOrEmpty(reopened.LastLoadWarning));
    True(reopened.LastLoadWarning!.Contains("无法"));
    True(File.ReadAllText(store.Paths.ConfigFile).Contains(badToken));

    loaded.UnlockTicketsPerDay = 7;
    reopened.SaveConfig(loaded);
    True(File.ReadAllText(store.Paths.ConfigFile).Contains(badToken));
    True(reopened.ApiKeyUnavailable);
    Eq(7, new AnchorStore(new AnchorPaths(root)).LoadConfig().UnlockTicketsPerDay);

    loaded.Ai.ApiKey = "sk-replacement";
    reopened.SaveConfig(loaded);
    False(reopened.ApiKeyUnavailable);
    var replacementRaw = File.ReadAllText(store.Paths.ConfigFile);
    False(replacementRaw.Contains("sk-replacement"));
    False(replacementRaw.Contains(badToken));
    Eq("sk-replacement", new AnchorStore(new AnchorPaths(root)).LoadConfig().Ai.ApiKey);
});

Test("update backup config copy removes the API key without touching the original", () =>
{
    var root = NewRoot("dpapi-backup");
    var store = new AnchorStore(new AnchorPaths(root));
    var config = AnchorConfig.CreateDefault();
    config.Ai.ApiKey = "sk-backup-secret";
    config.UnlockTicketsPerDay = 3;
    store.SaveConfig(config);
    var original = File.ReadAllBytes(store.Paths.ConfigFile);
    var destination = Path.Combine(root, "updates", "backup", "config.json");
    AnchorStore.WriteRedactedConfigCopy(store.Paths.ConfigFile, destination);
    var raw = File.ReadAllText(destination);
    False(raw.Contains("sk-backup-secret"));
    False(raw.Contains(DpapiSecretProtector.Prefix));
    var backupConfig = JsonSerializer.Deserialize<AnchorConfig>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    Eq("", backupConfig.Ai.ApiKey);
    Eq(3, backupConfig.UnlockTicketsPerDay);
    True(original.SequenceEqual(File.ReadAllBytes(store.Paths.ConfigFile)));
    Eq("sk-backup-secret", new AnchorStore(new AnchorPaths(root)).LoadConfig().Ai.ApiKey);
});

Test("corrupt config diagnostic copy redacts a legacy plaintext API key", () =>
{
    var root = NewRoot("corrupt-redact");
    var store = new AnchorStore(new AnchorPaths(root));
    var config = AnchorConfig.CreateDefault();
    config.Ai.ApiKey = "sk-corrupt-secret-456";
    File.WriteAllText(store.Paths.ConfigFile, JsonSerializer.Serialize(config) + "\n{ this is not json");
    var loaded = new AnchorStore(new AnchorPaths(root)).LoadConfig();
    True(loaded is not null);
    var corrupt = Directory.GetFiles(root, "config.corrupt-*.json").Single();
    var raw = File.ReadAllText(corrupt);
    False(raw.Contains("sk-corrupt-secret-456"));
    True(raw.Contains("\"ApiKey\":\"\""));
});

Test("update backup copy of a corrupt config still redacts the key instead of blocking", () =>
{
    var root = NewRoot("backup-corrupt-redact");
    var store = new AnchorStore(new AnchorPaths(root));
    var config = AnchorConfig.CreateDefault();
    config.Ai.ApiKey = "sk-corrupt-backup-789";
    var raw = JsonSerializer.Serialize(config) + "\n{ trailing garbage";
    File.WriteAllText(store.Paths.ConfigFile, raw);
    var destination = Path.Combine(root, "backup", "config.json");
    AnchorStore.WriteRedactedConfigCopy(store.Paths.ConfigFile, destination);
    var backup = File.ReadAllText(destination);
    False(backup.Contains("sk-corrupt-backup-789"));
    True(backup.Contains("\"ApiKey\":\"\""));
    Eq(raw, File.ReadAllText(store.Paths.ConfigFile));
});

Test("high-frequency usage ticks are queued and flushed off the calling thread", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var root = NewRoot("usage-batch");
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    svc.RecordAppTick("steam.exe", 5);
    svc.FlushUsageIfDue(TimeSpan.Zero);
    var saved = 0;
    var deadline = DateTime.UtcNow.AddSeconds(3);
    while (DateTime.UtcNow < deadline)
    {
        Thread.Sleep(20);
        var usage = store.LoadUsage("2026-12-26");
        if (usage is not null && usage.AppSeconds.TryGetValue("steam.exe", out saved) && saved == 5) break;
    }
    Eq(5, saved);
});

Test("config updates are applied in memory only after the save succeeds", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var root = NewRoot("config-transaction");
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    var initialTickets = svc.Config.UnlockTicketsPerDay;
    var changed = false;
    using (var hold = new FileStream(store.Paths.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        try { svc.UpdateConfig(c => c.UnlockTicketsPerDay = 5); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { changed = true; }
    }
    True(changed);
    Eq(initialTickets, svc.Config.UnlockTicketsPerDay);
    Eq(initialTickets, new AnchorStore(new AnchorPaths(root)).LoadConfig().UnlockTicketsPerDay);
});

Test("installed fallback data migrates to LocalAppData without deleting the source or copying updates", () =>
{
    var source = NewRoot("migration-src");
    Directory.CreateDirectory(Path.Combine(source, "usage"));
    Directory.CreateDirectory(Path.Combine(source, "reviews"));
    Directory.CreateDirectory(Path.Combine(source, "updates"));
    File.WriteAllText(Path.Combine(source, "config.json"), "{}");
    File.WriteAllText(Path.Combine(source, "usage", "usage-2026-12-26.json"), "{}");
    File.WriteAllText(Path.Combine(source, "reviews", "review-week-2026-12-21.json"), "{}");
    File.WriteAllText(Path.Combine(source, "anchor.log"), "log");
    File.WriteAllText(Path.Combine(source, "updates", "installer.exe"), "big");
    File.WriteAllText(Path.Combine(source, "partial.tmp"), "tmp");
    File.WriteAllText(Path.Combine(source, ".write-test-abc"), "probe");
    var parent = NewRoot("migration-target");
    var target = Path.Combine(parent, "Anchor");

    True(AnchorService.TryMigrateDataDirectory(source, target));
    True(File.Exists(Path.Combine(target, "config.json")));
    True(File.Exists(Path.Combine(target, "usage", "usage-2026-12-26.json")));
    True(File.Exists(Path.Combine(target, "reviews", "review-week-2026-12-21.json")));
    True(File.Exists(Path.Combine(target, "anchor.log")));
    False(Directory.Exists(Path.Combine(target, "updates")));
    False(File.Exists(Path.Combine(target, "partial.tmp")));
    False(File.Exists(Path.Combine(target, ".write-test-abc")));
    True(File.Exists(Path.Combine(source, "config.json"))); // source stays as a backup
    False(AnchorService.TryMigrateDataDirectory(source, target)); // never overwrite an existing target config

    var occupied = NewRoot("migration-occupied");
    File.WriteAllText(Path.Combine(occupied, "other.txt"), "keep me");
    False(AnchorService.TryMigrateDataDirectory(source, occupied));
    True(File.Exists(Path.Combine(occupied, "other.txt")));
});

Test("out-of-range config values are sanitized", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var svc = NewService(clock, "sanitize");
    svc.UpdateConfig(c =>
    {
        c.UnlockTicketsPerDay = 999;
        c.UnlockWaitSeconds = -5;
        c.UnlockDurationMinutes = 0;
        c.IdleThresholdSeconds = 1;
        c.QuotaReminderPercent = 150;
        c.UnlockReminderSeconds = 900;
        c.ReminderSound = true;
    });
    Eq(20, svc.Config.UnlockTicketsPerDay);
    Eq(0, svc.Config.UnlockWaitSeconds);
    Eq(1, svc.Config.UnlockDurationMinutes);
    Eq(10, svc.Config.IdleThresholdSeconds);
    Eq(99, svc.Config.QuotaReminderPercent);
    Eq(600, svc.Config.UnlockReminderSeconds);
    True(svc.Config.ReminderSound);
    svc.UpdateConfig(c =>
    {
        c.QuotaReminderPercent = -5;
        c.UnlockReminderSeconds = -10;
    });
    Eq(0, svc.Config.QuotaReminderPercent);
    Eq(0, svc.Config.UnlockReminderSeconds);
});

// ---------- optional AI judge ----------
Test("AI approval: wait first, judge sees context, approval consumes a ticket", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("查资料写周报，合理。", minutes: 7));
    var svc = NewService(clock, "ai-approve", judge);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    var start = svc.StartUnlock("site:youtube.com");
    True(start.Success);
    True(start.AiEnabled);

    // A too-early attempt fails before any AI call.
    var early = svc.CompleteUnlockAsync("site:youtube.com", "查资料").GetAwaiter().GetResult();
    False(early.Success);
    True(early.Error!.Contains("还差"));
    Eq(0, judge.Calls.Count);

    clock.Now = new DateTime(2026, 12, 26, 10, 1, 0);
    var res = svc.CompleteUnlockAsync("site:youtube.com", "查一下教程里那段代码怎么写").GetAwaiter().GetResult();
    True(res.Success);
    True(res.AiChecked);
    False(res.AiRejected);
    Eq("查资料写周报，合理。", res.AiComment);
    Eq(1, judge.Calls.Count);
    var call = judge.Calls[0];
    Eq("网站", call.TargetKind);
    Eq("YouTube", call.TargetName);
    Eq("site:youtube.com", call.TargetKey);
    Eq("查一下教程里那段代码怎么写", call.Reason);
    Eq(60, call.UsedSeconds);
    Eq(1, call.LimitMinutes);
    Eq(15, call.MaxGrantMinutes);
    True(call.Settings.Enabled);
    Eq("https://ai.example.test/v1/chat/completions", call.Settings.Endpoint);
    Eq("test-model", call.Settings.Model);
    Eq("sk-test-key", call.Settings.ApiKey);

    Eq(1, res.TicketsRemaining);
    Eq(7, res.DurationMinutes); // duration comes from the AI verdict, not the fixed default
    Eq(clock.Now.AddMinutes(7), res.UnlockUntil);
    Eq(1, svc.TicketsRemaining);
    var record = svc.Usage.Unlocks.Single();
    Eq("查一下教程里那段代码怎么写", record.Reason);
    Eq(7, record.DurationMinutes);
    True(record.AiChecked);
    True(record.AiApproved);
    Eq("查资料写周报，合理。", record.AiComment);
    Eq("test-model", record.AiModel);
    var after = svc.GetSiteDecision("youtube.com");
    True(after.Allowed);
    True(after.ActiveUnlock);
    Eq(clock.Now.AddMinutes(7), after.UnlockUntil!.Value);
    Eq(1, svc.Usage.BlocksToday);

    // Persisted through a restart: the AI metadata travels with the local record.
    var restarted = new AnchorService(new AnchorStore(new AnchorPaths(svc.RootDir)), () => clock.Now,
        new FakeAiJudge { Handler = _ => throw new InvalidOperationException("no AI call expected") });
    var reloaded = restarted.Usage.Unlocks.Single();
    True(reloaded.AiChecked);
    Eq("查资料写周报，合理。", reloaded.AiComment);
    Eq(1, restarted.TicketsRemaining);
});

Test("AI chooses the granted minutes within the cap; expiry re-blocks like before", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 9, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("只查一条资料，给 6 分钟。", minutes: 6));
    var svc = NewService(clock, "ai-negotiated-minutes", judge);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 3; c.UnlockDurationMinutes = 30; });
    EnableAi(svc);
    EnableSite(svc, "zhihu.com", "知乎", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("zhihu.com", 5);
    False(svc.GetSiteDecision("zhihu.com").Allowed);

    var start = svc.StartUnlock("site:zhihu.com");
    True(start.Success);
    Eq(30, start.MaxGrantMinutes);
    var res = svc.CompleteUnlockAsync("site:zhihu.com", "只查一条资料，大约六分钟").GetAwaiter().GetResult();
    True(res.Success);
    Eq(30, judge.Calls[0].MaxGrantMinutes);
    Eq(6, res.DurationMinutes);
    Eq(6, res.Record!.DurationMinutes);
    Eq(6, svc.Usage.Unlocks.Last().DurationMinutes);
    Eq(2, res.TicketsRemaining);
    Eq(clock.Now.AddMinutes(6), res.UnlockUntil);

    var during = svc.GetSiteDecision("zhihu.com");
    True(during.Allowed);
    True(during.ActiveUnlock);
    Eq(clock.Now.AddMinutes(6), during.UnlockUntil!.Value);
    clock.Now = clock.Now.AddMinutes(6).AddSeconds(-1);
    True(svc.GetSiteDecision("zhihu.com").Allowed);
    clock.Now = clock.Now.AddSeconds(1);
    var expired = svc.GetSiteDecision("zhihu.com");
    False(expired.Allowed);
    False(expired.ActiveUnlock);
    Eq(DecisionCode.LimitReached, expired.Code);

    // A second request: the model proposes a huge duration, but Anchor clamps it to the configured per-unlock cap.
    judge.Respond(ApprovedVerdict("可以，但不要拖太久。", minutes: 999));
    var secondStart = svc.StartUnlock("site:zhihu.com");
    True(secondStart.Success);
    var capped = svc.CompleteUnlockAsync("site:zhihu.com", "要把这套题做完，大概四十分钟").GetAwaiter().GetResult();
    True(capped.Success);
    Eq(30, judge.Calls[1].MaxGrantMinutes);
    Eq(30, capped.DurationMinutes);
    Eq(30, svc.Usage.Unlocks.Last().DurationMinutes);
    Eq(30, capped.UnlockUntil.Subtract(clock.Now).TotalMinutes);
    Eq(1, capped.TicketsRemaining);
    clock.Now = clock.Now.AddMinutes(30);
    False(svc.GetSiteDecision("zhihu.com").Allowed);
});

Test("AI approval without a positive minutes value is treated as unavailable", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 9, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(new AiVerdict { Available = true, Approved = true, Minutes = 0, Comment = "可以。" });
    var svc = NewService(clock, "ai-invalid-minutes", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");

    var res = svc.CompleteUnlockAsync("site:youtube.com", "要查报告资料").GetAwaiter().GetResult();
    False(res.Success);
    False(res.AiChecked);
    False(res.AiRejected);
    True(res.Error!.Contains("没有给出有效的解锁时长"));
    True(res.Error!.Contains("未扣券"));
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.UnlockGrants.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    svc.UpdateConfig(c => c.Ai.AllowWhenUnavailable = true);
    var fallback = svc.CompleteUnlockAsync("site:youtube.com", "要查报告资料").GetAwaiter().GetResult();
    True(fallback.Success);
    False(fallback.AiChecked);
    Eq(10, fallback.DurationMinutes); // fallback uses the fixed default fallback minutes, not the per-unlock cap
    True(fallback.AiComment.Contains("没有给出有效的解锁时长"));
    Eq(1, fallback.TicketsRemaining);
});

Test("AI configuration or security errors never trigger the unavailable fallback", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 9, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(new AiVerdict { Available = false, ConfigurationError = true, Error = "非回环明文 HTTP 地址被安全策略拒绝" });
    var svc = NewService(clock, "ai-config-error", judge);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.Ai.AllowWhenUnavailable = true; c.Ai.FallbackUnlockMinutes = 10; });
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");
    var result = svc.CompleteUnlockAsync("site:youtube.com", "要查报告资料，大概 5 分钟。").GetAwaiter().GetResult();
    False(result.Success);
    True(result.Error!.Contains("不能使用备用放行"));
    True(result.Error!.Contains("安全策略"));
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.UnlockGrants.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("async unlock with AI disabled keeps the old behaviour and never calls the judge", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var judge = new FakeAiJudge();
    var svc = NewService(clock, "ai-off", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    var start = svc.StartUnlock("site:youtube.com");
    True(start.Success);
    False(start.AiEnabled);
    var blank = svc.CompleteUnlockAsync("site:youtube.com", "  ").GetAwaiter().GetResult();
    False(blank.Success);
    var ok = svc.CompleteUnlockAsync("site:youtube.com", "随便写一句也能过").GetAwaiter().GetResult();
    True(ok.Success);
    Eq(0, judge.Calls.Count);
    False(ok.AiChecked);
    Eq(1, ok.TicketsRemaining);
    False(svc.Usage.Unlocks.Single().AiChecked);
    True(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("AI refusal keeps tickets and the pending countdown; a retry can be approved", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var judge = new FakeAiJudge();
    var svc = NewService(clock, "ai-refuse", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");

    judge.Respond(RefusedVerdict("“再玩一会”没有说清现在必须做什么。"));
    var refused = svc.CompleteUnlockAsync("site:youtube.com", "再玩一会").GetAwaiter().GetResult();
    False(refused.Success);
    True(refused.AiRejected);
    True(refused.AiChecked);
    True(refused.Error!.Contains("不够充分"));
    True(refused.Error!.Contains("没有说清现在必须做什么"));
    Eq("“再玩一会”没有说清现在必须做什么。", refused.AiComment);
    Eq(1, judge.Calls.Count);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.UnlockGrants.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    // No new StartUnlock call is needed: the original wait is still valid.
    judge.Respond(ApprovedVerdict("要查明天要交的报告资料，合理。"));
    var approved = svc.CompleteUnlockAsync("site:youtube.com", "要查明天要交的报告里的资料，大约十分钟").GetAwaiter().GetResult();
    True(approved.Success);
    True(approved.AiChecked);
    Eq(2, judge.Calls.Count);
    Eq(1, approved.TicketsRemaining);
    var record = svc.Usage.Unlocks.Single();
    Eq("要查明天要交的报告里的资料，大约十分钟", record.Reason);
    True(record.AiApproved);
    True(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("AI unavailable is fail-closed by default and needs an explicit opt-in to fall back", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(new AiVerdict { Available = false, Error = "模拟超时" });
    var svc = NewService(clock, "ai-unavailable", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");

    var blocked = svc.CompleteUnlockAsync("site:youtube.com", "要查报告资料").GetAwaiter().GetResult();
    False(blocked.Success);
    False(blocked.AiRejected);
    False(blocked.AiChecked);
    True(blocked.Error!.Contains("AI 审核暂时不可用"));
    True(blocked.Error!.Contains("未扣券"));
    True(blocked.Error!.Contains("模拟超时"));
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.UnlockGrants.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    svc.UpdateConfig(c => c.Ai.AllowWhenUnavailable = true);
    var fallback = svc.CompleteUnlockAsync("site:youtube.com", "要查报告资料").GetAwaiter().GetResult();
    True(fallback.Success);
    False(fallback.AiChecked);
    Eq(1, fallback.TicketsRemaining);
    var record = svc.Usage.Unlocks.Single();
    False(record.AiChecked);
    False(record.AiApproved);
    True(record.AiComment.Contains("备用设置放行"));
    True(record.AiComment.Contains("模拟超时"));
    Eq(2, judge.Calls.Count);
    True(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("an unlock is revalidated after the AI call: a rule disabled mid-review blocks the grant", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 26, 10, 0, 0));
    var judge = new FakeAiJudge();
    var gate = new TaskCompletionSource<AiVerdict>(TaskCreationOptions.RunContinuationsAsynchronously);
    judge.Handler = _ => gate.Task;
    var svc = NewService(clock, "ai-revalidate", judge);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 1; });
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");

    var pending = svc.CompleteUnlockAsync("site:youtube.com", "要查明天要交的报告里的资料");
    True(!pending.IsCompleted); // must not hold its lock or block while the AI answers
    // State changes while the judge is thinking; this UpdateConfig would deadlock if the lock were still held.
    svc.UpdateConfig(c => c.SiteRules.First(r => r.Domain == "youtube.com").Enabled = false);
    gate.SetResult(ApprovedVerdict("可以。"));
    var result = pending.GetAwaiter().GetResult();
    False(result.Success);
    True(result.Error!.Contains("规则已变更"));
    Eq(1, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.UnlockGrants.Count);
    Eq(1, judge.Calls.Count);

    svc.UpdateConfig(c => c.SiteRules.First(r => r.Domain == "youtube.com").Enabled = true);
    False(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("AI verdict parser accepts plain, fenced and embedded JSON, and rejects malformed answers", () =>
{
    var plain = OpenAiCompatibleJudge.ParseVerdict("{\"approved\": true, \"minutes\": 7, \"comment\": \"查资料可以\"}", "m");
    True(plain.Available);
    True(plain.Approved);
    Eq(7, plain.Minutes);
    Eq("查资料可以", plain.Comment);
    Eq("m", plain.Model);

    var fenced = OpenAiCompatibleJudge.ParseVerdict("```json\n{\"approved\": false, \"minutes\": 0, \"comment\": \"再玩一会不够具体\"}\n```", "m");
    True(fenced.Available);
    False(fenced.Approved);
    Eq(0, fenced.Minutes);
    Eq("再玩一会不够具体", fenced.Comment);

    var embedded = OpenAiCompatibleJudge.ParseVerdict("判定如下：{\"approved\": true, \"minutes\": 5} 完毕", "m");
    True(embedded.Available);
    True(embedded.Approved);
    Eq(5, embedded.Minutes);
    True(embedded.Comment.Length > 0);

    var stringBool = OpenAiCompatibleJudge.ParseVerdict("{\"approved\":\"false\",\"comment\":\"不行\"}", "m");
    True(stringBool.Available);
    False(stringBool.Approved);
    Eq(0, stringBool.Minutes);
    Eq("不行", stringBool.Comment);

    var stringMinutes = OpenAiCompatibleJudge.ParseVerdict("{\"approved\":true,\"minutes\":\"8\"}", "m");
    True(stringMinutes.Available);
    True(stringMinutes.Approved);
    Eq(8, stringMinutes.Minutes);

    foreach (var bad in new[]
             {
                 "我觉得可以", "{\"comment\":\"x\"}", "{\"approved\":\"maybe\"}", "{\"approved\":true, broken",
                 "{\"approved\":true,\"comment\":\"可以\"}", "{\"approved\":true,\"minutes\":0}",
                 "{\"approved\":true,\"minutes\":-3}", "{\"approved\":true,\"minutes\":\"soon\"}",
             })
    {
        var verdict = OpenAiCompatibleJudge.ParseVerdict(bad, "m");
        False(verdict.Available);
        True(!string.IsNullOrEmpty(verdict.Error));
    }
});

Test("OpenAI-compatible judge sends the expected HTTP request and parses the reply", () =>
{
    var stub = new StubHttpHandler(_ => ChatCompletionResponse("{\"approved\":true,\"minutes\":8,\"comment\":\"查资料可以。\"}"));
    var client = new OpenAiCompatibleJudge(new HttpClient(stub));
    var cfg = new AiJudgeConfig
    {
        Enabled = true, Endpoint = "https://ai.example.test/v1/chat/completions", Model = "demo-model",
        ApiKey = "sk-secret", TimeoutSeconds = 5,
    };
    var request = new AiJudgeRequest
    {
        TargetKind = "网站", TargetName = "YouTube", TargetKey = "site:youtube.com",
        Reason = "查一下教程里那段代码怎么写", UsedSeconds = 725, LimitMinutes = 30,
        MaxGrantMinutes = 45,
        Now = new DateTime(2026, 12, 26, 10, 5, 0), Settings = cfg,
    };
    var verdict = client.JudgeAsync(request).GetAwaiter().GetResult();
    True(verdict.Available);
    True(verdict.Approved);
    Eq(8, verdict.Minutes);
    Eq("查资料可以。", verdict.Comment);
    Eq("demo-model", verdict.Model);

    Eq(HttpMethod.Post, stub.LastRequest!.Method);
    Eq("https://ai.example.test/v1/chat/completions", stub.LastRequest.RequestUri!.ToString());
    Eq("Bearer sk-secret", stub.LastAuthorization);
    using var doc = JsonDocument.Parse(stub.LastBody!);
    var root = doc.RootElement;
    Eq("demo-model", root.GetProperty("model").GetString());
    Eq(0, root.GetProperty("temperature").GetInt32());
    False(root.GetProperty("stream").GetBoolean());
    var messages = root.GetProperty("messages");
    Eq(2, messages.GetArrayLength());
    Eq("system", messages[0].GetProperty("role").GetString());
    var systemPrompt = messages[0].GetProperty("content").GetString()!;
    True(systemPrompt.Contains("解锁审核员"));
    True(systemPrompt.Contains("多轮协商"));
    True(systemPrompt.Contains("YouTube"));
    True(systemPrompt.Contains("12 分钟"));
    True(systemPrompt.Contains("30 分钟"));
    True(systemPrompt.Contains("本次单次解锁上限") || systemPrompt.Contains("单次解锁上限：45 分钟"));
    True(systemPrompt.Contains("minutes"));
    Eq("user", messages[1].GetProperty("role").GetString());
    Eq("查一下教程里那段代码怎么写", messages[1].GetProperty("content").GetString());
});

Test("OpenAI-compatible judge turns HTTP, format, network and timeout errors into unavailable verdicts", () =>
{
    var request = new AiJudgeRequest
    {
        TargetKind = "应用", TargetName = "Steam", TargetKey = "app:steam.exe", Reason = "查资料",
        UsedSeconds = 3600, LimitMinutes = 60, Now = new DateTime(2026, 12, 26, 10, 5, 0),
        Settings = new AiJudgeConfig { Enabled = true, Endpoint = "https://ai.example.test/v1/chat/completions", Model = "m", ApiKey = "k", TimeoutSeconds = 5 },
    };

    var unauthorized = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler((_, _, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid api key\"}}", Encoding.UTF8, "application/json"),
        }))));
    var badAuth = unauthorized.JudgeAsync(request).GetAwaiter().GetResult();
    False(badAuth.Available);
    False(badAuth.Approved);
    True(badAuth.Error!.Contains("HTTP 401"));
    True(badAuth.Error!.Contains("invalid api key"));

    var noChoices = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler(_ => "{\"foo\":1}")));
    var malformedEnvelope = noChoices.JudgeAsync(request).GetAwaiter().GetResult();
    False(malformedEnvelope.Available);
    True(malformedEnvelope.Error!.Contains("choices"));

    var badInner = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler(_ => ChatCompletionResponse("我觉得可以"))));
    var unparseable = badInner.JudgeAsync(request).GetAwaiter().GetResult();
    False(unparseable.Available);
    True(unparseable.Error!.Contains("JSON"));

    var network = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler((_, _, _) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException("boom")))));
    var noNetwork = network.JudgeAsync(request).GetAwaiter().GetResult();
    False(noNetwork.Available);
    True(noNetwork.Error!.Contains("无法连接 AI 服务"));
    True(noNetwork.Error!.Contains("boom"));

    var slowRequest = new AiJudgeRequest
    {
        TargetKind = request.TargetKind, TargetName = request.TargetName, TargetKey = request.TargetKey,
        Reason = request.Reason, UsedSeconds = request.UsedSeconds, LimitMinutes = request.LimitMinutes, Now = request.Now,
        Settings = new AiJudgeConfig { Enabled = true, Endpoint = request.Settings.Endpoint, Model = "m", TimeoutSeconds = 1 },
    };
    var slow = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler(async (_, _, ct) =>
    {
        await Task.Delay(3000, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    })));
    var timedOut = slow.JudgeAsync(slowRequest).GetAwaiter().GetResult();
    False(timedOut.Available);
    True(timedOut.Error!.Contains("1 秒内没有响应"));
});

Test("AI connection test sends a tiny chat request, reports auth errors, and never requires a verdict", () =>
{
    var reply = new StubHttpHandler(_ => ChatCompletionResponse("正常"));
    var client = new OpenAiCompatibleJudge(new HttpClient(reply));
    var cfg = new AiJudgeConfig
    {
        Enabled = true, Endpoint = "https://ai.example.test/v1/chat/completions", Model = "demo-model",
        ApiKey = "sk-secret", TimeoutSeconds = 5,
    };
    var ok = client.TestConnectionAsync(cfg).GetAwaiter().GetResult();
    True(ok.Success);
    True(ok.Message.Contains("正常"));
    Eq(HttpMethod.Post, reply.LastRequest!.Method);
    Eq("https://ai.example.test/v1/chat/completions", reply.LastRequest.RequestUri!.ToString());
    Eq("Bearer sk-secret", reply.LastAuthorization);
    using (var doc = JsonDocument.Parse(reply.LastBody!))
    {
        var root = doc.RootElement;
        Eq("demo-model", root.GetProperty("model").GetString());
        Eq(0, root.GetProperty("temperature").GetInt32());
        True(root.GetProperty("max_tokens").GetInt32() <= 32);
        False(root.GetProperty("stream").GetBoolean());
        var messages = root.GetProperty("messages");
        Eq(2, messages.GetArrayLength());
        Eq("system", messages[0].GetProperty("role").GetString());
        Eq("user", messages[1].GetProperty("role").GetString());
        True(messages[1].GetProperty("content").GetString()!.Contains("正常"));
    }

    var unauthorized = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler((_, _, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid api key\"}}", Encoding.UTF8, "application/json"),
        }))));
    var denied = unauthorized.TestConnectionAsync(cfg).GetAwaiter().GetResult();
    False(denied.Success);
    True(denied.Error.Contains("HTTP 401"));
    True(denied.Error.Contains("invalid api key"));

    var missingEndpoint = client.TestConnectionAsync(new AiJudgeConfig { Endpoint = "", Model = "demo-model" }).GetAwaiter().GetResult();
    False(missingEndpoint.Success);
    True(missingEndpoint.Error.Contains("API 地址"));

    var emptyReply = new OpenAiCompatibleJudge(new HttpClient(new StubHttpHandler(_ => ChatCompletionResponse(""))));
    var empty = emptyReply.TestConnectionAsync(cfg).GetAwaiter().GetResult();
    False(empty.Success);
    True(empty.Error.Contains("空内容"));
});

// ---------- multi-round AI negotiation & global night lock ----------
Test("multi-round negotiation: reject, counter-offer, accept; ticket only on accept", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    var svc = NewService(clock, "negotiation-flow", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);

    var start = svc.StartUnlock("site:youtube.com");
    True(start.Success);
    True(start.AiEnabled);
    Eq(15, start.MaxGrantMinutes);
    Eq(5, start.AiMaxRounds);

    // Round 1: rejected. No ticket, no grant, history kept for the next round.
    judge.Respond(RefusedVerdict("“再玩一会”不够具体，请说明现在要查什么。"));
    var r1 = svc.NegotiateAsync("site:youtube.com", "想再玩一会游戏，5 分钟").GetAwaiter().GetResult();
    True(r1.Success);
    False(r1.HasOffer);
    Eq(0, r1.OfferedMinutes);
    Eq(1, r1.Round);
    Eq(5, r1.MaxRounds);
    False(r1.RoundLimitReached);
    True(r1.AiChecked);
    Eq("“再玩一会”不够具体，请说明现在要查什么。", r1.AiComment);
    Eq(2, r1.TicketsRemaining);
    Eq(1, judge.Calls.Count);
    Eq("网站", judge.Calls[0].TargetKind);
    Eq("site:youtube.com", judge.Calls[0].TargetKey);
    Eq(15, judge.Calls[0].MaxGrantMinutes);
    Eq(1, judge.Calls[0].History.Count);
    Eq("user", judge.Calls[0].History[0].Role);
    Eq("想再玩一会游戏，5 分钟", judge.Calls[0].History[0].Content);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.UnlockGrants.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    // Round 2: user is specific and asks for 10 minutes; AI counters with an offer of 6 minutes.
    judge.Respond(ApprovedVerdict("先给 6 分钟：说清你要查什么。", minutes: 6));
    var r2 = svc.NegotiateAsync("site:youtube.com", "要查明天要交的报告里的一段资料，能给 10 分钟吗？").GetAwaiter().GetResult();
    True(r2.Success);
    True(r2.HasOffer);
    Eq(6, r2.OfferedMinutes);
    Eq(2, r2.Round);
    True(r2.AiChecked);
    Eq("先给 6 分钟：说清你要查什么。", r2.AiComment);
    Eq(2, r2.TicketsRemaining);
    Eq(2, judge.Calls.Count);
    var history2 = judge.Calls[1].History;
    Eq(3, history2.Count);
    Eq("user", history2[0].Role);
    Eq("assistant", history2[1].Role);
    Eq("user", history2[2].Role);
    Eq("想再玩一会游戏，5 分钟", history2[0].Content);
    True(history2[1].Content.Contains("不够具体"));
    Eq("要查明天要交的报告里的一段资料，能给 10 分钟吗？", history2[2].Content);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(0, svc.Usage.UnlockGrants.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    // Round 3: user accepts the idea of a shorter session and proposes 9 minutes; AI offers 9.
    judge.Respond(ApprovedVerdict("查报告资料，给 9 分钟。", minutes: 9));
    var r3 = svc.NegotiateAsync("site:youtube.com", "那我先 9 分钟，把要引用的两段资料复制出来就停。").GetAwaiter().GetResult();
    True(r3.Success);
    True(r3.HasOffer);
    Eq(9, r3.OfferedMinutes);
    Eq(3, r3.Round);
    Eq(3, judge.Calls.Count);
    Eq(5, judge.Calls[2].History.Count);
    Eq(2, r3.TicketsRemaining);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    // Accepting the final offer consumes exactly one ticket and starts the 9-minute grant from now.
    var accepted = svc.AcceptNegotiationOffer("site:youtube.com");
    True(accepted.Success);
    True(accepted.AiChecked);
    False(accepted.AiRejected);
    Eq("查报告资料，给 9 分钟。", accepted.AiComment);
    Eq(9, accepted.DurationMinutes);
    Eq(9, accepted.Record!.DurationMinutes);
    Eq(clock.Now.AddMinutes(9), accepted.UnlockUntil);
    Eq(1, accepted.TicketsRemaining);
    True(accepted.Record.AiChecked);
    True(accepted.Record.AiApproved);
    Eq("查报告资料，给 9 分钟。", accepted.Record.AiComment);
    Eq("test-model", accepted.Record.AiModel);
    Eq("那我先 9 分钟，把要引用的两段资料复制出来就停。", accepted.Record.Reason);
    Eq(3, judge.Calls.Count);
    Eq(1, svc.TicketsRemaining);
    var during = svc.GetSiteDecision("youtube.com");
    True(during.Allowed);
    True(during.ActiveUnlock);
    Eq(clock.Now.AddMinutes(9), during.UnlockUntil!.Value);
    clock.Now = clock.Now.AddMinutes(9);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    // The same offer cannot be accepted twice.
    var again = svc.AcceptNegotiationOffer("site:youtube.com");
    False(again.Success);
    True(again.Error!.Contains("没有可接受"));
    Eq(3, judge.Calls.Count);
    Eq(1, svc.TicketsRemaining);
});

Test("negotiation max rounds: no more messages, but the latest offer can still be accepted", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("先给 5 分钟。", minutes: 5));
    var svc = NewService(clock, "negotiation-rounds", judge);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.Ai.MaxRounds = 2; });
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    var start = svc.StartUnlock("site:youtube.com");
    True(start.Success);
    Eq(2, start.AiMaxRounds);

    var r1 = svc.NegotiateAsync("site:youtube.com", "要查报告资料，希望 10 分钟。").GetAwaiter().GetResult();
    True(r1.Success);
    Eq(1, r1.Round);
    Eq(2, r1.MaxRounds);
    False(r1.RoundLimitReached);
    Eq(5, r1.OfferedMinutes);

    judge.Respond(ApprovedVerdict("最多只能给 5 分钟。", minutes: 5));
    var r2 = svc.NegotiateAsync("site:youtube.com", "那 8 分钟可以吗？").GetAwaiter().GetResult();
    True(r2.Success);
    Eq(2, r2.Round);
    True(r2.RoundLimitReached);
    True(r2.HasOffer);
    Eq(5, r2.OfferedMinutes);
    Eq(2, judge.Calls.Count);

    judge.Respond(ApprovedVerdict("其实可以给 10 分钟。", minutes: 10)); // must never be reached
    var r3 = svc.NegotiateAsync("site:youtube.com", "6 分钟行不行？").GetAwaiter().GetResult();
    False(r3.Success);
    True(r3.Error!.Contains("最大轮数"));
    True(r3.RoundLimitReached);
    True(r3.HasOffer);
    Eq(5, r3.OfferedMinutes);
    Eq(2, judge.Calls.Count);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);

    var accepted = svc.AcceptNegotiationOffer("site:youtube.com");
    True(accepted.Success);
    Eq(5, accepted.DurationMinutes);
    Eq(1, accepted.TicketsRemaining);
    True(svc.GetSiteDecision("youtube.com").Allowed);
    Eq(2, judge.Calls.Count);
});

Test("negotiation unavailable: fail-closed without consuming a round; fallback produces a fallback offer needing accept", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(new AiVerdict { Available = false, Error = "模拟超时" });
    var svc = NewService(clock, "negotiation-unavailable", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");

    var n1 = svc.NegotiateAsync("site:youtube.com", "要查报告资料，大概 10 分钟。").GetAwaiter().GetResult();
    False(n1.Success);
    True(n1.Error!.Contains("AI 审核暂时不可用"));
    True(n1.Error!.Contains("未扣券"));
    True(n1.Error!.Contains("模拟超时"));
    Eq(0, n1.Round);
    False(n1.HasOffer);
    Eq(2, n1.TicketsRemaining);
    Eq(1, judge.Calls.Count);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    svc.UpdateConfig(c => c.Ai.AllowWhenUnavailable = true);
    var n2 = svc.NegotiateAsync("site:youtube.com", "要查报告资料，大概 10 分钟。").GetAwaiter().GetResult();
    True(n2.Success);
    True(n2.HasOffer);
    Eq(10, n2.OfferedMinutes); // fixed fallback uses the default 10 minutes, not the per-unlock cap
    False(n2.AiChecked);
    Eq(0, n2.Round);
    True(n2.AiComment.Contains("备用设置放行"));
    True(n2.AiComment.Contains("模拟超时"));
    Eq(2, n2.TicketsRemaining);
    Eq(2, judge.Calls.Count);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);
    False(svc.GetSiteDecision("youtube.com").Allowed);

    var accepted = svc.AcceptNegotiationOffer("site:youtube.com");
    True(accepted.Success);
    False(accepted.AiChecked);
    Eq(10, accepted.DurationMinutes);
    Eq(1, accepted.TicketsRemaining);
    Eq(2, judge.Calls.Count);
    True(accepted.AiComment.Contains("备用设置放行"));
    False(accepted.Record!.AiChecked);
    Eq(10, accepted.Record.DurationMinutes);
    True(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("reopening the unlock page keeps the in-progress negotiation and its offer", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("可以给 5 分钟。", minutes: 5));
    var svc = NewService(clock, "negotiation-reset", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    svc.StartUnlock("site:youtube.com");
    var first = svc.NegotiateAsync("site:youtube.com", "第一次协商：要查一条资料，需要 5 分钟").GetAwaiter().GetResult();
    True(first.Success);
    Eq(1, first.Round);
    Eq(5, first.OfferedMinutes);

    var restarted = svc.StartUnlock("site:youtube.com");
    True(restarted.Success);
    Eq(1, restarted.Round);
    True(restarted.HasOffer);
    Eq(5, restarted.OfferedMinutes);
    Eq("可以给 5 分钟。", restarted.AiComment);
    True(restarted.AiChecked);
    var acceptedOld = svc.AcceptNegotiationOffer("site:youtube.com");
    True(acceptedOld.Success);
    Eq(5, acceptedOld.DurationMinutes);
    Eq(1, svc.TicketsRemaining);
    True(svc.GetSiteDecision("youtube.com").Allowed);

    // Once the grant has expired, starting a genuinely new attempt gets a clean history/round count.
    clock.Now = clock.Now.AddMinutes(20);
    True(svc.StartUnlock("site:youtube.com").Success);
    judge.Respond(ApprovedVerdict("这次给 7 分钟。", minutes: 7));
    var second = svc.NegotiateAsync("site:youtube.com", "重新开始：要看完这一段教程，大概七分钟").GetAwaiter().GetResult();
    True(second.Success);
    Eq(1, second.Round); // history was reset
    Eq(7, second.OfferedMinutes);
    Eq(1, judge.Calls[1].History.Count);
    True(second.HasOffer);
    var accepted = svc.AcceptNegotiationOffer("site:youtube.com");
    True(accepted.Success);
    Eq(7, accepted.DurationMinutes);
    Eq(0, accepted.TicketsRemaining); // two separate grants consumed both tickets
});

Test("global night lock blocks every enabled rule 00:00–07:00 regardless of remaining quota; unmanaged apps stay allowed", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 0, 30, 0));
    var svc = NewService(clock, "night-lock-basic");
    svc.UpdateConfig(c => c.NightLock.IncludeRuleless = false);
    // Defaults: enabled, 00:00–07:00, every day.
    True(svc.Config.NightLock.Enabled);
    Eq("00:00", svc.Config.NightLock.Start);
    Eq("07:00", svc.Config.NightLock.End);
    EnableApp(svc, "study.exe", 0); // unlimited daily quota, still night-blocked
    EnableSite(svc, "youtube.com", "YouTube", 0);

    var app = svc.GetAppDecision("study.exe");
    False(app.Allowed);
    Eq(DecisionCode.NightBlocked, app.Code);
    Eq("app:study.exe", app.Target);
    True(app.Message.Contains("统一夜间禁用"));
    True(app.Message.Contains("00:00–07:00"));
    Eq(0, app.UsedSeconds);
    var site = svc.GetSiteDecision("youtube.com");
    False(site.Allowed);
    Eq(DecisionCode.NightBlocked, site.Code);
    Eq("site:youtube.com", site.Target);
    Eq("YouTube", site.RuleName);
    True(site.Message.Contains("00:00–07:00"));
    True(svc.GetAppDecision("notepad.exe").Allowed); // no enabled rule for it

    clock.Now = new DateTime(2026, 12, 27, 6, 59, 59);
    False(svc.GetAppDecision("study.exe").Allowed);
    clock.Now = new DateTime(2026, 12, 27, 7, 0, 0);
    True(svc.GetAppDecision("study.exe").Allowed);
    True(svc.GetSiteDecision("youtube.com").Allowed);

    clock.Now = new DateTime(2026, 12, 27, 23, 59, 59);
    True(svc.GetSiteDecision("youtube.com").Allowed);
    clock.Now = new DateTime(2026, 12, 28, 0, 0, 0);
    Eq(DecisionCode.NightBlocked, svc.GetSiteDecision("youtube.com").Code);

    svc.UpdateConfig(c => c.NightLock.Enabled = false);
    clock.Now = new DateTime(2026, 12, 28, 3, 0, 0);
    True(svc.GetAppDecision("study.exe").Allowed);
    True(svc.GetSiteDecision("youtube.com").Allowed);
});

Test("night lock is applied before per-rule limits; an approved grant bridges midnight and re-blocks at its own expiry", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 23, 50, 0));
    var svc = NewService(clock, "night-lock-grant");
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockDurationMinutes = 15; c.NightLock.Enabled = true; c.NightLock.Start = "00:00"; c.NightLock.End = "07:00"; });
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    var limitBlocked = svc.GetSiteDecision("youtube.com");
    False(limitBlocked.Allowed);
    Eq(DecisionCode.LimitReached, limitBlocked.Code);

    True(svc.StartUnlock("site:youtube.com").Success);
    var unlocked = svc.CompleteUnlockWithoutAi("site:youtube.com", "零点前后把最后一点教程看完，十五分钟够了");
    True(unlocked.Success);
    Eq(15, unlocked.DurationMinutes);
    Eq(new DateTime(2026, 12, 28, 0, 5, 0), unlocked.UnlockUntil);

    clock.Now = new DateTime(2026, 12, 27, 23, 59, 0);
    True(svc.GetSiteDecision("youtube.com").ActiveUnlock);
    // Midnight rollover: tickets/history reset, but the still-active 15-minute grant carries over.
    clock.Now = new DateTime(2026, 12, 28, 0, 0, 30);
    var afterMidnight = svc.GetSiteDecision("youtube.com");
    True(afterMidnight.Allowed);
    True(afterMidnight.ActiveUnlock);
    Eq(new DateTime(2026, 12, 28, 0, 5, 0), afterMidnight.UnlockUntil!.Value);
    Eq("2026-12-28", svc.Usage.Date);
    Eq(0, svc.Usage.Unlocks.Count);
    Eq(2, svc.TicketsRemaining);

    clock.Now = new DateTime(2026, 12, 28, 0, 5, 0);
    var expired = svc.GetSiteDecision("youtube.com");
    False(expired.Allowed);
    Eq(DecisionCode.NightBlocked, expired.Code);
    True(expired.Message.Contains("00:00–07:00"));
    clock.Now = new DateTime(2026, 12, 28, 6, 59, 59);
    Eq(DecisionCode.NightBlocked, svc.GetSiteDecision("youtube.com").Code);
    clock.Now = new DateTime(2026, 12, 28, 7, 0, 0);
    var morning = svc.GetSiteDecision("youtube.com"); // new day's quota is untouched and night lock is over
    True(morning.Allowed);
    Eq(0, morning.UsedSeconds);
});

Test("AI negotiation receives night-lock context and rejects after a state reset mid-call", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 1, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("夜间只给刚好够用的 5 分钟。", minutes: 5));
    var svc = NewService(clock, "night-ai-context", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 0);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    var start = svc.StartUnlock("site:youtube.com");
    True(start.Success);
    var reply = svc.NegotiateAsync("site:youtube.com", "有一封紧急工作邮件要回，五分钟够。").GetAwaiter().GetResult();
    True(reply.Success);
    True(reply.HasOffer);
    Eq(5, reply.OfferedMinutes);
    True(judge.Calls[0].ContextNote.Contains("统一夜间禁用时段"));
    True(judge.Calls[0].ContextNote.Contains("00:00–07:00"));
    var accepted = svc.AcceptNegotiationOffer("site:youtube.com");
    True(accepted.Success);
    Eq(5, accepted.DurationMinutes);
    True(svc.GetSiteDecision("youtube.com").Allowed); // grant bypasses the night lock
    clock.Now = new DateTime(2026, 12, 27, 1, 5, 0);
    var blockedAgain = svc.GetSiteDecision("youtube.com");
    False(blockedAgain.Allowed);
    Eq(DecisionCode.NightBlocked, blockedAgain.Code);
});


Test("night lock supports custom overnight windows, skips disabled rules, and sanitizes invalid settings", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 21, 58, 0));
    var svc = NewService(clock, "night-lock-custom");
    svc.UpdateConfig(c =>
    {
        c.NightLock.Enabled = true;
        c.NightLock.IncludeRuleless = false;
        c.NightLock.Start = "22:00";
        c.NightLock.End = "06:00";
    });
    EnableApp(svc, "study.exe", 0);
    EnableSite(svc, "youtube.com", "YouTube", 0);
    EnableSite(svc, "example.com", "Example", 0);
    svc.UpdateConfig(c => c.SiteRules.First(r => r.Domain == "example.com").Enabled = false);

    True(svc.GetAppDecision("study.exe").Allowed);
    clock.Now = new DateTime(2026, 12, 27, 22, 0, 0);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("study.exe").Code);
    Eq(DecisionCode.NightBlocked, svc.GetSiteDecision("youtube.com").Code);
    True(svc.GetSiteDecision("example.com").Allowed); // disabled rules are not affected

    clock.Now = new DateTime(2026, 12, 28, 5, 59, 59);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("study.exe").Code);
    Eq(DecisionCode.NightBlocked, svc.GetSiteDecision("youtube.com").Code);
    clock.Now = new DateTime(2026, 12, 28, 6, 0, 0);
    True(svc.GetAppDecision("study.exe").Allowed);
    True(svc.GetSiteDecision("youtube.com").Allowed);

    // Invalid or equal clock values fall back to the safe default 00:00–07:00 instead of silently disabling the lock.
    svc.UpdateConfig(c =>
    {
        c.NightLock.Start = "25:99";
        c.NightLock.End = "25:99";
    });
    Eq("00:00", svc.Config.NightLock.Start);
    Eq("07:00", svc.Config.NightLock.End);
    True(svc.Config.NightLock.Enabled);
    clock.Now = new DateTime(2026, 12, 28, 6, 30, 0);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("study.exe").Code);
    clock.Now = new DateTime(2026, 12, 28, 7, 0, 0);
    True(svc.GetAppDecision("study.exe").Allowed);

    svc.UpdateConfig(c => { c.NightLock.Start = "07:00"; c.NightLock.End = "07:00"; });
    Eq("00:00", svc.Config.NightLock.Start);
    Eq("07:00", svc.Config.NightLock.End);
    True(svc.Config.NightLock.Enabled);
});

Test("active unlock grants snapshot only lists grants whose expiry is still in the future", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "active-grants");
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockDurationMinutes = 15; });
    EnableApp(svc, "study.exe", 1);
    EnableSite(svc, "youtube.com", "YouTube", 0);
    for (var i = 0; i < 12; i++) svc.RecordAppTick("study.exe", 5); // tick seconds are clamped to 5; 12 ticks exhaust the 1-minute quota
    False(svc.GetAppDecision("study.exe").Allowed);

    True(svc.StartUnlock("app:study.exe").Success);
    var appUnlock = svc.CompleteUnlockWithoutAi("app:study.exe", "要查一条课程资料，十五分钟够用。");
    True(appUnlock.Success);
    True(svc.StartUnlock("site:youtube.com").Success);
    var siteUnlock = svc.CompleteUnlockWithoutAi("site:youtube.com", "看一段教学视频的结尾，十五分钟够用。");
    True(siteUnlock.Success);
    Eq(0, svc.TicketsRemaining);

    var active = svc.ActiveUnlockGrants();
    Eq(2, active.Count);
    True(active.Any(g => g.Target == "app:study.exe" && g.Until == new DateTime(2026, 12, 27, 10, 15, 0)));
    True(active.Any(g => g.Target == "site:youtube.com" && g.Until == new DateTime(2026, 12, 27, 10, 15, 0)));

    clock.Now = new DateTime(2026, 12, 27, 10, 14, 59);
    Eq(2, svc.ActiveUnlockGrants().Count);
    clock.Now = new DateTime(2026, 12, 27, 10, 15, 0);
    Eq(0, svc.ActiveUnlockGrants().Count); // at the exact expiry the grant is already gone and the rule blocks again
    var blockedAgain = svc.GetAppDecision("study.exe");
    False(blockedAgain.Allowed);
    Eq(DecisionCode.LimitReached, blockedAgain.Code);
});

Test("daily quota warning threshold fires at 80% and only below the hard limit", () =>
{
    // 10-minute limit: 7:59 (479 s) is still below 80%, 8:00 (480 s) is the first warning tick.
    False(RuleEvaluator.IsQuotaNearingLimit(0, 10));
    False(RuleEvaluator.IsQuotaNearingLimit(479, 10));
    True(RuleEvaluator.IsQuotaNearingLimit(480, 10));
    True(RuleEvaluator.IsQuotaNearingLimit(599, 10));
    False(RuleEvaluator.IsQuotaNearingLimit(600, 10)); // at 100% the normal block takes over, expected no "nearly" reminder
    False(RuleEvaluator.IsQuotaNearingLimit(601, 10)); // over-limit data does not re-trigger
    // 1-minute limit: warnings start at 48 s, not 47 s.
    False(RuleEvaluator.IsQuotaNearingLimit(47, 1));
    True(RuleEvaluator.IsQuotaNearingLimit(48, 1));
    False(RuleEvaluator.IsQuotaNearingLimit(60, 1));
    // Unlimited rules never warn; an explicit custom threshold is respected.
    False(RuleEvaluator.IsQuotaNearingLimit(5000, 0));
    False(RuleEvaluator.IsQuotaNearingLimit(500, 10, 90));
    True(RuleEvaluator.IsQuotaNearingLimit(540, 10, 90));
});

Test("negotiation request pre-check requires both a reason and a requested duration", () =>
{
    True(NegotiationRequestValidator.Validate("要查课程资料，需要 10 分钟。").Valid);
    True(NegotiationRequestValidator.Validate("I need to check a formula for my assignment. One minute is enough.").Valid);
    True(NegotiationRequestValidator.Validate("要查课程资料，大概半小时。").Valid);

    var noTime = NegotiationRequestValidator.Validate("要查课程资料");
    False(noTime.Valid);
    True(noTime.Error.Contains("时间"));

    var noReason = NegotiationRequestValidator.Validate("给我 10 分钟");
    False(noReason.Valid);
    True(noReason.Error.Contains("理由"));

    // "十分感谢" is gratitude, not a duration: only a reason is present.
    var gratitude = NegotiationRequestValidator.Validate("十分感谢，帮我查一下课程资料");
    False(gratitude.Valid);
    True(gratitude.Error.Contains("时间"));

    // A bare duration is not a reason even on a follow-up turn.
    False(NegotiationRequestValidator.Validate("那 5 分钟行吗？", new[] { "给我 10 分钟" }).Valid);
    // An earlier user turn already gave the reason, so a follow-up may only re-state the duration.
    True(NegotiationRequestValidator.Validate("那 5 分钟行吗？", new[] { "要查课程资料，先给 10 分钟行吗？" }).Valid);
    // No prior reason and none in the current message: invalid.
    False(NegotiationRequestValidator.Validate("那 5 分钟行吗？").Valid);
    // Empty message is invalid and asks for both parts.
    var empty = NegotiationRequestValidator.Validate("   ");
    False(empty.Valid);
    True(empty.Error.Contains("理由") && empty.Error.Contains("时间"));
});

Test("negotiation pre-check rejects invalid requests without calling the AI, spending a round or losing an offer", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("可以给 6 分钟。", minutes: 6));
    var svc = NewService(clock, "negotiation-precheck", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    True(svc.StartUnlock("site:youtube.com").Success);

    // Missing reason: a bare duration on the first turn is rejected locally and never reaches the AI.
    var noReason = svc.NegotiateAsync("site:youtube.com", "给我 5 分钟").GetAwaiter().GetResult();
    False(noReason.Success);
    True(noReason.Error!.Contains("理由"));
    Eq(0, noReason.Round);
    False(noReason.HasOffer);
    Eq(2, noReason.TicketsRemaining);
    Eq(0, judge.Calls.Count);

    // round 1: valid -> offer of 6 minutes, no ticket spent
    var first = svc.NegotiateAsync("site:youtube.com", "要查明天要交的报告里的资料，先给 10 分钟行吗？").GetAwaiter().GetResult();
    True(first.Success);
    True(first.HasOffer);
    Eq(6, first.OfferedMinutes);
    Eq(1, first.Round);
    Eq(1, judge.Calls.Count);
    Eq(2, svc.TicketsRemaining);

    // Missing duration: not sent to AI, round counter unchanged, existing offer kept.
    var noTime = svc.NegotiateAsync("site:youtube.com", "就再让我查一下资料").GetAwaiter().GetResult();
    False(noTime.Success);
    True(noTime.Error!.Contains("时间"));
    Eq(1, noTime.Round);
    True(noTime.HasOffer);
    Eq(6, noTime.OfferedMinutes);
    Eq("可以给 6 分钟。", noTime.AiComment);
    True(noTime.AiChecked);
    Eq(2, noTime.TicketsRemaining);
    Eq(1, judge.Calls.Count);
    Eq(2, svc.TicketsRemaining);
    Eq(0, svc.Usage.Unlocks.Count);

    // The unchanged offer can still be accepted after the invalid turns.
    var accepted = svc.AcceptNegotiationOffer("site:youtube.com");
    True(accepted.Success);
    Eq(6, accepted.DurationMinutes);
    Eq(1, accepted.TicketsRemaining);
    Eq(1, judge.Calls.Count);
});

Test("service group merges app and website usage and uses the strictest enabled limit", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "service-group");
    EnableApp(svc, "bilibili.exe", 10);
    EnableSite(svc, "bilibili.com", "哔哩哔哩", 3);
    svc.UpdateConfig(c =>
    {
        foreach (var r in c.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "bilibili.exe")) { r.ServiceGroup = " bilibili "; r.DisplayName = "哔哩哔哩"; }
        foreach (var r in c.SiteRules.Where(r => RuleEvaluator.NormalizeDomain(r.Domain) == "bilibili.com")) r.ServiceGroup = "BiliBili";
    });
    for (var i = 0; i < 6; i++) svc.HeartbeatSite("bilibili.com", 5); // 30 s website
    for (var i = 0; i < 3; i++) svc.RecordAppTick("bilibili.exe", 5); // 15 s desktop client

    var cfg = svc.Config;
    var usage = svc.Usage;
    Eq("bilibili", cfg.AppRules.Single(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "bilibili.exe").ServiceGroup); // trimmed on save
    Eq("group:bilibili", RuleEvaluator.GrantKey(cfg, "site:bilibili.com"));
    Eq("group:bilibili", RuleEvaluator.GrantKey(cfg, "app:bilibili.exe"));
    Eq(45, RuleEvaluator.GetCombinedUsedSeconds(cfg, usage, "app:bilibili.exe"));
    Eq(45, RuleEvaluator.GetCombinedUsedSeconds(cfg, usage, "site:bilibili.com"));
    Eq(3, RuleEvaluator.GetEffectiveLimitMinutes(cfg, "app:bilibili.exe")); // strictest: site 3 min < app 10 min
    Eq(3, RuleEvaluator.GetEffectiveLimitMinutes(cfg, "site:bilibili.com"));

    var app = RuleEvaluator.EvaluateApp(cfg, usage, "bilibili.exe", clock.Now);
    var site = RuleEvaluator.EvaluateSite(cfg, usage, "www.bilibili.com", clock.Now);
    Eq(45, app.UsedSeconds);
    Eq(45, site.UsedSeconds);
    Eq(180, app.LimitSeconds);
    Eq(180, site.LimitSeconds);
    True(app.Allowed && site.Allowed);

    svc.UpdateConfig(c => c.ServiceCategories["group:bilibili"] = "娱乐");
    var row = RuleEvaluator.BuildServiceUsage(svc.Config, svc.Usage).Single(r => r.ServiceId == "group:bilibili");
    Eq(45, row.UsedSeconds);
    Eq(3, row.LimitMinutes);
    Eq("哔哩哔哩", row.Name);
    Eq("应用 + 网站", row.KindLabel);
    Eq("bilibili", row.GroupKey);
    Eq("娱乐", row.Category);
    True(row.HasAppRule && row.HasSiteRule && row.Enabled);

    // A disabled member's limit does not tighten the group; unlimited members alone mean unlimited.
    svc.UpdateConfig(c =>
    {
        foreach (var r in c.SiteRules.Where(r => RuleEvaluator.NormalizeDomain(r.Domain) == "bilibili.com")) r.Enabled = false;
        foreach (var r in c.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "bilibili.exe")) r.DailyLimitMinutes = 0;
    });
    Eq(0, RuleEvaluator.GetEffectiveLimitMinutes(svc.Config, "site:bilibili.com"));
    Eq(0, RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "bilibili.exe", clock.Now).LimitSeconds);

    // Clearing the group restores independent accounting and limits.
    svc.UpdateConfig(c =>
    {
        foreach (var r in c.AppRules)
        {
            r.ServiceGroup = "";
            if (RuleEvaluator.NormalizeProcessName(r.ProcessName) == "bilibili.exe") r.DailyLimitMinutes = 10;
        }
        foreach (var r in c.SiteRules)
        {
            r.ServiceGroup = "";
            if (RuleEvaluator.NormalizeDomain(r.Domain) == "bilibili.com") { r.Enabled = true; r.DailyLimitMinutes = 3; }
        }
    });
    var independentApp = RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "bilibili.exe", clock.Now);
    var independentSite = RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "bilibili.com", clock.Now);
    Eq(15, independentApp.UsedSeconds);
    Eq(600, independentApp.LimitSeconds);
    Eq(30, independentSite.UsedSeconds);
    Eq(180, independentSite.LimitSeconds);
    var independent = RuleEvaluator.BuildServiceUsage(svc.Config, svc.Usage);
    True(independent.Any(r => r.ServiceId == "app:bilibili.exe" && r.UsedSeconds == 15));
    True(independent.Any(r => r.ServiceId == "site:bilibili.com" && r.UsedSeconds == 30));
    False(independent.Any(r => r.ServiceId == "group:bilibili"));
});

Test("unlocking one member of a service group lifts the whole group and the shared grant expires together", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "service-group-unlock");
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 2; c.UnlockDurationMinutes = 10; });
    EnableApp(svc, "bilibili.exe", 1);
    EnableSite(svc, "bilibili.com", "哔哩哔哩", 1);
    svc.UpdateConfig(c =>
    {
        foreach (var r in c.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "bilibili.exe")) { r.ServiceGroup = "bilibili"; r.DisplayName = "哔哩哔哩"; }
        foreach (var r in c.SiteRules.Where(r => RuleEvaluator.NormalizeDomain(r.Domain) == "bilibili.com")) r.ServiceGroup = "bilibili";
    });
    for (var i = 0; i < 12; i++) svc.RecordAppTick("bilibili.exe", 5); // 60 s exhausts the shared 1-minute quota
    False(svc.GetAppDecision("bilibili.exe").Allowed);
    False(svc.GetSiteDecision("bilibili.com").Allowed);
    Eq(DecisionCode.LimitReached, svc.GetSiteDecision("bilibili.com").Code);

    True(svc.StartUnlock("app:bilibili.exe").Success);
    var unlocked = svc.CompleteUnlockWithoutAi("app:bilibili.exe", "要查一段课程视频里的答案，5 分钟够用。");
    True(unlocked.Success);
    var siteDuring = svc.GetSiteDecision("bilibili.com");
    True(siteDuring.Allowed);
    True(siteDuring.ActiveUnlock);
    Eq(60, siteDuring.UsedSeconds);
    True(svc.GetAppDecision("bilibili.exe").Allowed);
    Eq(1, svc.Usage.UnlockGrants.Count);
    True(svc.Usage.UnlockGrants.ContainsKey("group:bilibili"));
    var active = svc.ActiveUnlockGrants();
    Eq(1, active.Count);
    Eq("group:bilibili", active[0].Target);
    Eq("哔哩哔哩", RuleEvaluator.ServiceNameForGrant(svc.Config, active[0].Target));
    Eq(clock.Now.AddMinutes(10), active[0].Until);

    clock.Now = clock.Now.AddMinutes(10);
    False(svc.GetSiteDecision("bilibili.com").Allowed);
    False(svc.GetAppDecision("bilibili.exe").Allowed);
    Eq(0, svc.ActiveUnlockGrants().Count);
});

Test("daily usage report includes unregulated apps and sites, and sanitizes categories and groups", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "usage-report");
    svc.UpdateConfig(c =>
    {
        c.UsageCategories = new List<string> { " 学习 ", "工作", "学习", "", "娱乐", "  " };
        c.ServiceCategories = new Dictionary<string, string>
        {
            ["app:study.exe"] = " 学习 ",
            ["group:study"] = "学习",
            ["app:blank.exe"] = "   ",
            [" site:example.com "] = "娱乐",
        };
    });
    EnableApp(svc, "study.exe", 30);
    svc.UpdateConfig(c =>
    {
        foreach (var r in c.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "study.exe")) r.ServiceGroup = "  Study  ";
    });
    var cfg = svc.Config;
    var studyRule = cfg.AppRules.Single(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "study.exe");
    Eq(3, cfg.UsageCategories.Count); // trimmed + de-duplicated, defaults not needed
    Eq("学习", cfg.UsageCategories[0]);
    Eq(3, cfg.ServiceCategories.Count); // blank mapping removed, key trimmed
    True(cfg.ServiceCategories.ContainsKey("site:example.com"));
    Eq("Study", studyRule.ServiceGroup);
    Eq("group:study", RuleEvaluator.ServiceId(cfg, "app:study.exe"));

    svc.Usage.AppSeconds["notepad.exe"] = 12;
    svc.Usage.AppSeconds["anchor.exe"] = 99;
    svc.Usage.SiteSeconds["example.com"] = 20;
    svc.Usage.SiteSeconds["forum.example.com"] = 15;
    var rows = RuleEvaluator.BuildServiceUsage(svc.Config, svc.Usage);

    var notepad = rows.Single(r => r.ServiceId == "app:notepad.exe");
    Eq(12, notepad.UsedSeconds);
    False(notepad.HasAppRule || notepad.HasSiteRule);
    Eq(0, notepad.LimitMinutes);
    Eq("", notepad.Category);
    False(rows.Any(r => r.ServiceId == "app:anchor.exe")); // Anchor's own time is never reported

    var forum = rows.Single(r => r.ServiceId == "site:forum.example.com");
    Eq(15, forum.UsedSeconds);
    False(forum.HasSiteRule);
    Eq("网站", forum.KindLabel);

    var example = rows.Single(r => r.ServiceId == "site:example.com");
    Eq(20, example.UsedSeconds);
    Eq("娱乐", example.Category);
    False(example.HasSiteRule);

    var study = rows.Single(r => r.ServiceId == "group:study");
    True(study.HasAppRule && study.Enabled);
    Eq(30, study.LimitMinutes);
    Eq("学习", study.Category);

    // Blank category list falls back to the built-in defaults.
    svc.UpdateConfig(c => c.UsageCategories = new List<string> { " ", "" });
    True(svc.Config.UsageCategories.SequenceEqual(new[] { "学习", "工作", "娱乐", "社交", "游戏", "其他" }));
});

Test("final three-minute quota reminder boundary", () =>
{
    // 30-minute limit: remaining 3:01 (used 26:59) is too early; remaining 3:00 (used 27:00) is due.
    False(RuleEvaluator.IsQuotaFinalStretch(1619, 30));
    True(RuleEvaluator.IsQuotaFinalStretch(1620, 30));
    True(RuleEvaluator.IsQuotaFinalStretch(1799, 30));
    // At/over 100% the normal block takes over and no "final stretch" reminder is due.
    False(RuleEvaluator.IsQuotaFinalStretch(1800, 30));
    False(RuleEvaluator.IsQuotaFinalStretch(1801, 30));
    // Very short quotas (under 3 minutes) become due as soon as any time is used, but never at zero.
    False(RuleEvaluator.IsQuotaFinalStretch(0, 1));
    True(RuleEvaluator.IsQuotaFinalStretch(5, 1));
    True(RuleEvaluator.IsQuotaFinalStretch(5, 3));
    // Unlimited or invalid input never fires.
    False(RuleEvaluator.IsQuotaFinalStretch(300, 0));
    False(RuleEvaluator.IsQuotaFinalStretch(-5, 30));
});

Test("category total limit blocks every assigned app and site, including apps with no rule", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "category-quota");
    EnableApp(svc, "game1.exe", 0);
    EnableApp(svc, "game2.exe", 0);
    EnableApp(svc, "study.exe", 0);
    EnableSite(svc, "game3.com", "游戏站", 0);
    svc.UpdateConfig(c =>
    {
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app:game1.exe"] = "游戏",
            ["app:game2.exe"] = "游戏",
            ["site:game3.com"] = "游戏",
            ["app:gamefree.exe"] = "游戏", // no rule at all, only a category
            ["app:study.exe"] = "学习",
        };
        c.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["游戏"] = 5 };
    });
    for (var i = 0; i < 20; i++) svc.RecordAppTick("game1.exe", 5); // 100 s
    for (var i = 0; i < 4; i++) svc.RecordAppTick("game2.exe", 5); // 20 s
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("game3.com", 5); // 60 s
    for (var i = 0; i < 10; i++) svc.RecordAppTick("study.exe", 5); // 50 s in another category
    svc.Usage.AppSeconds["gamefree.exe"] = 120; // 300 s total in 游戏 = the 5-minute category limit
    svc.Usage.AppSeconds["notepad.exe"] = 7; // uncategorized usage

    var g1 = svc.GetAppDecision("game1.exe");
    False(g1.Allowed);
    Eq(DecisionCode.CategoryLimitReached, g1.Code);
    Eq("游戏", g1.RuleName);
    Eq(300, g1.UsedSeconds);
    Eq(300, g1.LimitSeconds);
    True(g1.Message.Contains("分类"));

    var free = svc.GetAppDecision("gamefree.exe");
    False(free.Allowed);
    Eq(DecisionCode.CategoryLimitReached, free.Code);
    Eq("app:gamefree.exe", free.Target);
    Eq("游戏", free.RuleName);

    var g2 = svc.GetAppDecision("game2.exe");
    False(g2.Allowed);
    Eq(DecisionCode.CategoryLimitReached, g2.Code);

    var g3 = svc.GetSiteDecision("game3.com");
    False(g3.Allowed);
    Eq(DecisionCode.CategoryLimitReached, g3.Code);
    Eq("site:game3.com", g3.Target);

    True(svc.GetAppDecision("study.exe").Allowed); // its own category has no total limit
    True(svc.GetAppDecision("notepad.exe").Allowed); // uncategorized stays unrestricted
    Eq("", RuleEvaluator.GetCategoryForService(svc.Config, "app:notepad.exe"));
    Eq("游戏", RuleEvaluator.GetCategoryForService(svc.Config, "site:game3.com"));

    var categories = RuleEvaluator.BuildCategoryUsage(svc.Config, svc.Usage);
    var game = categories.Single(c => c.Name == "游戏");
    Eq(300, game.UsedSeconds);
    Eq(5, game.LimitMinutes);
    var study = categories.Single(c => c.Name == "学习");
    Eq(50, study.UsedSeconds);
    Eq(0, study.LimitMinutes);
    var uncategorized = categories.Single(c => c.Name == "未分类");
    True(uncategorized.UsedSeconds > 0);
    Eq(0, uncategorized.LimitMinutes);

    // Disabling the service's own rule does not exempt it from its category's shared total limit.
    svc.UpdateConfig(c =>
    {
        foreach (var r in c.AppRules.Where(r => RuleEvaluator.NormalizeProcessName(r.ProcessName) == "game1.exe")) r.Enabled = false;
    });
    var disabledOwn = svc.GetAppDecision("game1.exe");
    False(disabledOwn.Allowed);
    Eq(DecisionCode.CategoryLimitReached, disabledOwn.Code);

    // Raising the category limit above the total lets every member through again.
    svc.UpdateConfig(c => c.CategoryLimits["游戏"] = 6);
    True(svc.GetAppDecision("game1.exe").Allowed);
    True(svc.GetAppDecision("game2.exe").Allowed);
    True(svc.GetAppDecision("gamefree.exe").Allowed);
    True(svc.GetSiteDecision("game3.com").Allowed);

    // Category limit sanitizing: trim names, clamp 1..1440, drop zero/negative/未分类 entries.
    svc.UpdateConfig(c =>
    {
        c.CategoryLimits = new Dictionary<string, int>
        {
            [" 娱乐 "] = 2000, ["零"] = 0, ["负"] = -5, ["未分类"] = 10,
        };
    });
    Eq(1440, svc.Config.CategoryLimits["娱乐"]);
    Eq(1, svc.Config.CategoryLimits.Count);
    Eq(0, RuleEvaluator.GetCategoryLimitMinutes(svc.Config, "未分类"));
});

Test("category limit: unlocking one service only releases that service and works for apps without rules", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "category-unlock");
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 2; c.UnlockDurationMinutes = 10; });
    EnableApp(svc, "game1.exe", 0);
    svc.UpdateConfig(c =>
    {
        c.ServiceCategories["app:game1.exe"] = "游戏";
        c.ServiceCategories["app:gamefree.exe"] = "游戏";
        c.CategoryLimits["游戏"] = 1;
    });
    for (var i = 0; i < 6; i++) svc.RecordAppTick("game1.exe", 5); // 30 s
    svc.Usage.AppSeconds["gamefree.exe"] = 30; // 60 s total = the 1-minute category limit
    False(svc.GetAppDecision("game1.exe").Allowed);
    Eq(DecisionCode.CategoryLimitReached, svc.GetAppDecision("gamefree.exe").Code);

    var start = svc.StartUnlock("app:gamefree.exe");
    True(start.Success);
    var done = svc.CompleteUnlockWithoutAi("app:gamefree.exe", "要查一段教程里的答案，五分钟够用。");
    True(done.Success);
    Eq("app:gamefree.exe", done.Target);

    var freeDuring = svc.GetAppDecision("gamefree.exe");
    True(freeDuring.Allowed);
    True(freeDuring.ActiveUnlock);
    Eq(clock.Now.AddMinutes(10), freeDuring.UnlockUntil!.Value);
    // The grant is per requested service: the rest of the category remains blocked.
    var otherDuring = svc.GetAppDecision("game1.exe");
    False(otherDuring.Allowed);
    Eq(DecisionCode.CategoryLimitReached, otherDuring.Code);
    Eq(1, svc.TicketsRemaining);
    var active = svc.ActiveUnlockGrants();
    Eq(1, active.Count);
    Eq("app:gamefree.exe", active[0].Target);

    clock.Now = clock.Now.AddMinutes(10);
    Eq(DecisionCode.CategoryLimitReached, svc.GetAppDecision("gamefree.exe").Code);
    Eq(0, svc.ActiveUnlockGrants().Count);
});

Test("AI negotiation for a category-blocked service receives the shared category quota context", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("只给 5 分钟。", minutes: 5));
    var svc = NewService(clock, "category-ai", judge);
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableAi(svc);
    svc.UpdateConfig(c =>
    {
        c.ServiceCategories["app:gamefree.exe"] = "游戏";
        c.CategoryLimits["游戏"] = 1;
    });
    for (var i = 0; i < 12; i++) svc.RecordAppTick("gamefree.exe", 5); // 60 s = limit
    Eq(DecisionCode.CategoryLimitReached, svc.GetAppDecision("gamefree.exe").Code);
    True(svc.StartUnlock("app:gamefree.exe").Success);

    var reply = svc.NegotiateAsync("app:gamefree.exe", "要查课程作业里的一个公式，大概 5 分钟。").GetAwaiter().GetResult();
    True(reply.Success);
    True(reply.HasOffer);
    Eq(1, judge.Calls.Count);
    var call = judge.Calls[0];
    True(call.ContextNote.Contains("「游戏」分类"));
    True(call.ContextNote.Contains("分类每日总限额"));
    True(call.ContextNote.Contains("当前拦截来自分类总限额"));
    Eq("应用", call.TargetKind);
    Eq("游戏", call.TargetName);
    Eq(1, call.LimitMinutes); // the category quota, not the app's own (unlimited) rule, is the binding limit
    Eq(60, call.UsedSeconds);

    var accepted = svc.AcceptNegotiationOffer("app:gamefree.exe");
    True(accepted.Success);
    Eq(5, accepted.DurationMinutes);
    var during = svc.GetAppDecision("gamefree.exe");
    True(during.Allowed);
    True(during.ActiveUnlock);
    clock.Now = clock.Now.AddMinutes(5);
    Eq(DecisionCode.CategoryLimitReached, svc.GetAppDecision("gamefree.exe").Code);
});

Test("history usage reader returns isolated daily snapshots from today and past usage files", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var root = NewRoot("history-reader");
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    EnableApp(svc, "study.exe", 0);
    for (var i = 0; i < 3; i++) svc.RecordAppTick("study.exe", 5); // 15 s
    for (var i = 0; i < 2; i++) svc.HeartbeatSite("youtube.com", 5); // 10 s (raw bucket, no rule needed for history)
    svc.Usage.BlocksToday = 2;
    svc.Usage.Unlocks.Add(new UnlockRecord
    {
        At = clock.Now, Target = "app:study.exe", TargetName = "study.exe",
        Reason = "查一段资料，5 分钟", DurationMinutes = 5,
    });
    // Persist like the real app does after an unlock/block event, so the day file holds these fields at rollover.
    store.SaveUsage(svc.Usage);

    var today = svc.GetUsageForDate(clock.Now);
    True(today is not null);
    Eq("2026-12-27", today!.Date);
    Eq(15, today.AppSeconds["study.exe"]);
    Eq(10, today.SiteSeconds["youtube.com"]);
    Eq(2, today.BlocksToday);
    Eq(1, today.Unlocks.Count);
    Eq("查一段资料，5 分钟", today.Unlocks[0].Reason);

    // The returned snapshot is a deep copy: changing it must never touch the live service data.
    today.AppSeconds["study.exe"] = 999;
    today.Unlocks[0].Reason = "changed";
    Eq(15, svc.Usage.AppSeconds["study.exe"]);
    Eq("查一段资料，5 分钟", svc.Usage.Unlocks[0].Reason);

    // Missing past days and future dates are null, not empty placeholder records.
    True(svc.GetUsageForDate(new DateTime(2026, 12, 26)) is null);
    True(svc.GetUsageForDate(new DateTime(2026, 12, 28)) is null);

    // Crossing midnight rolls the live data into yesterday's file; the history reader finds it unchanged.
    clock.Now = new DateTime(2026, 12, 28, 9, 0, 0);
    for (var i = 0; i < 5; i++) svc.RecordAppTick("study.exe", 5); // 25 s on the new day
    var yesterday = svc.GetUsageForDate(new DateTime(2026, 12, 27, 23, 59, 59));
    True(yesterday is not null);
    Eq("2026-12-27", yesterday!.Date);
    Eq(15, yesterday.AppSeconds["study.exe"]);
    Eq(10, yesterday.SiteSeconds["youtube.com"]);
    Eq(1, yesterday.Unlocks.Count);
    Eq(2, yesterday.BlocksToday);
    var current = svc.GetUsageForDate(clock.Now);
    True(current is not null);
    Eq("2026-12-28", current!.Date);
    Eq(25, current.AppSeconds["study.exe"]);
    Eq(0, current.SiteSeconds.Count);
});

Test("category rename migrates service assignments and daily limits", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.UsageCategories = new List<string> { "学习", "工作", "娱乐" };
    cfg.ServiceCategories = new Dictionary<string, string>
    {
        ["app:a.exe"] = "娱乐", ["site:a.com"] = "娱乐", ["app:b.exe"] = "工作",
    };
    cfg.CategoryLimits = new Dictionary<string, int> { ["娱乐"] = 60, ["工作"] = 30 };
    cfg.NightLock.ScopeCategories = new List<string> { "娱乐", "工作" };
    Eq(2, RuleEvaluator.CountCategoryServices(cfg, "娱乐"));

    True(RuleEvaluator.TryRenameCategory(cfg, " 娱乐 ", " 休闲 ", out var error));
    Eq("", error);
    Eq("休闲", cfg.ServiceCategories["app:a.exe"]);
    Eq("休闲", cfg.ServiceCategories["site:a.com"]);
    Eq("工作", cfg.ServiceCategories["app:b.exe"]);
    Eq(2, cfg.UsageCategories.IndexOf("休闲")); // list position is preserved
    False(cfg.UsageCategories.Contains("娱乐"));
    Eq(2, RuleEvaluator.CountCategoryServices(cfg, "休闲"));
    Eq(60, RuleEvaluator.GetCategoryLimitMinutes(cfg, "休闲"));
    Eq(0, RuleEvaluator.GetCategoryLimitMinutes(cfg, "娱乐"));
    Eq(30, RuleEvaluator.GetCategoryLimitMinutes(cfg, "工作"));
    False(cfg.CategoryLimits.Keys.Any(k => k == "娱乐"));
    True(cfg.NightLock.ScopeCategories.SequenceEqual(new[] { "休闲", "工作" }));

    // Every validation failure leaves the config untouched.
    False(RuleEvaluator.TryRenameCategory(cfg, "休闲", "  ", out error));
    True(error.Contains("不能为空"));
    False(RuleEvaluator.TryRenameCategory(cfg, "休闲", "未分类", out error));
    True(error.Contains("未分类"));
    False(RuleEvaluator.TryRenameCategory(cfg, "休闲", "工作", out error));
    True(error.Contains("已经有"));
    False(RuleEvaluator.TryRenameCategory(cfg, "休闲", "休闲", out error));
    True(error.Contains("一样"));
    False(RuleEvaluator.TryRenameCategory(cfg, "不存在", "新名", out error));
    True(error.Contains("找不到"));
    False(RuleEvaluator.TryRenameCategory(cfg, "休闲", new string('长', 31), out error));
    True(error.Contains("30"));
    Eq("休闲", cfg.ServiceCategories["app:a.exe"]);
    Eq(60, RuleEvaluator.GetCategoryLimitMinutes(cfg, "休闲"));
    True(cfg.UsageCategories.SequenceEqual(new[] { "学习", "工作", "休闲" }));

    RuleEvaluator.SanitizeServiceConfig(cfg);
    Eq(2, RuleEvaluator.CountCategoryServices(cfg, "休闲"));
    Eq(60, RuleEvaluator.GetCategoryLimitMinutes(cfg, "休闲"));
});

Test("category delete moves assigned services to unclassified and protects the last category", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.UsageCategories = new List<string> { "学习", "娱乐", "最后一个" };
    cfg.ServiceCategories = new Dictionary<string, string>
    {
        ["app:a.exe"] = "娱乐", ["site:a.com"] = "娱乐", ["app:b.exe"] = "学习",
    };
    cfg.CategoryLimits = new Dictionary<string, int> { ["娱乐"] = 60, ["学习"] = 30 };
    cfg.NightLock.ScopeCategories = new List<string> { "娱乐", "学习" };

    True(RuleEvaluator.TryDeleteCategory(cfg, "娱乐", out var affected, out var error));
    Eq("", error);
    Eq(2, affected);
    Eq(0, RuleEvaluator.CountCategoryServices(cfg, "娱乐"));
    Eq(0, RuleEvaluator.GetCategoryLimitMinutes(cfg, "娱乐"));
    False(cfg.ServiceCategories.ContainsKey("app:a.exe"));
    False(cfg.ServiceCategories.ContainsKey("site:a.com"));
    Eq("学习", cfg.ServiceCategories["app:b.exe"]);
    Eq(30, RuleEvaluator.GetCategoryLimitMinutes(cfg, "学习"));
    True(cfg.UsageCategories.SequenceEqual(new[] { "学习", "最后一个" }));
    True(cfg.NightLock.ScopeCategories.SequenceEqual(new[] { "学习" }));

    False(RuleEvaluator.TryDeleteCategory(cfg, "不存在", out affected, out error));
    True(error.Contains("找不到"));
    False(RuleEvaluator.TryDeleteCategory(cfg, "未分类", out affected, out error));
    True(error.Contains("不能删除"));

    // The last category in the list is protected; the config stays unchanged.
    cfg.UsageCategories = new List<string> { "最后一个" };
    False(RuleEvaluator.TryDeleteCategory(cfg, "最后一个", out affected, out error));
    True(error.Contains("至少"));
    Eq(1, cfg.UsageCategories.Count);
    Eq("最后一个", cfg.UsageCategories[0]);

    RuleEvaluator.SanitizeServiceConfig(cfg);
    Eq(1, cfg.ServiceCategories.Count); // only app:b.exe -> 学习 remains; rules are untouched
    Eq("学习", cfg.ServiceCategories["app:b.exe"]);
});

Test("unlock history reader merges today's live records with saved usage days", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var root = NewRoot("unlock-history");
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    static UnlockRecord Rec(DateTime at, string target, string name, string reason, int minutes = 5) => new()
    {
        At = at, Target = target, TargetName = name, Reason = reason, DurationMinutes = minutes,
    };

    store.SaveUsage(new DailyUsage
    {
        Date = "2026-12-20",
        Unlocks = { Rec(new DateTime(2026, 12, 20, 9, 0, 0), "app:notepad.exe", "notepad.exe", "older") },
    });
    store.SaveUsage(new DailyUsage
    {
        Date = "2026-12-25",
        Unlocks = { Rec(new DateTime(2026, 12, 25, 21, 10, 0), "site:youtube.com", "YouTube", "看课程", 10) },
    });
    store.SaveUsage(new DailyUsage
    {
        Date = "2026-12-26",
        Unlocks =
        {
            Rec(new DateTime(2026, 12, 26, 8, 30, 0), "app:steam.exe", "Steam", "午休", 5),
            Rec(new DateTime(2026, 12, 26, 19, 45, 0), "group:bilibili", "哔哩哔哩", "查资料", 15),
        },
    });
    svc.Usage.Unlocks.Add(Rec(new DateTime(2026, 12, 27, 9, 20, 0), "site:youtube.com", "YouTube", "看教程", 10));

    var week = svc.GetUnlockRecords(new DateTime(2026, 12, 21), new DateTime(2026, 12, 27));
    Eq(4, week.Count);
    Eq(new DateTime(2026, 12, 27, 9, 20, 0), week[0].At); // newest first
    Eq(new DateTime(2026, 12, 25, 21, 10, 0), week[^1].At);
    Eq("查资料", week[1].Reason);
    Eq(10, week[0].DurationMinutes);

    // Inclusive boundaries, missing days, future dates and ranges that end in the future.
    Eq(2, svc.GetUnlockRecords(new DateTime(2026, 12, 26), new DateTime(2026, 12, 26)).Count);
    Eq(0, svc.GetUnlockRecords(new DateTime(2026, 12, 22), new DateTime(2026, 12, 24)).Count);
    Eq(0, svc.GetUnlockRecords(new DateTime(2026, 12, 28), new DateTime(2026, 12, 30)).Count);
    Eq(4, svc.GetUnlockRecords(new DateTime(2026, 12, 21), new DateTime(2026, 12, 30)).Count);
    Eq(0, svc.GetUnlockRecords(new DateTime(2026, 12, 27), new DateTime(2026, 12, 26)).Count);

    // All history also picks up older files, and only real usage-YYYY-MM-DD.json files count.
    File.WriteAllText(Path.Combine(store.Paths.UsageDir, "usage-2026-12-23.corrupt-101010.json"), "{}");
    Eq(5, svc.GetAllUnlockRecords().Count);
    Eq(5, svc.GetUnlockRecords(new DateTime(2026, 12, 1), new DateTime(2026, 12, 27)).Count);
    Eq("older", svc.GetAllUnlockRecords()[^1].Reason);

    // Persist like the real app does, then cross midnight: yesterday stays readable and today starts empty.
    store.SaveUsage(svc.Usage);
    True(store.ListUsageDates().SequenceEqual(new[]
    {
        new DateTime(2026, 12, 20), new DateTime(2026, 12, 25), new DateTime(2026, 12, 26), new DateTime(2026, 12, 27),
    }));
    clock.Now = new DateTime(2026, 12, 28, 0, 5, 0);
    var yesterday = svc.GetUnlockRecords(new DateTime(2026, 12, 27), new DateTime(2026, 12, 27));
    Eq(1, yesterday.Count);
    Eq("看教程", yesterday[0].Reason);
    Eq(0, svc.GetUnlockRecords(new DateTime(2026, 12, 28), new DateTime(2026, 12, 28)).Count);
    Eq(5, svc.GetAllUnlockRecords().Count);
});

Test("unlock log filter searches object, reason and AI comment with kind filters", () =>
{
    var records = new List<UnlockRecord>
    {
        new() { Target = "app:steam.exe", TargetName = "Steam", Reason = "查一下攻略资料", AiComment = "理由具体", DurationMinutes = 5 },
        new() { Target = "site:youtube.com", TargetName = "YouTube", Reason = "看课程视频", AiComment = "学习资料", DurationMinutes = 10 },
        new() { Target = "group:bilibili", TargetName = "哔哩哔哩", Reason = "写作业需要 BGM", AiComment = "", DurationMinutes = 15 },
        new() { Target = "custom:other", TargetName = "其他对象", Reason = "Steam 相关的说明", DurationMinutes = 1 },
    };

    Eq("app", UnlockLog.KindOf(records[0]));
    Eq("site", UnlockLog.KindOf(records[1]));
    Eq("group", UnlockLog.KindOf(records[2]));
    Eq("other", UnlockLog.KindOf(records[3]));
    Eq("应用", UnlockLog.KindLabel(records[0]));
    Eq("网站", UnlockLog.KindLabel(records[1]));
    Eq("服务组", UnlockLog.KindLabel(records[2]));
    Eq("其他", UnlockLog.KindLabel(records[3]));

    Eq(4, UnlockLog.Filter(records, "", "all").Count);
    Eq(4, UnlockLog.Filter(records, null, null).Count);
    Eq(2, UnlockLog.Filter(records, "资料", "all").Count); // reason (Steam) + AI comment (YouTube)
    Eq(1, UnlockLog.Filter(records, "资料 youtube", "all").Count); // every term must match
    Eq(2, UnlockLog.Filter(records, "STEAM", "all").Count); // case-insensitive: name/id + reason
    Eq(1, UnlockLog.Filter(records, "steam 攻略", "all").Count);
    Eq(1, UnlockLog.Filter(records, "资料", "site").Count);
    Eq(0, UnlockLog.Filter(records, "课程", "app").Count);
    Eq(1, UnlockLog.Filter(records, "", "app").Count);
    Eq(1, UnlockLog.Filter(records, "", "group").Count);
    Eq(1, UnlockLog.Filter(records, "", "other").Count);
    Eq(0, UnlockLog.Filter(records, "不存在的词", "all").Count);
    Eq("site:youtube.com", UnlockLog.Filter(records, "资料", "site")[0].Target);
});

Test("unlock CSV escapes fields, neutralises formulas and reports the AI verdict", () =>
{
    var records = new List<UnlockRecord>
    {
        new()
        {
            At = new DateTime(2026, 12, 27, 9, 5, 6), Target = "app:steam.exe", TargetName = "Steam",
            Reason = "查资料, \"十分钟\"", AiChecked = true, AiApproved = true, AiComment = "理由具体\n同意",
            AiModel = "deepseek-chat", DurationMinutes = 10,
        },
        new()
        {
            At = new DateTime(2026, 12, 26, 23, 59, 59), Target = "site:youtube.com", TargetName = "YouTube",
            Reason = "=1+1 看看", AiChecked = true, AiApproved = false, AiComment = "", AiModel = "", DurationMinutes = 5,
        },
        new()
        {
            At = new DateTime(2026, 12, 25, 8, 0, 0), Target = "group:bilibili", TargetName = "哔哩哔哩",
            Reason = "+请-允许@我", AiChecked = false, AiApproved = false, DurationMinutes = 0,
        },
    };

    var csv = UnlockLog.BuildCsv(records);
    True(csv.StartsWith("时间,对象,服务标识,类型,时长(分钟),解锁理由,AI审核,AI评语,AI模型\r\n"));
    True(csv.EndsWith("\r\n"));
    Eq(4, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // header + 3 records
    True(csv.Contains("2026-12-27 09:05:06,Steam,app:steam.exe,应用,10,\"查资料, \"\"十分钟\"\"\",通过,\"理由具体\n同意\",deepseek-chat\r\n"));
    True(csv.Contains("2026-12-26 23:59:59,YouTube,site:youtube.com,网站,5,'=1+1 看看,未通过,,\r\n"));
    True(csv.Contains("2026-12-25 08:00:00,哔哩哔哩,group:bilibili,服务组,0,'+请-允许@我,,,\r\n"));
    Eq("时间,对象,服务标识,类型,时长(分钟),解锁理由,AI审核,AI评语,AI模型\r\n", UnlockLog.BuildCsv(Array.Empty<UnlockRecord>()));
});

Test("update version comparison and release parsing select the installer and digest", () =>
{
    True(UpdateChecker.IsNewerVersion("0.7.0", "v0.8.0"));
    True(UpdateChecker.IsNewerVersion("0.9.0", "0.10.0"));
    True(UpdateChecker.IsNewerVersion("0.7.0", "v0.8.0-beta.1"));
    False(UpdateChecker.IsNewerVersion("0.8.0", "v0.8.0"));
    False(UpdateChecker.IsNewerVersion("0.8.0", "v0.7.9"));
    False(UpdateChecker.IsNewerVersion("not-a-version", "v0.8.0"));
    Eq("0.8.0", UpdateChecker.NormalizeVersion(" v0.8.0+abc "));

    var digest = new string('a', 64);
    var json = JsonSerializer.Serialize(new
    {
        tag_name = "v0.8.0",
        name = "锚点 Anchor v0.8.0",
        html_url = "https://github.com/gzb1008/anchor/releases/tag/v0.8.0",
        published_at = "2027-01-01T00:00:00Z",
        body = "更新说明",
        assets = new object[]
        {
            new { name = "Anchor-Extension-0.8.0.zip", browser_download_url = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Extension-0.8.0.zip", size = 30000L, digest = "sha256:bbbb" },
            new { name = "Anchor-Setup-0.8.0.exe", browser_download_url = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Setup-0.8.0.exe", size = 55000000L, digest = "sha256:" + digest },
            new { name = "SHA256SUMS.txt", browser_download_url = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/SHA256SUMS.txt", size = 400L, digest = "" },
        },
    });
    var info = UpdateChecker.ParseLatestRelease(json, "0.7.0");
    Eq("0.7.0", info.CurrentVersion);
    Eq("0.8.0", info.LatestVersion);
    True(info.HasUpdate);
    Eq("锚点 Anchor v0.8.0", info.ReleaseName);
    Eq("https://github.com/gzb1008/anchor/releases/tag/v0.8.0", info.ReleaseUrl);
    Eq("更新说明", info.Notes);
    Eq("Anchor-Setup-0.8.0.exe", info.Installer?.Name);
    Eq(digest, UpdateChecker.DigestHex(info.Installer?.Digest));
    Eq("sha256:" + digest, info.Installer?.Digest);
    Eq("SHA256SUMS.txt", info.ChecksumsAsset?.Name);
    False(UpdateChecker.ParseLatestRelease(json, "0.8.0").HasUpdate);
    False(UpdateChecker.ParseLatestRelease(json, "0.9.0").HasUpdate);

    var noInstaller = JsonSerializer.Serialize(new
    {
        tag_name = "v0.9.0",
        assets = new[] { new { name = "Anchor-Extension-0.9.0.zip", browser_download_url = "https://github.com/gzb1008/anchor/releases/download/v0.9.0/Anchor-Extension-0.9.0.zip" } },
    });
    var noExe = UpdateChecker.ParseLatestRelease(noInstaller, "0.8.0");
    True(noExe.HasUpdate);
    True(noExe.Installer is null);
    var badUrl = JsonSerializer.Serialize(new { tag_name = "v0.9.0", html_url = "https://evil.example/release" });
    Eq(UpdateChecker.ReleasesPageUrl, UpdateChecker.ParseLatestRelease(badUrl, "0.8.0").ReleaseUrl);
});

Test("update check sends one GitHub API request and surfaces HTTP errors", () =>
{
    var json = JsonSerializer.Serialize(new
    {
        tag_name = "v0.8.0",
        name = "v0.8.0",
        html_url = "https://github.com/gzb1008/anchor/releases/tag/v0.8.0",
        assets = new[]
        {
            new { name = "Anchor-Setup-0.8.0.exe", browser_download_url = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Setup-0.8.0.exe", size = 1L, digest = "sha256:" + new string('c', 64) },
        },
    });
    string? seenAgent = null, seenAccept = null, seenUrl = null, seenMethod = null;
    var stub = new StubHttpHandler((request, _, _) =>
    {
        seenAgent = request.Headers.UserAgent.ToString();
        seenAccept = request.Headers.Accept.ToString();
        seenUrl = request.RequestUri?.ToString();
        seenMethod = request.Method.Method;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    });
    using var http = new HttpClient(stub);
    var info = UpdateChecker.CheckLatestAsync("0.7.0", http).GetAwaiter().GetResult();
    True(info.HasUpdate);
    Eq("0.8.0", info.LatestVersion);
    Eq("GET", seenMethod);
    Eq(UpdateChecker.ReleaseApiUrl, seenUrl);
    True(seenAgent!.Contains("Anchor-UpdateChecker/1.0"));
    True(seenAccept!.Contains("application/vnd.github+json"));

    var forbidden = new StubHttpHandler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
    {
        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
    }));
    using var forbiddenClient = new HttpClient(forbidden);
    var error = "";
    try { UpdateChecker.CheckLatestAsync("0.7.0", forbiddenClient).GetAwaiter().GetResult(); }
    catch (HttpRequestException ex) { error = ex.Message; }
    True(error.Contains("HTTP 403"));
});

Test("update download verifies SHA-256 and rejects tampered or unsafe sources", () =>
{
    var payload = Encoding.UTF8.GetBytes("fake installer payload for the update test");
    var expected = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    var info = new UpdateInfo
    {
        LatestVersion = "0.8.0",
        Installer = new UpdateAsset
        {
            Name = "Anchor-Setup-0.8.0.exe",
            DownloadUrl = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Setup-0.8.0.exe",
            Size = payload.Length,
        },
    };
    var calls = 0;
    var stub = new StubHttpHandler((_, _, _) =>
    {
        calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    });
    using var http = new HttpClient(stub);
    var dir = NewRoot("update-download");
    var dest = Path.Combine(dir, "Anchor-Setup-0.8.0.exe");
    var progress = new SyncProgress();
    var actual = UpdateChecker.DownloadVerifiedAsync(info, dest, expected.ToUpperInvariant(), progress, http).GetAwaiter().GetResult();
    Eq(expected, actual);
    True(File.Exists(dest));
    Eq(payload.Length, (int)new FileInfo(dest).Length);
    True(progress.Values.Count > 0 && progress.Values[^1] == 1.0);
    False(File.Exists(dest + ".part"));

    // A wrong expected hash must delete the partial download and leave no destination file.
    var dest2 = Path.Combine(dir, "tampered.exe");
    var threw = false;
    try { UpdateChecker.DownloadVerifiedAsync(info, dest2, new string('0', 64), null, http).GetAwaiter().GetResult(); }
    catch (InvalidDataException) { threw = true; }
    True(threw);
    False(File.Exists(dest2));
    False(File.Exists(dest2 + ".part"));

    // Missing hash, insecure schemes and foreign hosts are refused before any HTTP request is made.
    var before = calls;
    var missingHash = false;
    try { UpdateChecker.DownloadVerifiedAsync(info, Path.Combine(dir, "a.exe"), "", null, http).GetAwaiter().GetResult(); }
    catch (ArgumentException) { missingHash = true; }
    True(missingHash);

    var httpUrl = new UpdateInfo
    {
        Installer = new UpdateAsset
        {
            Name = "Anchor-Setup-0.8.0.exe",
            DownloadUrl = "http://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Setup-0.8.0.exe",
        },
    };
    var insecure = false;
    try { UpdateChecker.DownloadVerifiedAsync(httpUrl, Path.Combine(dir, "b.exe"), expected, null, http).GetAwaiter().GetResult(); }
    catch (InvalidOperationException) { insecure = true; }
    True(insecure);

    var evilHost = new UpdateInfo
    {
        Installer = new UpdateAsset
        {
            Name = "Anchor-Setup-0.8.0.exe",
            DownloadUrl = "https://evil.example/Anchor-Setup-0.8.0.exe",
        },
    };
    var foreign = false;
    try { UpdateChecker.DownloadVerifiedAsync(evilHost, Path.Combine(dir, "c.exe"), expected, null, http).GetAwaiter().GetResult(); }
    catch (InvalidOperationException) { foreign = true; }
    True(foreign);
    Eq(before, calls);
    True(UpdateChecker.IsAllowedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/x"));
});

Test("update expected hash uses the asset digest or falls back to SHA256SUMS", () =>
{
    var digest = new string('d', 64);
    var withDigest = new UpdateInfo
    {
        Installer = new UpdateAsset
        {
            Name = "Anchor-Setup-0.8.0.exe",
            DownloadUrl = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Setup-0.8.0.exe",
            Digest = "sha256:" + digest,
        },
    };
    Eq(digest, UpdateChecker.ResolveExpectedHashAsync(withDigest).GetAwaiter().GetResult());

    var installerHash = new string('e', 64);
    var sums = $"{installerHash}  Anchor-Setup-0.8.0.exe\r\n{new string('f', 64)}  Anchor-Extension-0.8.0.zip\r\n{new string('1', 64)}  Anchor-v0.8.0-win-x64.zip\r\n";
    var fallback = new UpdateInfo
    {
        Installer = new UpdateAsset
        {
            Name = "Anchor-Setup-0.8.0.exe",
            DownloadUrl = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/Anchor-Setup-0.8.0.exe",
        },
        ChecksumsAsset = new UpdateAsset
        {
            Name = "SHA256SUMS.txt",
            DownloadUrl = "https://github.com/gzb1008/anchor/releases/download/v0.8.0/SHA256SUMS.txt",
        },
    };
    var seenUrl = "";
    var stub = new StubHttpHandler((request, _, _) =>
    {
        seenUrl = request.RequestUri?.ToString() ?? "";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sums, Encoding.UTF8, "text/plain"),
        });
    });
    using var http = new HttpClient(stub);
    Eq(installerHash, UpdateChecker.ResolveExpectedHashAsync(fallback, http).GetAwaiter().GetResult());
    Eq(fallback.ChecksumsAsset.DownloadUrl, seenUrl);
    Eq(installerHash, UpdateChecker.ParseHashFromSums(sums.Replace("  Anchor-Setup-0.8.0.exe", " *Anchor-Setup-0.8.0.exe"), "Anchor-Setup-0.8.0.exe"));
    True(UpdateChecker.ParseHashFromSums(sums, "Anchor-Setup-0.9.0.exe") is null);

    var unsafeInfo = new UpdateInfo
    {
        Installer = fallback.Installer,
        ChecksumsAsset = new UpdateAsset
        {
            Name = "SHA256SUMS.txt",
            DownloadUrl = "http://evil.example/SHA256SUMS.txt",
        },
    };
    True(UpdateChecker.ResolveExpectedHashAsync(unsafeInfo).GetAwaiter().GetResult() is null);
});

Test("authenticode verifier reports unsigned files and verifies a signed system binary", () =>
{
    // The Core assembly is a real PE file without an Authenticode signature.
    Eq(UpdateSignatureState.Unsigned, AuthenticodeVerifier.Verify(typeof(UpdateChecker).Assembly.Location));

    var root = NewRoot("authenticode");
    Eq(UpdateSignatureState.Invalid, AuthenticodeVerifier.Verify(Path.Combine(root, "missing.exe")));
    var text = Path.Combine(root, "not-an-exe.exe");
    File.WriteAllText(text, "plain text");
    False(AuthenticodeVerifier.Verify(text) == UpdateSignatureState.Trusted);

    // System binaries like notepad.exe are catalog-signed, not embedded-signed; the verifier only trusts
    // embedded Authenticode signatures, so untrusted/missing embedded signatures default to the safe path.
    var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
    if (File.Exists(notepad)) False(AuthenticodeVerifier.Verify(notepad) == UpdateSignatureState.Trusted);

    // Microsoft Edge has an embedded Authenticode signature; it must verify as Trusted when present.
    var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
    if (File.Exists(edge)) Eq(UpdateSignatureState.Trusted, AuthenticodeVerifier.Verify(edge));
    Eq(UpdateSignatureState.Invalid, AuthenticodeVerifier.VerifyForUpdate(edge)); // no publisher pin configured => fail closed
});

Test("night lock can cover only selected services or categories", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 2, 0, 0));
    var svc = NewService(clock, "night-scope");
    svc.UpdateConfig(c =>
    {
        c.UsageCategories = new List<string> { "学习", "游戏", "娱乐" };
        c.NightLock.Enabled = true;
        c.NightLock.IncludeRuleless = false;
        c.NightLock.Start = "00:00";
        c.NightLock.End = "07:00";
        c.NightLock.ScopeAll = false;
        c.NightLock.ScopeCategories = new List<string> { "游戏" };
        c.NightLock.ScopeTargets = new List<string>();
        c.AppRules.Clear();
        c.SiteRules.Clear();
        c.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true });
        c.AppRules.Add(new AppRule { ProcessName = "game2.exe", DisplayName = "Game2", Enabled = true });
        c.AppRules.Add(new AppRule { ProcessName = "game3.exe", DisplayName = "Game3", Enabled = false });
        c.AppRules.Add(new AppRule { ProcessName = "notepad.exe", DisplayName = "Notepad", Enabled = true });
        c.SiteRules.Add(new SiteRule { Domain = "youtube.com", DisplayName = "YouTube", Enabled = true });
        c.SiteRules.Add(new SiteRule { Domain = "bilibili.com", DisplayName = "Bilibili", Enabled = true });
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app:steam.exe"] = "游戏", ["app:game2.exe"] = "游戏", ["app:game3.exe"] = "游戏",
            ["site:youtube.com"] = "学习", ["site:bilibili.com"] = "娱乐",
        };
    });

    var steam = RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "steam.exe", clock.Now);
    False(steam.Allowed);
    Eq(DecisionCode.NightBlocked, steam.Code);
    // A selected category covers its enabled rules, but not other categories or disabled rules.
    False(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "game2.exe", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "game3.exe", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "notepad.exe", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "www.youtube.com", clock.Now).Allowed);
    // Outside the night window the scope has no effect.
    True(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "steam.exe", new DateTime(2026, 12, 27, 10, 0, 0)).Allowed);

    // Individual targets work without any category selected; disabled rules stay unaffected.
    svc.UpdateConfig(c =>
    {
        c.NightLock.ScopeCategories.Clear();
        c.NightLock.ScopeTargets = new List<string> { "site:youtube.com", "app:game3.exe" };
    });
    False(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "www.youtube.com", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "bilibili.com", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "steam.exe", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "game3.exe", clock.Now).Allowed);

    // Service groups are selected through their shared group id; selecting the group covers app + site.
    svc.UpdateConfig(c =>
    {
        c.AppRules.Add(new AppRule { ProcessName = "bili.exe", DisplayName = "BilibiliApp", Enabled = true, ServiceGroup = "bili" });
        c.SiteRules.RemoveAll(r => RuleEvaluator.NormalizeDomain(r.Domain) == "bilibili.com");
        c.SiteRules.Add(new SiteRule { Domain = "bilibili.com", DisplayName = "Bilibili", Enabled = true, ServiceGroup = "bili" });
        c.ServiceCategories.Remove("site:bilibili.com");
        c.ServiceCategories["group:bili"] = "娱乐";
        c.NightLock.ScopeCategories = new List<string> { "娱乐" };
        c.NightLock.ScopeTargets.Clear();
    });
    False(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "bili.exe", clock.Now).Allowed);
    False(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "www.bilibili.com", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "youtube.com", clock.Now).Allowed);

    // Group target selection, ScopeAll back to everything, then back to the custom scope.
    svc.UpdateConfig(c =>
    {
        c.NightLock.ScopeCategories.Clear();
        c.NightLock.ScopeTargets = new List<string> { "group:bili" };
        c.NightLock.ScopeAll = true;
    });
    False(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "youtube.com", clock.Now).Allowed);
    svc.UpdateConfig(c => c.NightLock.ScopeAll = false);
    False(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "bili.exe", clock.Now).Allowed);
    False(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "bilibili.com", clock.Now).Allowed);
    True(RuleEvaluator.EvaluateSite(svc.Config, svc.Usage, "youtube.com", clock.Now).Allowed);

    // Scope entries are trimmed, de-duplicated and stripped of invalid prefixes/未分类.
    svc.UpdateConfig(c =>
    {
        c.NightLock.ScopeCategories = new List<string> { " 娱乐 ", "娱乐", "", "未分类" };
        c.NightLock.ScopeTargets = new List<string> { " group:bili ", "GROUP:BILI", "evil:thing", "site:youtube.com" };
    });
    True(svc.Config.NightLock.ScopeTargets.SequenceEqual(new[] { "group:bili", "site:youtube.com" }));
    True(svc.Config.NightLock.ScopeCategories.SequenceEqual(new[] { "娱乐" }));
    False(RuleEvaluator.EvaluateApp(svc.Config, svc.Usage, "bili.exe", clock.Now).Allowed);
});

Test("night lock covers classified unruled and disabled targets by default, exempts shell/browsers, and lets them unlock", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 1, 0, 0));
    var svc = NewService(clock, "night-ruleless-all");
    svc.UpdateConfig(c =>
    {
        c.UnlockWaitSeconds = 0;
        c.UnlockTicketsPerDay = 3;
        c.NightLock.Enabled = true;
        c.NightLock.Start = "00:00";
        c.NightLock.End = "07:00";
        c.NightLock.ScopeAll = true;
        c.AppRules.Clear();
        c.SiteRules.Clear();
        c.UsageCategories = new List<string> { "其他" };
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app:notepad.exe"] = "其他",
            ["app:disabled.exe"] = "其他",
            ["app:msedge.exe"] = "其他",
            ["site:example.org"] = "其他",
        };
    });
    True(svc.Config.NightLock.IncludeRuleless); // default on, including for upgraded configs without the property
    EnableApp(svc, "explicit.exe", 0);
    EnableApp(svc, "disabled.exe", 0);
    svc.UpdateConfig(c => c.AppRules.First(r => r.ProcessName == "disabled.exe").Enabled = false);
    EnableApp(svc, "explorer.exe", 0); // an explicit enabled rule is never exempt

    var unruled = svc.GetAppDecision("notepad.exe");
    False(unruled.Allowed);
    Eq(DecisionCode.NightBlocked, unruled.Code);
    Eq("app:notepad.exe", unruled.Target);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("disabled.exe").Code);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("explicit.exe").Code);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("explorer.exe").Code);
    // Shell/input helpers stay usable when they have no enabled rule of their own.
    True(svc.GetAppDecision("searchhost.exe").Allowed);
    True(svc.GetAppDecision("taskmgr.exe").Allowed);
    True(svc.GetAppDecision("anchor.exe").Allowed);
    // An unclassified ruleless app is not swept up by "all"; it needs a category or explicit target.
    True(svc.GetAppDecision("unclassified.exe").Allowed);
    False(svc.StartUnlock("app:unclassified.exe").Success);
    // Browser processes are not app-night-blocked unless the user adds an explicit enabled app rule;
    // websites still get blocked per-site by the extension, which keeps the local unlock page reachable.
    True(svc.GetAppDecision("msedge.exe").Allowed);
    // A classified website with no rule is covered when reported (ScopeAll); its target can be unlocked.
    var unruledSite = svc.GetSiteDecision("example.org");
    False(unruledSite.Allowed);
    Eq(DecisionCode.NightBlocked, unruledSite.Code);
    Eq("site:example.org", unruledSite.Target);

    True(svc.StartUnlock("app:notepad.exe").Success);
    var appUnlock = svc.CompleteUnlockWithoutAi("app:notepad.exe", "夜里需要临时记一条笔记，五分钟够。");
    True(appUnlock.Success);
    True(svc.GetAppDecision("notepad.exe").ActiveUnlock);
    True(svc.StartUnlock("site:example.org").Success);
    var siteUnlock = svc.CompleteUnlockWithoutAi("site:example.org", "查一条紧急资料的原文，五分钟够。");
    True(siteUnlock.Success);
    True(svc.GetSiteDecision("example.org").ActiveUnlock);
    Eq(1, svc.TicketsRemaining);

    // Outside the window ruleless targets are allowed and cannot be unlocked for no reason.
    clock.Now = new DateTime(2026, 12, 27, 9, 0, 0);
    True(svc.GetAppDecision("notepad.exe").Allowed);
    False(svc.StartUnlock("app:notepad.exe").Success);

    // Turning the option off restores the previous "enabled rules only" behavior.
    svc.UpdateConfig(c => c.NightLock.IncludeRuleless = false);
    clock.Now = new DateTime(2026, 12, 27, 1, 0, 0);
    True(svc.GetAppDecision("notepad.exe").Allowed);
    True(svc.GetSiteDecision("example.org").Allowed);
    False(svc.StartUnlock("app:notepad.exe").Success);
    Eq(DecisionCode.NightBlocked, svc.GetAppDecision("explicit.exe").Code);
});

Test("night ruleless coverage follows selected categories and explicit targets", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 1, 0, 0));
    var svc = NewService(clock, "night-ruleless-scope");
    svc.UpdateConfig(c =>
    {
        c.NightLock.Enabled = true;
        c.NightLock.Start = "00:00";
        c.NightLock.End = "07:00";
        c.NightLock.ScopeAll = false;
        c.NightLock.ScopeCategories = new List<string> { "游戏" };
        c.NightLock.ScopeTargets.Clear();
        c.AppRules.Clear();
        c.SiteRules.Clear();
        c.UsageCategories = new List<string> { "学习", "游戏" };
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app:game.exe"] = "游戏",
            ["app:read.exe"] = "学习",
            ["site:game.example"] = "游戏",
            ["site:read.example"] = "学习",
        };
    });
    False(svc.GetAppDecision("game.exe").Allowed);
    True(svc.GetAppDecision("read.exe").Allowed);
    False(svc.GetSiteDecision("game.example").Allowed);
    True(svc.GetSiteDecision("read.example").Allowed);
    // A ruleless target covered by its category can be unlocked.
    True(svc.StartUnlock("app:game.exe").Success);
    True(svc.StartUnlock("site:game.example").Success);

    // Explicit targets are a union with selected categories; unselected ruleless targets stay free.
    svc.UpdateConfig(c =>
    {
        c.NightLock.ScopeCategories.Clear();
        c.NightLock.ScopeTargets = new List<string> { "app:read.exe", "site:read.example" };
    });
    True(svc.GetAppDecision("game.exe").Allowed);
    False(svc.GetAppDecision("read.exe").Allowed);
    True(svc.GetSiteDecision("game.example").Allowed);
    False(svc.GetSiteDecision("read.example").Allowed);
    True(svc.StartUnlock("app:read.exe").Success);

    clock.Now = new DateTime(2026, 12, 27, 9, 0, 0);
    True(svc.GetAppDecision("read.exe").Allowed);
    True(svc.GetSiteDecision("read.example").Allowed);
});

Test("AI night-lock context only applies to targets inside the custom night scope", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 1, 0, 0));
    var judge = new FakeAiJudge();
    judge.Respond(ApprovedVerdict("可以，5 分钟。", minutes: 5));
    var svc = NewService(clock, "night-ai-scope", judge);
    svc.UpdateConfig(c =>
    {
        c.UnlockWaitSeconds = 0;
        c.NightLock.Enabled = true;
        c.NightLock.Start = "00:00";
        c.NightLock.End = "07:00";
        c.NightLock.ScopeAll = false;
        c.NightLock.ScopeTargets = new List<string> { "app:steam.exe" };
        c.AppRules.Clear();
        c.SiteRules.Clear();
        c.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true });
        c.AppRules.Add(new AppRule { ProcessName = "notepad.exe", DisplayName = "Notepad", Enabled = true });
    });
    EnableAi(svc);

    // Out-of-scope target: allowed, and its negotiation must not be told it is night lock.
    True(svc.GetAppDecision("notepad.exe").Allowed);
    True(svc.StartUnlock("app:notepad.exe").Success);
    var dayReply = svc.NegotiateAsync("app:notepad.exe", "有一封紧急工作邮件要回，五分钟够。").GetAwaiter().GetResult();
    True(dayReply.Success);
    False(judge.Calls[^1].ContextNote.Contains("统一夜间禁用时段"));

    // In-scope target: blocked by night lock and the AI sees the night context.
    False(svc.GetAppDecision("steam.exe").Allowed);
    True(svc.StartUnlock("app:steam.exe").Success);
    var nightReply = svc.NegotiateAsync("app:steam.exe", "有一封紧急工作邮件要回，五分钟够。").GetAwaiter().GetResult();
    True(nightReply.Success);
    True(judge.Calls[^1].ContextNote.Contains("统一夜间禁用时段"));
});

Test("gamepad input keeps idle time from pausing the active app", () =>
{
    // Mouse/keyboard idle at or above the threshold pauses counting.
    True(ActivityState.IsIdle(60, 60, false));
    True(ActivityState.IsIdle(120, 60, false));
    False(ActivityState.IsIdle(59, 60, false));
    // Active gamepad input overrides mouse/keyboard idle.
    False(ActivityState.IsIdle(120, 60, true));
    False(ActivityState.IsIdle(60, 60, true));
    False(ActivityState.IsIdle(0, 60, false));
    False(ActivityState.IsIdle(0, 60, true));

    // XInput state thresholds: buttons, triggers and sticks beyond the deadzone count; resting values do not.
    False(GamepadInput.HasActivity(0, 0, 0, 0, 0, 0, 0));
    False(GamepadInput.HasActivity(0, 29, 29, 9999, -9999, 9999, -9999));
    True(GamepadInput.HasActivity(1, 0, 0, 0, 0, 0, 0));
    True(GamepadInput.HasActivity(0, 30, 0, 0, 0, 0, 0));
    True(GamepadInput.HasActivity(0, 0, 30, 0, 0, 0, 0));
    True(GamepadInput.HasActivity(0, 0, 0, -10000, 0, 0, 0));
    True(GamepadInput.HasActivity(0, 0, 0, 0, 10000, 0, 0));
    True(GamepadInput.HasActivity(0, 0, 0, 0, 0, -10000, 0));
    True(GamepadInput.HasActivity(0, 0, 0, 0, 0, 0, 10000));
});

// ---------- usage periods & AI review ----------
Test("usage period builder aggregates a natural week, gaps, limits and unlock reasons", () =>
{
    // 2026-12-27 is a Sunday; the Monday-based week is 12-21 .. 12-27.
    Eq(new DateTime(2026, 12, 21), UsagePeriodBuilder.WeekStart(new DateTime(2026, 12, 27, 15, 0, 0)));
    var lastWeek = UsagePeriodBuilder.LastCompletedWeek(new DateTime(2026, 12, 28, 9, 0, 0));
    Eq(new DateTime(2026, 12, 21), lastWeek.Start);
    Eq(new DateTime(2026, 12, 27), lastWeek.End);
    var monthNow = UsagePeriodBuilder.MonthRange(new DateTime(2026, 12, 5), new DateTime(2026, 12, 15, 12, 0, 0));
    Eq(new DateTime(2026, 12, 1), monthNow.Start);
    Eq(new DateTime(2026, 12, 15), monthNow.End);
    True(UsagePeriodBuilder.IsPartialMonth(new DateTime(2026, 12, 1), new DateTime(2026, 12, 15)));
    var monthLast = UsagePeriodBuilder.MonthRange(new DateTime(2026, 12, 5), new DateTime(2027, 1, 2));
    Eq(new DateTime(2026, 12, 31), monthLast.End);
    False(UsagePeriodBuilder.IsPartialMonth(new DateTime(2026, 12, 1), new DateTime(2027, 1, 2)));
    var previous = UsagePeriodBuilder.PreviousRange("week", lastWeek.Start, lastWeek.End);
    Eq(new DateTime(2026, 12, 14), previous.Start);
    Eq(new DateTime(2026, 12, 20), previous.End);
    var previousMonth = UsagePeriodBuilder.PreviousRange("month", new DateTime(2026, 12, 1), new DateTime(2026, 12, 15));
    Eq(new DateTime(2026, 11, 1), previousMonth.Start);
    Eq(new DateTime(2026, 11, 15), previousMonth.End);
    var fullMonthPrevious = UsagePeriodBuilder.PreviousRange("month", new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));
    Eq(new DateTime(2026, 11, 1), fullMonthPrevious.Start);
    Eq(new DateTime(2026, 11, 30), fullMonthPrevious.End);

    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "学习", "游戏", "娱乐" };
    cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["游戏"] = 30 };
    cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["app:steam.exe"] = "游戏", ["group:bili"] = "娱乐", ["site:youtube.com"] = "学习",
    };
    cfg.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true, DailyLimitMinutes = 30 });
    cfg.AppRules.Add(new AppRule { ProcessName = "unused.exe", DisplayName = "备用程序", Enabled = true, DailyLimitMinutes = 15 });
    cfg.AppRules.Add(new AppRule { ProcessName = "disabled.exe", DisplayName = "停用程序", Enabled = false, DailyLimitMinutes = 10 });
    cfg.AppRules.Add(new AppRule { ProcessName = "bilibili.exe", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 10, ServiceGroup = "bili" });
    cfg.SiteRules.Add(new SiteRule { Domain = "bilibili.com", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 20, ServiceGroup = "bili" });
    cfg.SiteRules.Add(new SiteRule { Domain = "youtube.com", DisplayName = "YouTube", Enabled = true, DailyLimitMinutes = 20 });

    var byDate = new Dictionary<DateTime, DailyUsage?>
    {
        [new DateTime(2026, 12, 21)] = new DailyUsage
        {
            Date = "2026-12-21",
            AppSeconds = new() { ["steam.exe"] = 1700, ["bilibili.exe"] = 600, ["notepad.exe"] = 120, ["searchhost.exe"] = 500 },
            SiteSeconds = new() { ["bilibili.com"] = 600, ["youtube.com"] = 300 },
            Unlocks = new()
            {
                new UnlockRecord { At = new DateTime(2026, 12, 21, 21, 0, 0), Target = "app:steam.exe", TargetName = "Steam", Reason = "查教程", DurationMinutes = 10 },
                new UnlockRecord { At = new DateTime(2026, 12, 21, 9, 0, 0), Target = "site:youtube.com", TargetName = "YouTube", Reason = "补课", DurationMinutes = 5 },
            },
            BlocksToday = 2,
        },
        [new DateTime(2026, 12, 23)] = new DailyUsage
        {
            Date = "2026-12-23",
            AppSeconds = new() { ["steam.exe"] = 2000, ["shellhost.exe"] = 300 },
            SiteSeconds = new() { ["youtube.com"] = 1300 },
            Unlocks = new()
            {
                new UnlockRecord { At = new DateTime(2026, 12, 23, 22, 0, 0), Target = "site:youtube.com", TargetName = "YouTube", Reason = "看课程", DurationMinutes = 10, AiChecked = true, AiApproved = true, AiComment = "具体。" },
            },
            BlocksToday = 1,
        },
    };
    var report = UsagePeriodBuilder.Build(cfg, new DateTime(2026, 12, 21), new DateTime(2026, 12, 27), byDate);
    Eq(7, report.DayCount);
    Eq(2, report.RecordedDays);
    Eq(2, report.ActiveDays);
    Eq(5, report.MissingDates.Count);
    True(report.MissingDates.Contains(new DateTime(2026, 12, 22)));
    Eq(2420, report.Days[0].AppSeconds); // group app portion + notepad; shell noise is excluded
    Eq(900, report.Days[0].SiteSeconds);
    Eq(2, report.Days[0].Unlocks);
    Eq(2420, report.Days[0].TotalSeconds); // foreground only; website seconds are not added
    Eq(2000, report.Days[2].TotalSeconds);
    Eq(4420, report.TotalSeconds);
    Eq(3, report.BlocksTotal);
    Eq(3, report.UnlockCount);
    Eq("补课", report.Unlocks[0].Reason); // oldest first (same day: 09:00 before 21:00)
    Eq("查教程", report.Unlocks[1].Reason);
    Eq("看课程", report.Unlocks[2].Reason);
    Eq("网站", report.Unlocks[2].TargetKind);
    Eq(4420, report.TotalSeconds);
    Eq(4420, report.AppSeconds);
    Eq(2200, report.SiteSeconds);
    Eq(2210, report.DailyAverageSeconds); // 4420 / 2 recorded days, not / 7 calendar days
    Eq(631, report.CalendarAverageSeconds);

    var steam = report.Services.Single(s => s.ServiceId == "app:steam.exe");
    Eq(3700, steam.UsedSeconds);
    Eq(2, steam.DaysUsed);
    Eq(30, steam.LimitMinutes);
    Eq(1, steam.LimitHitDays); // only 12-23 reaches 30 minutes
    Eq("app_limit", steam.AdjustableKind);
    Eq("游戏", steam.Category);

    var unused = report.Services.Single(s => s.ServiceId == "app:unused.exe");
    Eq(0, unused.UsedSeconds);
    True(unused.Adjustable);
    False(report.Services.Any(s => s.ServiceId == "app:disabled.exe")); // disabled and unused is not reportable
    False(report.Services.Any(s => s.ServiceId == "app:searchhost.exe")); // unruled shell noise
    True(report.Services.Any(s => s.ServiceId == "app:notepad.exe"));

    var bili = report.Services.Single(s => s.ServiceId == "group:bili");
    Eq(1200, bili.UsedSeconds);
    Eq(600, bili.AppSeconds);
    Eq(600, bili.SiteSeconds);
    Eq("group:bili", bili.ServiceId);
    Eq("娱乐", bili.Category);
    False(bili.Adjustable);
    Eq(null, bili.AdjustableKind);
    Eq("应用 + 网站", bili.KindLabel);

    var game = report.Categories.Single(c => c.Name == "游戏");
    Eq(3700, game.UsedSeconds);
    Eq(30, game.LimitMinutes);
    Eq(1, game.LimitHitDays);
    Eq("category_limit", game.AdjustableKind);
    Eq(6620, report.Categories.Sum(c => c.UsedSeconds)); // every used category, no noise double counting
    True(report.Categories.Any(c => c.Name == "学习" && c.UsedSeconds == 1600));
    Eq("未分类", report.Categories.Single(c => c.Adjustable == false && c.Name == "未分类").Name);
});

Test("browser foreground time and website time are not double-counted in category quotas or totals", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "娱乐", "工作" };
    cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["娱乐"] = 90 };
    cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["app:msedge.exe"] = "娱乐",
        ["site:bilibili.com"] = "娱乐",
        ["site:youtube.com"] = "娱乐",
        ["app:notepad.exe"] = "工作",
    };
    var now = new DateTime(2026, 12, 27, 10, 0, 0);
    var usage = new DailyUsage
    {
        Date = "2026-12-27",
        AppSeconds = new() { ["msedge.exe"] = 3600, ["notepad.exe"] = 300 },
        SiteSeconds = new() { ["bilibili.com"] = 1800, ["youtube.com"] = 1800 },
    };
    var rows = RuleEvaluator.BuildServiceUsage(cfg, usage);
    var browser = rows.Single(r => r.ServiceId == "app:msedge.exe");
    Eq(3600, browser.AppUsedSeconds);
    Eq(0, browser.SiteUsedSeconds);
    Eq(1800, rows.Single(r => r.ServiceId == "site:bilibili.com").SiteUsedSeconds);

    var categories = RuleEvaluator.BuildCategoryUsage(cfg, usage);
    Eq(3600, categories.Single(c => c.Name == "娱乐").UsedSeconds); // not 3600 browser + 3600 sites
    Eq(300, categories.Single(c => c.Name == "工作").UsedSeconds);
    Eq(3600, RuleEvaluator.GetCategoryUsedSeconds(cfg, usage, "娱乐"));
    Eq(3900, categories.Sum(c => c.UsedSeconds)); // equals foreground desktop time

    // 3600s < 90min once deduplicated; the old additive ledger would have seen 7200s and blocked.
    var siteDecision = RuleEvaluator.EvaluateSite(cfg, usage, "bilibili.com", now);
    True(siteDecision.Allowed);
    cfg.CategoryLimits["娱乐"] = 60;
    siteDecision = RuleEvaluator.EvaluateSite(cfg, usage, "bilibili.com", now);
    False(siteDecision.Allowed);
    Eq(DecisionCode.CategoryLimitReached, siteDecision.Code);

    // An unclassified website must not move browser time out of the browser's named category.
    cfg.ServiceCategories.Remove("site:youtube.com");
    cfg.CategoryLimits["娱乐"] = 60;
    var mixed = new DailyUsage
    {
        Date = "2026-12-27",
        AppSeconds = new() { ["msedge.exe"] = 3600 },
        SiteSeconds = new() { ["youtube.com"] = 1800 },
    };
    var mixedCategories = RuleEvaluator.BuildCategoryUsage(cfg, mixed);
    Eq(3600, mixedCategories.Single(c => c.Name == "娱乐").UsedSeconds);
    False(mixedCategories.Any(c => c.Name == "未分类" && c.UsedSeconds > 0));
    var browserDecision = RuleEvaluator.EvaluateApp(cfg, mixed, "msedge.exe", now);
    False(browserDecision.Allowed);
    Eq(DecisionCode.CategoryLimitReached, browserDecision.Code);

    var byDate = new Dictionary<DateTime, DailyUsage?> { [new DateTime(2026, 12, 27)] = usage };
    var report = UsagePeriodBuilder.Build(cfg, new DateTime(2026, 12, 27), new DateTime(2026, 12, 27), byDate);
    Eq(3900, report.TotalSeconds);
    Eq(3900, report.AppSeconds);
    Eq(3600, report.SiteSeconds);
    Eq(3600, report.Categories.Single(c => c.Name == "娱乐").UsedSeconds);
});

Test("review payload includes unlock reasons, comparisons, gaps and only adjustable targets", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "学习", "游戏" };
    cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["游戏"] = 50 };
    cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["app:steam.exe"] = "游戏", ["group:bili"] = "学习",
    };
    cfg.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true, DailyLimitMinutes = 30 });
    cfg.AppRules.Add(new AppRule { ProcessName = "disabled.exe", DisplayName = "停用程序", Enabled = false, DailyLimitMinutes = 10 });
    cfg.AppRules.Add(new AppRule { ProcessName = "bilibili.exe", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 10, ServiceGroup = "bili" });
    cfg.SiteRules.Add(new SiteRule { Domain = "bilibili.com", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 20, ServiceGroup = "bili" });
    cfg.SiteRules.Add(new SiteRule { Domain = "youtube.com", DisplayName = "YouTube", Enabled = true, DailyLimitMinutes = 30 });
    var byDate = new Dictionary<DateTime, DailyUsage?>
    {
        [new DateTime(2026, 12, 21)] = new DailyUsage
        {
            Date = "2026-12-21",
            AppSeconds = new() { ["steam.exe"] = 1800, ["bilibili.exe"] = 600 },
            SiteSeconds = new() { ["bilibili.com"] = 600, ["youtube.com"] = 1800 },
            Unlocks = new()
            {
                new UnlockRecord { At = new DateTime(2026, 12, 21, 23, 10, 0), Target = "site:youtube.com", TargetName = "YouTube", Reason = "只看一个教程，十分钟就关。", DurationMinutes = 10, AiChecked = true, AiApproved = true, AiComment = "理由具体。" },
            },
        },
        [new DateTime(2026, 12, 23)] = new DailyUsage { Date = "2026-12-23", AppSeconds = new() { ["steam.exe"] = 1800 } },
    };
    var current = UsagePeriodBuilder.Build(cfg, new DateTime(2026, 12, 21), new DateTime(2026, 12, 27), byDate);
    var prevDate = new Dictionary<DateTime, DailyUsage?>
    {
        [new DateTime(2026, 12, 14)] = new DailyUsage
        {
            Date = "2026-12-14", AppSeconds = new() { ["steam.exe"] = 900 },
            Unlocks = new() { new UnlockRecord { At = new DateTime(2026, 12, 14, 10, 0, 0), Target = "app:steam.exe", Reason = "上一周期的理由" } },
        },
    };
    var previous = UsagePeriodBuilder.Build(cfg, new DateTime(2026, 12, 14), new DateTime(2026, 12, 20), prevDate);
    var json = ReviewPayloadBuilder.Build(cfg, current, previous, "week", "2026-12-21 至 2026-12-27", "上一周", new DateTime(2026, 12, 28, 9, 0, 0));
    True(json.Contains("只看一个教程，十分钟就关。"));
    True(json.Contains("理由具体。"));
    True(json.Contains("上一周期的理由"));
    True(json.Contains("2026-12-22"));
    True(json.Contains("本周期缺少 5 天"));
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    Eq("week", root.GetProperty("review_kind").GetString());
    Eq(7, root.GetProperty("days_in_period").GetInt32());
    Eq(5, root.GetProperty("missing_dates").GetArrayLength());
    Eq(900, root.GetProperty("previous").GetProperty("totals").GetProperty("foreground_seconds").GetInt32());
    Eq(4200, root.GetProperty("totals").GetProperty("foreground_seconds").GetInt32());
    Eq(2400, root.GetProperty("totals").GetProperty("site_seconds").GetInt32());
    Eq(2, root.GetProperty("totals").GetProperty("days_with_usage_file").GetInt32());
    Eq(35, root.GetProperty("totals").GetProperty("recorded_daily_average_minutes").GetInt32());
    Eq(10, root.GetProperty("totals").GetProperty("calendar_daily_average_minutes").GetInt32());
    False(root.GetProperty("time_accounting").GetProperty("site_seconds_add_to_total").GetBoolean());
    var firstDay = root.GetProperty("days").EnumerateArray().First();
    Eq(2400, firstDay.GetProperty("foreground_seconds").GetInt32());
    Eq(2400, firstDay.GetProperty("site_seconds").GetInt32());
    Eq("只看一个教程，十分钟就关。", root.GetProperty("unlocks").EnumerateArray().First().GetProperty("reason").GetString());
    True(root.GetProperty("unlocks").EnumerateArray().First().GetProperty("ai_checked").GetBoolean());
    var adjustable = root.GetProperty("adjustable_targets");
    var adjustableJson = adjustable.GetRawText();
    True(adjustableJson.Contains("app:steam.exe"));
    True(adjustableJson.Contains("site:youtube.com"));
    True(adjustableJson.Contains("category_limit"));
    False(adjustableJson.Contains("group:bili"));
    False(adjustableJson.Contains("disabled.exe"));
    var steam = root.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("target").GetString() == "app:steam.exe");
    Eq("app_limit", steam.GetProperty("adjustable_kind").GetString());
    Eq(2, steam.GetProperty("limit_hit_days").GetInt32());
    var grouped = root.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("target").GetString() == "group:bili");
    True(grouped.GetProperty("grouped").GetBoolean());
    Eq(600, grouped.GetProperty("app_seconds").GetInt32());
    Eq(600, grouped.GetProperty("site_seconds").GetInt32());
    Eq(JsonValueKind.Null, grouped.GetProperty("adjustable_kind").ValueKind);
    False(root.GetRawText().Contains("上一周期的理由") == false);
});

Test("review parser keeps valid suggestions, filters unsafe ones and fills current limits from config", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "学习", "游戏" };
    cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["游戏"] = 50 };
    cfg.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true, DailyLimitMinutes = 30 });
    cfg.AppRules.Add(new AppRule { ProcessName = "bilibili.exe", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 10, ServiceGroup = "bili" });
    cfg.AppRules.Add(new AppRule { ProcessName = "off.exe", DisplayName = "停用", Enabled = false, DailyLimitMinutes = 10 });
    cfg.SiteRules.Add(new SiteRule { Domain = "youtube.com", DisplayName = "YouTube", Enabled = true, DailyLimitMinutes = 30 });
    var longText = new string('长', 400);
    var content =
        "```json\n" +
        "{\"summary\":\"总体不错。\",\"highlights\":[\"Steam 有所下降\",\"\",\"Steam 有所下降\",\"" + longText + "\"]," +
        "\"improvements\":[\"解锁次数偏多\"],\"unlock_reasons\":[\"理由较具体\",\"集中在夜间\"]," +
        "\"suggestions\":[" +
        "{\"kind\":\"app_limit\",\"target\":\"app:steam.exe\",\"name\":\"AI 乱写名字\",\"current_minutes\":999,\"suggested_minutes\":20,\"reason\":\"减少 5 分钟\"}," +
        "{\"kind\":\"app_limit\",\"target\":\"app:steam.exe\",\"current_minutes\":30,\"suggested_minutes\":30,\"reason\":\"不变\"}," +
        "{\"kind\":\"app_limit\",\"target\":\"app:bilibili.exe\",\"current_minutes\":10,\"suggested_minutes\":5,\"reason\":\"分组不能单独改\"}," +
        "{\"kind\":\"app_limit\",\"target\":\"app:off.exe\",\"current_minutes\":10,\"suggested_minutes\":5,\"reason\":\"停用\"}," +
        "{\"kind\":\"site_limit\",\"target\":\"site:youtube.com\",\"current_minutes\":30,\"suggested_minutes\":0,\"reason\":\"取消限额\"}," +
        "{\"kind\":\"category_limit\",\"target\":\"游戏\",\"current_minutes\":50,\"suggested_minutes\":45,\"reason\":\"整周偏多\"}," +
        "{\"kind\":\"category_limit\",\"target\":\"不存在的分类\",\"suggested_minutes\":10,\"reason\":\"没有这个分类\"}," +
        "{\"kind\":\"app_limit\",\"target\":\"app:ghost.exe\",\"suggested_minutes\":10,\"reason\":\"没有规则\"}," +
        "{\"kind\":\"app_limit\",\"target\":\"app:steam.exe\",\"suggested_minutes\":5000,\"reason\":\"越界\"}," +
        "{\"kind\":\"limit_off\",\"target\":\"app:steam.exe\",\"suggested_minutes\":5,\"reason\":\"未知类型\"}" +
        "]}\n```";
    var parsed = ReviewParser.Parse(content, cfg, "demo-model");
    True(parsed.Available);
    Eq("demo-model", parsed.Model);
    Eq("总体不错。", parsed.Draft!.Summary);
    Eq(2, parsed.Draft.Highlights.Count);
    Eq(160 + 1, parsed.Draft.Highlights[1].Length);
    Eq("理由较具体；集中在夜间", parsed.Draft.UnlockReasons);
    Eq(3, parsed.Draft.Suggestions.Count);
    var steam = parsed.Draft.Suggestions.Single(s => s.Target == "app:steam.exe");
    Eq("Steam", steam.Name); // AI-provided name is ignored
    Eq(30, steam.CurrentMinutes); // AI-provided current is ignored
    Eq(20, steam.SuggestedMinutes);
    False(steam.Applied);
    var youtube = parsed.Draft.Suggestions.Single(s => s.Target == "site:youtube.com");
    Eq(0, youtube.SuggestedMinutes);
    var game = parsed.Draft.Suggestions.Single(s => s.Kind == "category_limit");
    Eq("游戏", game.Target);
    Eq(50, game.CurrentMinutes);
    Eq(45, game.SuggestedMinutes);

    False(ReviewParser.Parse("这不是 JSON", cfg, "m").Available);
    False(ReviewParser.Parse("{\"highlights\":[\"x\"]}", cfg, "m").Available); // summary is required
});

Test("applying a review suggestion validates the live limit and can clear app, site or category quotas", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "学习", "游戏" };
    cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["游戏"] = 50 };
    cfg.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true, DailyLimitMinutes = 30 });
    cfg.AppRules.Add(new AppRule { ProcessName = "free.exe", DisplayName = "无限", Enabled = true, DailyLimitMinutes = 0 });
    cfg.AppRules.Add(new AppRule { ProcessName = "off.exe", DisplayName = "停用", Enabled = false, DailyLimitMinutes = 10 });
    cfg.AppRules.Add(new AppRule { ProcessName = "bilibili.exe", DisplayName = "哔哩哔哩", Enabled = true, DailyLimitMinutes = 10, ServiceGroup = "bili" });
    cfg.SiteRules.Add(new SiteRule { Domain = "youtube.com", DisplayName = "YouTube", Enabled = true, DailyLimitMinutes = 30 });

    True(ReviewSuggestionRules.TryNormalize(cfg, "app_limit", "app:steam.exe", 20, "少一点", out var steam, out _));
    True(ReviewSuggestionRules.TryApply(cfg, steam!, out var error));
    Eq("", error);
    Eq(20, RuleEvaluator.FindAppRule(cfg, "steam.exe")!.DailyLimitMinutes);
    True(steam!.Applied);
    False(ReviewSuggestionRules.TryApply(cfg, steam, out error)); // reused/stale suggestion is rejected
    True(error.Contains("已经变化") || error.Contains("当前限额"));
    Eq(20, RuleEvaluator.FindAppRule(cfg, "steam.exe")!.DailyLimitMinutes);

    // An enabled unlimited rule can receive a new limit; 0 removes a category limit.
    True(ReviewSuggestionRules.TryNormalize(cfg, "app_limit", "app:free.exe", 15, "", out var free, out _));
    Eq("AI 建议调整每日限额。", free!.Reason);
    True(ReviewSuggestionRules.TryApply(cfg, free, out _));
    Eq(15, RuleEvaluator.FindAppRule(cfg, "free.exe")!.DailyLimitMinutes);
    True(ReviewSuggestionRules.TryNormalize(cfg, "category_limit", "游戏", 0, "取消", out var game, out _));
    True(ReviewSuggestionRules.TryApply(cfg, game!, out _));
    Eq(0, RuleEvaluator.GetCategoryLimitMinutes(cfg, "游戏"));
    False(cfg.CategoryLimits.ContainsKey("游戏"));
    True(ReviewSuggestionRules.TryNormalize(cfg, "site_limit", "site:youtube.com", 0, "取消", out var youtube, out _));
    True(ReviewSuggestionRules.TryApply(cfg, youtube!, out _));
    Eq(0, RuleEvaluator.FindSiteRule(cfg, "youtube.com")!.DailyLimitMinutes);

    // Grouped, disabled, missing and out-of-range targets never become applicable.
    False(ReviewSuggestionRules.TryNormalize(cfg, "app_limit", "app:bilibili.exe", 5, "分组", out _, out error));
    True(error.Contains("分组") || error.Contains("找不到"));
    False(ReviewSuggestionRules.TryNormalize(cfg, "app_limit", "app:off.exe", 5, "停用", out _, out _));
    False(ReviewSuggestionRules.TryNormalize(cfg, "app_limit", "app:ghost.exe", 5, "不存在", out _, out _));
    False(ReviewSuggestionRules.TryNormalize(cfg, "category_limit", "未分类", 5, "未分类", out _, out _));
    False(ReviewSuggestionRules.TryNormalize(cfg, "app_limit", "app:steam.exe", 1441, "越界", out _, out _));

    var stale = new ReviewSuggestion
    {
        Kind = "category_limit", Target = "游戏", CurrentMinutes = 50, SuggestedMinutes = 40, Reason = "旧数据",
    };
    False(ReviewSuggestionRules.TryApply(cfg, stale, out error));
    True(error.Contains("变化"));
    Eq(0, RuleEvaluator.GetCategoryLimitMinutes(cfg, "游戏"));
    var bad = new ReviewSuggestion
    {
        Kind = "app_limit", Target = "app:bilibili.exe", CurrentMinutes = 10, SuggestedMinutes = 5, Reason = "分组",
    };
    False(ReviewSuggestionRules.TryApply(cfg, bad, out error));
    Eq(10, RuleEvaluator.FindAppRule(cfg, "bilibili.exe")!.DailyLimitMinutes);
    Eq(4, cfg.AppRules.Count); // rules themselves are never added/removed
});

Test("review HTTP client sends usage and unlock reasons and normalises service errors", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.AppRules.Add(new AppRule { ProcessName = "steam.exe", DisplayName = "Steam", Enabled = true, DailyLimitMinutes = 30 });
    var report = UsagePeriodBuilder.Build(cfg, new DateTime(2026, 12, 21), new DateTime(2026, 12, 27),
        new Dictionary<DateTime, DailyUsage?>
        {
            [new DateTime(2026, 12, 21)] = new DailyUsage
            {
                Date = "2026-12-21", AppSeconds = new() { ["steam.exe"] = 1800 },
                Unlocks = new() { new UnlockRecord { At = new DateTime(2026, 12, 21, 20, 0, 0), Target = "app:steam.exe", Reason = "私密的解锁理由" } },
            },
        });
    var payload = ReviewPayloadBuilder.Build(cfg, report, null, "week", "2026-12-21 至 2026-12-27", "无", new DateTime(2026, 12, 28, 9, 0, 0));
    var request = new AiReviewRequest
    {
        Kind = "week", PeriodLabel = "2026-12-21 至 2026-12-27", PreviousLabel = "无", PayloadJson = payload,
        Config = cfg, Now = new DateTime(2026, 12, 28, 9, 0, 0),
        Settings = new AiJudgeConfig
        {
            Endpoint = "https://ai.example.test/v1/chat/completions", Model = "demo-model", ApiKey = "sk-secret", TimeoutSeconds = 20,
        },
    };
    var replyContent = "{\"summary\":\"这周不错。\",\"highlights\":[\"Steam 下降\"],\"improvements\":[\"少在深夜解锁\"],\"unlock_reasons\":\"理由具体但次数偏多。\",\"suggestions\":[]}";
    var stub = new StubHttpHandler(_ => ChatCompletionResponse(replyContent));
    var client = new OpenAiCompatibleReviewer(new HttpClient(stub));
    var result = client.ReviewAsync(request).GetAwaiter().GetResult();
    True(result.Available);
    Eq("这周不错。", result.Draft!.Summary);
    Eq(0, result.Draft.Suggestions.Count);
    Eq(HttpMethod.Post, stub.LastRequest!.Method);
    Eq("https://ai.example.test/v1/chat/completions", stub.LastRequest.RequestUri!.ToString());
    Eq("Bearer sk-secret", stub.LastAuthorization);
    using var doc = JsonDocument.Parse(stub.LastBody!);
    var root = doc.RootElement;
    Eq("demo-model", root.GetProperty("model").GetString());
    True(root.GetProperty("max_tokens").GetInt32() >= 1200);
    var messages = root.GetProperty("messages");
    Eq(2, messages.GetArrayLength());
    var system = messages[0].GetProperty("content").GetString()!;
    True(system.Contains("adjustable_targets"));
    True(system.Contains("不可信"));
    True(system.Contains("解锁"));
    var user = messages[1].GetProperty("content").GetString()!;
    True(user.Contains("私密的解锁理由"));
    True(user.Contains("app:steam.exe"));
    True(user.Contains("2026-12-21 至 2026-12-27"));

    var unauthorized = new OpenAiCompatibleReviewer(new HttpClient(new StubHttpHandler((_, _, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid api key\"}}", Encoding.UTF8, "application/json"),
        }))));
    var badAuth = unauthorized.ReviewAsync(request).GetAwaiter().GetResult();
    False(badAuth.Available);
    True(badAuth.Error.Contains("HTTP 401"));
    True(badAuth.Error.Contains("invalid api key"));

    var malformed = new OpenAiCompatibleReviewer(new HttpClient(new StubHttpHandler(_ => ChatCompletionResponse("这不是 JSON"))));
    var noJson = malformed.ReviewAsync(request).GetAwaiter().GetResult();
    False(noJson.Available);
    True(noJson.Error.Contains("JSON"));

    var network = new OpenAiCompatibleReviewer(new HttpClient(new StubHttpHandler((_, _, _) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException("boom")))));
    var noNetwork = network.ReviewAsync(request).GetAwaiter().GetResult();
    False(noNetwork.Available);
    True(noNetwork.Error.Contains("无法连接 AI 服务"));
});

Test("review storage, weekly pending state and reminders only trigger when enabled with data", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 28, 9, 0, 0)); // Monday
    var store = new AnchorStore(new AnchorPaths(NewRoot("review-store")));
    var svc = new AnchorService(store, () => clock.Now);
    Eq(null, svc.PendingWeeklyReview(clock.Now)); // review switch off by default
    svc.UpdateConfig(c => c.Ai.ReviewEnabled = true);
    Eq(null, svc.PendingWeeklyReview(clock.Now)); // enabled but no usage file last week

    store.SaveUsage(new DailyUsage { Date = "2026-12-21", AppSeconds = new() { ["steam.exe"] = 300 } });
    var weekStart = svc.PendingWeeklyReview(clock.Now);
    True(weekStart == new DateTime(2026, 12, 21));
    False(svc.WeeklyReviewReminderShown(weekStart!.Value));
    svc.MarkWeeklyReviewReminderShown(weekStart.Value);
    True(svc.WeeklyReviewReminderShown(weekStart.Value));
    Eq(weekStart, svc.PendingWeeklyReview(clock.Now)); // marker suppresses tray toast, not the banner

    var review = new SavedReview
    {
        Kind = "week", PeriodStart = weekStart.Value, PeriodEnd = weekStart.Value.AddDays(6), PeriodLabel = "2026-12-21 至 2026-12-27",
        GeneratedAt = clock.Now, Model = "demo", Summary = "总体不错。", Highlights = new() { "Steam 下降" },
        Improvements = new() { "夜间解锁偏多" }, UnlockReasons = "理由具体。",
        Suggestions = new()
        {
            new ReviewSuggestion { Kind = "app_limit", Target = "app:steam.exe", Name = "Steam", CurrentMinutes = 30, SuggestedMinutes = 20, Reason = "少一点" },
        },
    };
    svc.SaveReview(review);
    var loaded = svc.LoadReview("week", weekStart.Value);
    True(loaded is not null);
    Eq("总体不错。", loaded!.Summary);
    Eq("Steam 下降", loaded.Highlights[0]);
    Eq(20, loaded.Suggestions[0].SuggestedMinutes);
    False(loaded.Suggestions[0].Applied);
    Eq(null, svc.PendingWeeklyReview(clock.Now)); // a saved review clears the pending state

    review.Suggestions[0].Applied = true;
    svc.SaveReview(review);
    True(svc.LoadReview("week", weekStart.Value)!.Suggestions[0].Applied);
    Eq(null, svc.LoadReview("week", new DateTime(2026, 12, 28)));
    Eq(null, svc.LoadReview("bad-kind", weekStart.Value));
    Eq(null, svc.LoadReview("month", weekStart.Value));

    // The independent switch survives a restart and does not depend on the unlock judge switch.
    var reopened = new AnchorService(new AnchorStore(new AnchorPaths(store.Paths.RootDir)), () => clock.Now);
    True(reopened.Config.Ai.ReviewEnabled);
    False(reopened.Config.Ai.Enabled);
});

Test("disabled child site rules do not shadow enabled parents and category lookup uses the effective bucket", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "site-rule-shadow");
    svc.UpdateConfig(c =>
    {
        c.AppRules.Clear();
        c.SiteRules.Clear();
        c.UsageCategories = new List<string> { "娱乐" };
        c.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["娱乐"] = 1 };
        c.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["site:youtube.com"] = "娱乐",
        };
        c.SiteRules.Add(new SiteRule
        {
            Domain = "youtube.com", DisplayName = "YouTube", Enabled = true, DailyLimitMinutes = 30,
        });
        c.SiteRules.Add(new SiteRule
        {
            Domain = "live.youtube.com", DisplayName = "YouTube Live", Enabled = false, DailyLimitMinutes = 30,
        });
    });
    var cfg = svc.Config;
    var match = RuleEvaluator.FindSiteRule(cfg, "live.youtube.com");
    True(match is not null);
    Eq("youtube.com", RuleEvaluator.NormalizeDomain(match!.Domain));
    True(RuleEvaluator.FindSiteRule(cfg, "live.youtube.com")!.Enabled);
    Eq("娱乐", RuleEvaluator.GetCategoryForService(cfg, "site:live.youtube.com"));

    // The heartbeat is attributed to the parent rule's bucket and the category check sees it.
    var decision = svc.HeartbeatSite("live.youtube.com", 5);
    True(decision.Allowed);
    Eq("site:youtube.com", decision.Target);
    Eq(5, svc.Usage.SiteSeconds["youtube.com"]);
    svc.Usage.SiteSeconds["youtube.com"] = 60;
    decision = svc.GetSiteDecision("live.youtube.com");
    False(decision.Allowed);
    Eq(DecisionCode.CategoryLimitReached, decision.Code);
    Eq("site:youtube.com", decision.Target);

    // Only a disabled parent rule: the subdomain still resolves to the parent bucket/category.
    svc.UpdateConfig(c =>
    {
        c.SiteRules.RemoveAll(r => RuleEvaluator.NormalizeDomain(r.Domain) == "live.youtube.com");
        foreach (var rule in c.SiteRules) rule.Enabled = false;
    });
    decision = svc.GetSiteDecision("live.youtube.com");
    False(decision.Allowed);
    Eq(DecisionCode.CategoryLimitReached, decision.Code);
    Eq("site:youtube.com", decision.Target);

    // No rule at all: a parent site: category still covers its subdomains.
    svc.UpdateConfig(c => c.SiteRules.Clear());
    svc.Usage.SiteSeconds.Clear();
    svc.Usage.SiteSeconds["live.youtube.com"] = 60;
    decision = svc.GetSiteDecision("live.youtube.com");
    False(decision.Allowed);
    Eq(DecisionCode.CategoryLimitReached, decision.Code);
    Eq("娱乐", RuleEvaluator.GetCategoryForService(svc.Config, "site:live.youtube.com"));
    var row = RuleEvaluator.BuildServiceUsage(svc.Config, svc.Usage)
        .Single(r => r.ServiceId == "site:live.youtube.com");
    Eq("娱乐", row.Category);
});

Test("a second unlock extends the remaining active grant instead of shrinking it", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "unlock-extend");
    svc.UpdateConfig(c =>
    {
        c.UnlockTicketsPerDay = 3;
        c.UnlockWaitSeconds = 0;
        c.UnlockDurationMinutes = 30;
    });
    EnableSite(svc, "youtube.com", "YouTube", 1);
    True(svc.StartUnlock("site:youtube.com").Success);
    var first = svc.CompleteUnlockWithoutAi("site:youtube.com", "先看三十分钟课程，按计划结束。");
    True(first.Success);
    Eq(new DateTime(2026, 12, 27, 10, 30, 0), first.UnlockUntil);

    clock.Now = clock.Now.AddMinutes(20);
    svc.UpdateConfig(c => c.UnlockDurationMinutes = 5);
    True(svc.StartUnlock("site:youtube.com").Success);
    var second = svc.CompleteUnlockWithoutAi("site:youtube.com", "再看五分钟，收个尾。");
    True(second.Success);
    Eq(5, second.DurationMinutes);
    Eq(new DateTime(2026, 12, 27, 10, 35, 0), second.UnlockUntil);
    var decision = svc.GetSiteDecision("youtube.com");
    True(decision.ActiveUnlock);
    Eq(second.UnlockUntil, decision.UnlockUntil!.Value);
    Eq(1, svc.TicketsRemaining);
});

Test("a started unlock attempt expires after ten minutes so old local calls cannot skip the pause", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var svc = NewService(clock, "unlock-expiry");
    svc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    True(svc.StartUnlock("site:youtube.com").Success);
    True(svc.HasActiveUnlockAttempt("site:youtube.com"));
    clock.Now = clock.Now.AddMinutes(11);
    False(svc.HasActiveUnlockAttempt("site:youtube.com"));
    var stale = svc.CompleteUnlockWithoutAi("site:youtube.com", "早就点过开始，现在才回来。");
    False(stale.Success);
    True(stale.Error!.Contains("过期"));
    Eq(2, svc.TicketsRemaining);

    True(svc.StartUnlock("site:youtube.com").Success);
    var fresh = svc.CompleteUnlockWithoutAi("site:youtube.com", "重新点开始，等完再解锁。");
    True(fresh.Success);
    Eq(1, svc.TicketsRemaining);
    Eq(clock.Now.AddMinutes(15), fresh.UnlockUntil);
});

Test("concurrent AI negotiations are limited per target and globally", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var judge = new FakeAiJudge();
    var svc = NewService(clock, "ai-concurrency", judge);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 5; });
    EnableAi(svc);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    EnableSite(svc, "douyin.com", "抖音", 1);
    EnableSite(svc, "bilibili.com", "哔哩哔哩", 1);
    foreach (var host in new[] { "youtube.com", "douyin.com", "bilibili.com" })
    {
        for (var i = 0; i < 12; i++) svc.HeartbeatSite(host, 5);
        True(svc.StartUnlock("site:" + host).Success);
    }

    var pending = new Dictionary<string, TaskCompletionSource<AiVerdict>>();
    judge.Handler = request =>
    {
        var tcs = new TaskCompletionSource<AiVerdict>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[request.TargetKey] = tcs;
        return tcs.Task;
    };
    var first = svc.NegotiateAsync("site:youtube.com", "要查课程资料，大概 5 分钟。");
    var sameTarget = svc.NegotiateAsync("site:youtube.com", "要查课程资料，大概 5 分钟。").GetAwaiter().GetResult();
    False(sameTarget.Success);
    True(sameTarget.Error!.Contains("还在等待"));
    var second = svc.NegotiateAsync("site:douyin.com", "要查课程资料，大概 5 分钟。");
    var third = svc.NegotiateAsync("site:bilibili.com", "要查课程资料，大概 5 分钟。").GetAwaiter().GetResult();
    False(third.Success);
    True(third.Error!.Contains("同时"));
    Eq(2, judge.Calls.Count); // rejected calls never reached the model
    True(pending.ContainsKey("site:youtube.com"));
    True(pending.ContainsKey("site:douyin.com"));

    pending["site:youtube.com"].SetResult(ApprovedVerdict("可以。", 5));
    pending["site:douyin.com"].SetResult(ApprovedVerdict("可以。", 5));
    var r1 = first.GetAwaiter().GetResult();
    var r2 = second.GetAwaiter().GetResult();
    True(r1.Success);
    True(r2.Success);

    judge.Handler = _ => Task.FromResult(ApprovedVerdict("可以。", 5));
    var after = svc.NegotiateAsync("site:bilibili.com", "要查课程资料，大概 5 分钟。").GetAwaiter().GetResult();
    True(after.Success); // both per-target and global slots were released
    Eq(1, after.Round);
    Eq(3, judge.Calls.Count);
});

Test("loosening settings wait for cooldown while tightening applies now and pending survives restart", () =>
{
    var root = NewRoot("cooldown");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now, relaxationCooldown: TimeSpan.FromMinutes(15), monotonicMs: () => mono);
    Eq(15, svc.Config.UnlockDurationMinutes);
    False(svc.UpdateConfig(c => c.UnlockDurationMinutes = 30)); // loosening is queued
    Eq(15, svc.Config.UnlockDurationMinutes);
    True(svc.HasPendingRelaxation);
    Eq(900, svc.PendingRelaxationSecondsRemaining);

    // Tightening takes effect at once. The queued loosening no longer weakens anything, so it is dropped.
    True(svc.UpdateConfig(c => c.UnlockDurationMinutes = 5));
    Eq(5, svc.Config.UnlockDurationMinutes);
    False(svc.HasPendingRelaxation);
    mono += 14 * 60 * 1000;
    svc.ApplyPendingRelaxationIfDue();
    Eq(5, svc.Config.UnlockDurationMinutes);
    mono += 61 * 1000;
    svc.ApplyPendingRelaxationIfDue();
    Eq(5, svc.Config.UnlockDurationMinutes);
    False(svc.HasPendingRelaxation);

    // A pending loosening survives a restart and continues its remaining wall time.
    False(svc.UpdateConfig(c => c.UnlockTicketsPerDay = 10));
    Eq(2, svc.Config.UnlockTicketsPerDay);
    clock.Now = clock.Now.AddMinutes(5);
    mono += 5 * 60 * 1000;
    var restartedStore = new AnchorStore(new AnchorPaths(root));
    var restarted = new AnchorService(restartedStore, () => clock.Now, relaxationCooldown: TimeSpan.FromMinutes(15), monotonicMs: () => mono);
    Eq(2, restarted.Config.UnlockTicketsPerDay);
    True(restarted.HasPendingRelaxation);
    clock.Now = clock.Now.AddMinutes(11);
    mono += 11 * 60 * 1000;
    restarted.ApplyPendingRelaxationIfDue();
    Eq(10, restarted.Config.UnlockTicketsPerDay);
    False(restarted.HasPendingRelaxation);

    // Cancelling a pending loosening applies nothing and leaves the current setting intact.
    False(restarted.UpdateConfig(c => c.UnlockWaitSeconds = 0));
    True(restarted.HasPendingRelaxation);
    True(restarted.CancelPendingRelaxation());
    False(restarted.HasPendingRelaxation);
    Eq(60, restarted.Config.UnlockWaitSeconds);
    False(File.Exists(restartedStore.Paths.PendingConfigFile));
});

Test("cooldown merges only changed fields and never replays the UI closure", () =>
{
    var root = NewRoot("cooldown-merge");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now, relaxationCooldown: TimeSpan.FromMinutes(15), monotonicMs: () => mono);
    True(svc.UpdateConfig(c => c.AppRules.Add(new AppRule { Id = "rule-r", ProcessName = "r.exe", Enabled = true, DailyLimitMinutes = 60 })));

    // Queue deletion of R, then tighten R while it is queued. The tightening must cancel the deletion.
    False(svc.UpdateConfig(c => c.AppRules.RemoveAll(r => r.Id == "rule-r")));
    True(svc.Config.AppRules.Any(r => r.Id == "rule-r"));
    True(svc.UpdateConfig(c => c.AppRules.First(r => r.Id == "rule-r").DailyLimitMinutes = 30));
    Eq(30, svc.Config.AppRules.Single(r => r.Id == "rule-r").DailyLimitMinutes);
    False(svc.HasPendingRelaxation);

    // Queue more tickets, then change only the duration (a tightening). The stale form's ticket
    // value must not overwrite the queued ticket increase.
    False(svc.UpdateConfig(c => c.UnlockTicketsPerDay = 10));
    True(svc.UpdateConfig(c => c.UnlockDurationMinutes = 5));
    Eq(2, svc.Config.UnlockTicketsPerDay);
    Eq(5, svc.Config.UnlockDurationMinutes);
    True(svc.HasPendingRelaxation);
    mono += 15 * 60 * 1000;
    svc.ApplyPendingRelaxationIfDue();
    Eq(10, svc.Config.UnlockTicketsPerDay);
    Eq(5, svc.Config.UnlockDurationMinutes);
});

Test("a queued category deletion does not turn a later successful rename into a false UI error", () =>
{
    var root = NewRoot("cooldown-category-rename");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var store = new AnchorStore(new AnchorPaths(root));
    var cfg = AnchorConfig.CreateDefault();
    cfg.UsageCategories = new List<string> { "娱乐", "工作" };
    cfg.CategoryLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["娱乐"] = 60 };
    cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["app:msedge.exe"] = "娱乐" };
    store.SaveConfig(cfg);
    var svc = new AnchorService(store, () => clock.Now, relaxationCooldown: TimeSpan.FromMinutes(15), monotonicMs: () => mono);

    var deleted = false;
    var affected = 0;
    var error = "";
    False(svc.UpdateConfig(c => deleted = RuleEvaluator.TryDeleteCategory(c, "娱乐", out affected, out error)));
    True(deleted);
    Eq("", error);

    var renamed = false;
    var applied = svc.UpdateConfig(c => renamed = RuleEvaluator.TryRenameCategory(c, "娱乐", "休闲", out error));
    True(renamed);
    // Renaming moves a category-limit key, which the conservative policy cannot prove is neutral,
    // so it may be queued. The important regression is that the UI callback still reports success.
    False(applied);
    Eq("", error);
    True(svc.Config.UsageCategories.Contains("娱乐"));
    mono += 15 * 60 * 1000;
    svc.ApplyPendingRelaxationIfDue();
    True(svc.Config.UsageCategories.Contains("休闲"));
    False(svc.Config.UsageCategories.Contains("娱乐"));
    True(svc.Config.ServiceCategories["app:msedge.exe"] == "休闲");
});

Test("the relaxation policy notices prompt, limit, night, category and AI loosening", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.AppRules.Add(new AppRule { ProcessName = "steam.exe", Enabled = true, DailyLimitMinutes = 60 });
    cfg.SiteRules.Add(new SiteRule { Domain = "youtube.com", Enabled = true, DailyLimitMinutes = 30 });
    cfg.NightLock.Enabled = true;
    cfg.NightLock.Start = "00:00";
    cfg.NightLock.End = "07:00";
    cfg.NightLock.ScopeAll = true;
    cfg.NightLock.IncludeRuleless = true;
    cfg.CategoryLimits["娱乐"] = 60;
    cfg.ServiceCategories["app:msedge.exe"] = "娱乐";
    cfg.ServiceCategories["app:other.exe"] = "学习";
    cfg.Ai.Enabled = true;
    static AnchorConfig Clone(AnchorConfig c) => JsonSerializer.Deserialize<AnchorConfig>(JsonSerializer.Serialize(c))!;

    var c = Clone(cfg); c.UnlockTicketsPerDay = 3; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.UnlockTicketsPerDay = 0; False(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.UnlockWaitSeconds = 10; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.UnlockDurationMinutes = 30; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.UnlockDurationMinutes = 5; False(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules[0].Enabled = false; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules[0].DailyLimitMinutes = 90; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules[0].DailyLimitMinutes = 30; False(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules[0].DailyLimitMinutes = 0; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules.Clear(); True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.SiteRules.Clear(); True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.NightLock.Enabled = false; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.NightLock.End = "06:00"; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.NightLock.Start = "22:00"; c.NightLock.End = "07:00"; False(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.NightLock.ScopeAll = false; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.NightLock.IncludeRuleless = false; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.Ai.Enabled = false; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.Ai.AllowWhenUnavailable = true; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.CategoryLimits["娱乐"] = 90; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.CategoryLimits["娱乐"] = 30; False(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.ServiceCategories["app:msedge.exe"] = "工作"; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.ServiceCategories.Remove("app:other.exe"); True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules[0].ProcessName = "other.exe"; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.Ai.Endpoint = "https://permissive.example.test/v1/chat/completions"; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.Ai.Model = "permissive-model"; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.Ai.ApiKey = "sk-different-key"; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AutoStart = false; c.AutoStart = false; // baseline AutoStart is false
    cfg.AutoStart = true;
    c = Clone(cfg); c.AutoStart = false; True(ConfigChangePolicy.IsLoosening(cfg, c));
    cfg.AutoStart = false;
    c = Clone(cfg); c.Ai.FallbackUnlockMinutes = 20; True(ConfigChangePolicy.IsLoosening(cfg, c));
    c = Clone(cfg); c.AppRules.Add(new AppRule { ProcessName = "game.exe", Enabled = false }); True(ConfigChangePolicy.IsLoosening(cfg, c));
});

Test("browser-attributed website time is deducted from the same browser category only", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "娱乐", "工作" };
    cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["app:chrome.exe"] = "工作",
        ["app:firefox.exe"] = "娱乐",
        ["site:youtube.com"] = "娱乐",
    };
    var usage = new DailyUsage
    {
        Date = "2026-12-27",
        AppSeconds = new() { ["chrome.exe"] = 1200, ["firefox.exe"] = 600 },
        SiteSeconds = new() { ["youtube.com"] = 600 },
        BrowserSiteSeconds = new() { ["firefox.exe|youtube.com"] = 600 },
    };
    var categories = RuleEvaluator.BuildCategoryUsage(cfg, usage);
    Eq(1200, categories.Single(c => c.Name == "工作").UsedSeconds); // Chrome's work time must not be cut
    Eq(600, categories.Single(c => c.Name == "娱乐").UsedSeconds);  // Firefox's site time does not double count
    Eq(1800, categories.Sum(c => c.UsedSeconds));

    // Old files without browser attribution still produce the previous aggregate fallback.
    var legacy = new DailyUsage
    {
        Date = "2026-12-27",
        AppSeconds = new() { ["chrome.exe"] = 1200, ["firefox.exe"] = 600 },
        SiteSeconds = new() { ["youtube.com"] = 600 },
    };
    var legacyCategories = RuleEvaluator.BuildCategoryUsage(cfg, legacy);
    Eq(1800, legacyCategories.Sum(c => c.UsedSeconds));
});

Test("excess audible website time is not shifted onto another browser's category", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.UsageCategories = new List<string> { "社交", "娱乐", "其他" };
    cfg.ServiceCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["app:chrome.exe"] = "社交",
        ["app:msedge.exe"] = "其他",
        ["site:youtube.com"] = "娱乐",
    };
    var usage = new DailyUsage
    {
        Date = "2026-12-27",
        AppSeconds = new() { ["chrome.exe"] = 1000, ["msedge.exe"] = 500 },
        SiteSeconds = new() { ["youtube.com"] = 700 },
        BrowserSiteSeconds = new() { ["msedge.exe|youtube.com"] = 700 },
    };
    var categories = RuleEvaluator.BuildCategoryUsage(cfg, usage);
    Eq(1000, categories.Single(c => c.Name == "社交").UsedSeconds); // Chrome's unrelated time is untouched
    Eq(700, categories.Single(c => c.Name == "娱乐").UsedSeconds);
    False(categories.Any(c => c.Name == "其他" && c.UsedSeconds > 0)); // Edge's 500s app time is fully deducted, excess is not moved
});

Test("unclassified merged groups keep their website seconds and browser detection covers forks", () =>
{
    var cfg = AnchorConfig.CreateDefault();
    cfg.AppRules.Clear();
    cfg.SiteRules.Clear();
    cfg.AppRules.Add(new AppRule { ProcessName = "bilibili.exe", Enabled = true, DailyLimitMinutes = 60, ServiceGroup = "bili" });
    cfg.SiteRules.Add(new SiteRule { Domain = "bilibili.com", Enabled = true, DailyLimitMinutes = 60, ServiceGroup = "bili" });
    var usage = new DailyUsage
    {
        Date = "2026-12-27",
        AppSeconds = new() { ["bilibili.exe"] = 300 },
        SiteSeconds = new() { ["bilibili.com"] = 200 },
    };
    var categories = RuleEvaluator.BuildCategoryUsage(cfg, usage);
    Eq(500, categories.Single(c => c.Name == "未分类").UsedSeconds);
    True(UsageDisplay.IsBrowserProcess("app:zen.exe"));
    True(UsageDisplay.IsBrowserProcess("app:ungoogled-chromium.exe"));
    True(UsageDisplay.IsBrowserProcess("app:opera-beta.exe"));
    False(UsageDisplay.IsBrowserProcess("app:chromedriver.exe"));
    False(UsageDisplay.IsBrowserProcess("app:some-browser.exe"));
    False(UsageDisplay.IsBrowserProcess("app:code.exe"));
});

Test("unlock waits and grants follow the monotonic clock when the wall clock jumps", () =>
{
    var root = NewRoot("monotonic-unlock");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var svc = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now, monotonicMs: () => mono);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 60; c.UnlockTicketsPerDay = 2; });
    var started = svc.StartUnlock("site:youtube.com");
    True(started.Success);

    // Moving the wall clock forward must not skip the 60-second wait.
    clock.Now = clock.Now.AddHours(1);
    var early = svc.CompleteUnlockWithoutAi("site:youtube.com", "看一个课程视频，十分钟。");
    False(early.Success);
    True(early.Error!.Contains("还差"));
    mono += 60_000;
    var unlocked = svc.CompleteUnlockWithoutAi("site:youtube.com", "看一个课程视频，十分钟。");
    True(unlocked.Success);
    Eq(15, unlocked.DurationMinutes);
    Eq(1, svc.TicketsRemaining);

    // Moving the wall clock back must not instantly expire or extend the running grant.
    clock.Now = clock.Now.AddHours(-1);
    var grant = svc.Usage.UnlockGrants["site:youtube.com"];
    True(Math.Abs((grant - clock.Now).TotalMinutes - 15) < 0.1);
    mono += 15 * 60 * 1000;
    False(svc.Usage.UnlockGrants.ContainsKey("site:youtube.com"));
});

Test("moving the clock back a day drops grants instead of granting free future time", () =>
{
    var root = NewRoot("clock-rollback");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var svc = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now, monotonicMs: () => mono);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 2; });
    True(svc.StartUnlock("site:youtube.com").Success);
    True(svc.CompleteUnlockWithoutAi("site:youtube.com", "看一个课程视频，十分钟。").Success);
    Eq(1, svc.TicketsRemaining);

    // Use a ticket on the next day, then move the wall clock back to the previous day.
    clock.Now = new DateTime(2026, 12, 28, 10, 0, 0);
    _ = svc.Usage; // normal forward rollover; the earlier active grant carries over
    True(svc.StartUnlock("site:youtube.com").Success);
    True(svc.CompleteUnlockWithoutAi("site:youtube.com", "看一个课程视频，十分钟。").Success);
    Eq(1, svc.TicketsRemaining);
    clock.Now = new DateTime(2026, 12, 27, 10, 1, 0);
    Eq(0, svc.Usage.UnlockGrants.Count);
    Eq(1, svc.TicketsRemaining); // today's earlier ticket is still spent, and no free grant appears
});

Test("moving to an empty past day and back cannot carry a fresh past-day grant into today", () =>
{
    var root = NewRoot("clock-past-day");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var svc = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now, monotonicMs: () => mono);
    EnableSite(svc, "youtube.com", "YouTube", 1);
    svc.UpdateConfig(c => { c.UnlockWaitSeconds = 0; c.UnlockTicketsPerDay = 2; });

    clock.Now = new DateTime(2026, 12, 25, 10, 0, 0); // no usage file for this day
    True(svc.Usage.Backdated);
    True(svc.StartUnlock("site:youtube.com").Success);
    True(svc.CompleteUnlockWithoutAi("site:youtube.com", "查一条资料，五分钟够。").Success);
    Eq(1, svc.TicketsRemaining);

    clock.Now = new DateTime(2026, 12, 27, 10, 1, 0);
    Eq(0, svc.Usage.UnlockGrants.Count);
    Eq(2, svc.TicketsRemaining);
    False(svc.Usage.Backdated);
});

Test("a same-boot restart keeps monotonic cooldown and grant deadlines despite a wall-clock jump", () =>
{
    var root = NewRoot("monotonic-restart-cooldown");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var mono = 0L;
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now, relaxationCooldown: TimeSpan.FromMinutes(15), monotonicMs: () => mono);
    False(svc.UpdateConfig(c => c.UnlockDurationMinutes = 30)); // queued loosening
    True(svc.HasPendingRelaxation);

    // Simulate process restart 2 real minutes later, with the wall clock moved forward an hour.
    mono = 2 * 60 * 1000;
    clock.Now = clock.Now.AddHours(1);
    var restarted = new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now,
        relaxationCooldown: TimeSpan.FromMinutes(15), monotonicMs: () => mono);
    Eq(15, restarted.Config.UnlockDurationMinutes);
    True(restarted.HasPendingRelaxation);
    restarted.ApplyPendingRelaxationIfDue();
    Eq(15, restarted.Config.UnlockDurationMinutes);
    mono = 16 * 60 * 1000;
    restarted.ApplyPendingRelaxationIfDue();
    Eq(30, restarted.Config.UnlockDurationMinutes);

    // Grants also use the persisted monotonic deadline after a same-boot restart.
    var grantRoot = NewRoot("monotonic-restart-grant");
    var grantClock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var grantMono = 0L;
    var grantStore = new AnchorStore(new AnchorPaths(grantRoot));
    var grantSvc = new AnchorService(grantStore, () => grantClock.Now, monotonicMs: () => grantMono);
    EnableSite(grantSvc, "youtube.com", "YouTube", 1);
    grantSvc.UpdateConfig(c => c.UnlockWaitSeconds = 0);
    True(grantSvc.StartUnlock("site:youtube.com").Success);
    True(grantSvc.CompleteUnlockWithoutAi("site:youtube.com", "查一条资料，五分钟够。").Success);
    grantMono = 5 * 60 * 1000;
    grantClock.Now = grantClock.Now.AddHours(-2); // wall moved back two hours after a 5-minute real wait
    var grantRestarted = new AnchorService(new AnchorStore(new AnchorPaths(grantRoot)), () => grantClock.Now, monotonicMs: () => grantMono);
    var grant = grantRestarted.Usage.UnlockGrants["site:youtube.com"];
    True(Math.Abs((grant - grantClock.Now).TotalMinutes - 10) < 0.1);
});

Test("read-only history never restores a deleted usage file from its backup", () =>
{
    var root = NewRoot("usage-readonly-history");
    var store = new AnchorStore(new AnchorPaths(root));
    var date = "2026-12-27";
    store.SaveUsage(new DailyUsage { Date = date, AppSeconds = new() { ["steam.exe"] = 300 } });
    var usageFile = store.Paths.UsageFile(date);
    var backupFile = store.Paths.UsageBackupFile(date);
    File.Delete(usageFile);
    True(File.Exists(backupFile));
    var svc = new AnchorService(store, () => new DateTime(2026, 12, 28, 10, 0, 0));
    True(svc.GetUsageForDate(new DateTime(2026, 12, 27)) is null);
    False(File.Exists(usageFile));
    Eq(0, svc.GetUnlockRecords(new DateTime(2026, 12, 27), new DateTime(2026, 12, 27)).Count);
    False(File.Exists(usageFile));
    Eq(0, svc.GetAllUnlockRecords().Count);
    False(File.Exists(usageFile));
});

Test("a write-blocked usage date never overwrites a readable but corrupt file", () =>
{
    var root = NewRoot("usage-blocked-corrupt");
    var store = new AnchorStore(new AnchorPaths(root));
    var date = "2026-12-27";
    store.SaveUsage(new DailyUsage { Date = date, AppSeconds = new() { ["steam.exe"] = 300 } });
    var path = store.Paths.UsageFile(date);
    var blocked = new AnchorStore(new AnchorPaths(root));
    using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var loaded = blocked.LoadUsage(date);
        True(loaded is not null); // read error marks this date write-blocked and falls back to last-good
    }
    File.WriteAllText(path, "{ broken");
    False(blocked.SaveUsage(new DailyUsage { Date = date, AppSeconds = new() { ["steam.exe"] = 999 } }));
    Eq("{ broken", File.ReadAllText(path));
});

Test("FlushUsage retries a failed write even when no new usage revision arrived", () =>
{
    var root = NewRoot("usage-flush-retry");
    var clock = new Clock(new DateTime(2026, 12, 27, 10, 0, 0));
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    var path = store.Paths.UsageFile(svc.Usage.Date);
    var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    svc.RecordAppTick("steam.exe", 3);
    var release = Task.Run(async () =>
    {
        await Task.Delay(60);
        hold.Dispose();
    });
    svc.FlushUsage();
    release.Wait(2000);
    var reopened = new AnchorStore(new AnchorPaths(root)).LoadUsage(svc.Usage.Date);
    True(reopened is not null);
    True(reopened!.AppSeconds["steam.exe"] >= 3);
});

Test("a failed old-day save before midnight is retried after rollover", () =>
{
    var root = NewRoot("usage-rollover-retry");
    var clock = new Clock(new DateTime(2026, 12, 27, 23, 59, 0));
    var store = new AnchorStore(new AnchorPaths(root));
    var svc = new AnchorService(store, () => clock.Now);
    var day1 = svc.Usage.Date;
    var path = store.Paths.UsageFile(day1);
    var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    svc.RecordAppTick("steam.exe", 5);
    clock.Now = new DateTime(2026, 12, 28, 0, 1, 0);
    _ = svc.Usage; // rollover defers the old-day snapshot when its file cannot be replaced
    hold.Dispose();
    svc.FlushUsage();
    var reopened = new AnchorStore(new AnchorPaths(root)).LoadUsage(day1);
    True(reopened is not null);
    True(reopened!.AppSeconds["steam.exe"] >= 5);
});

Test("non-loopback plaintext AI endpoints are refused even when config is edited directly", () =>
{
    var handler = new StubHttpHandler(_ => "{}");
    var http = new HttpClient(handler);
    var cfg = new AiJudgeConfig
    {
        Enabled = true, Endpoint = "http://ai.example.test/v1/chat/completions",
        Model = "test-model", ApiKey = "sk-test-key", TimeoutSeconds = 2,
    };
    var judge = new OpenAiCompatibleJudge(http);
    var verdict = judge.JudgeAsync(new AiJudgeRequest { Settings = cfg, Reason = "查资料", MaxGrantMinutes = 5 }).GetAwaiter().GetResult();
    False(verdict.Available);
    True(verdict.Error!.Contains("https"));
    var test = judge.TestConnectionAsync(cfg).GetAwaiter().GetResult();
    False(test.Success);
    True(test.Error.Contains("https"));
    var reviewer = new OpenAiCompatibleReviewer(http);
    var review = reviewer.ReviewAsync(new AiReviewRequest { Settings = cfg }).GetAwaiter().GetResult();
    False(review.Available);
    True(review.Error.Contains("https"));
    True(handler.LastRequest is null); // nothing, including the API key, was sent
    True(OpenAiCompatibleJudge.IsAllowedEndpoint(new Uri("http://127.0.0.1:11434/v1/chat/completions")));
    True(OpenAiCompatibleJudge.IsAllowedEndpoint(new Uri("https://api.deepseek.com/chat/completions")));
    False(OpenAiCompatibleJudge.IsAllowedEndpoint(new Uri("http://192.168.1.10/v1/chat/completions")));
});

Test("a night-scope site selection covers its subdomains and can be unlocked", () =>
{
    var clock = new Clock(new DateTime(2026, 12, 27, 1, 0, 0));
    var svc = NewService(clock, "night-scope-subdomain");
    svc.UpdateConfig(c =>
    {
        c.AppRules.Clear();
        c.SiteRules.Clear();
        c.UnlockWaitSeconds = 0;
        c.NightLock.Enabled = true;
        c.NightLock.Start = "00:00";
        c.NightLock.End = "07:00";
        c.NightLock.ScopeAll = false;
        c.NightLock.ScopeCategories.Clear();
        c.NightLock.ScopeTargets = new List<string> { "site:example.com" };
        c.NightLock.IncludeRuleless = true;
    });
    var blocked = svc.GetSiteDecision("m.example.com");
    False(blocked.Allowed);
    Eq(DecisionCode.NightBlocked, blocked.Code);
    True(svc.StartUnlock("site:m.example.com").Success);
    var unlocked = svc.CompleteUnlockWithoutAi("site:m.example.com", "临时查一条资料，十分钟够用。");
    True(unlocked.Success);
    True(svc.GetSiteDecision("m.example.com").Allowed);
});

// ---------- runner ----------
foreach (var (name, run) in tests)
{
    try
    {
        run();
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}");
        Console.WriteLine($"        {ex.Message}");
    }
}
Console.WriteLine();
Console.WriteLine($"  {passed} passed, {failed} failed, {tests.Count} total");
try { Directory.Delete(baseDir, recursive: true); } catch { /* best effort */ }
return failed == 0 ? 0 : 1;

// ---------- tiny assertion kit ----------
static void Eq<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"expected <{expected}> but got <{actual}>");
}
static void True(bool condition)
{
    if (!condition) throw new Exception("expected true but got false");
}
static void False(bool condition) => True(!condition);

sealed class Clock
{
    public Clock(DateTime now) => Now = now;
    public DateTime Now { get; set; }
}

sealed class FakeAiJudge : IAiJudge
{
    public Func<AiJudgeRequest, Task<AiVerdict>> Handler { get; set; } =
        _ => Task.FromResult(new AiVerdict { Available = true, Approved = true, Minutes = 5, Comment = "合理。" });

    public List<AiJudgeRequest> Calls { get; } = new();

    public void Respond(AiVerdict verdict) => Handler = _ => Task.FromResult(verdict);

    public Task<AiVerdict> JudgeAsync(AiJudgeRequest request, CancellationToken cancellationToken = default)
    {
        Calls.Add(request);
        return Handler(request);
    }
}

sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> _responder;

    public HttpRequestMessage? LastRequest { get; private set; }
    public string? LastBody { get; private set; }
    public string? LastAuthorization { get; private set; }

    public StubHttpHandler(Func<string, string> bodyResponder)
        : this((_, body, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(bodyResponder(body ?? ""), Encoding.UTF8, "application/json"),
        }))
    {
    }

    public StubHttpHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> responder)
        => _responder = responder;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        LastAuthorization = request.Headers.Authorization?.ToString();
        LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return await _responder(request, LastBody, cancellationToken);
    }
}

sealed class SyncProgress : IProgress<double>
{
    public List<double> Values { get; } = new();
    public void Report(double value) => Values.Add(value);
}
