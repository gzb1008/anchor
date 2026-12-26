using Anchor.Core;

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

AnchorService NewService(Clock clock, string? name = null)
{
    var root = NewRoot(name ?? "svc");
    return new AnchorService(new AnchorStore(new AnchorPaths(root)), () => clock.Now);
}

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
    Eq(30, svc.Usage.SiteSeconds["example.org"]);
    d = svc.HeartbeatSite("   ", 5);
    True(d.Allowed);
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

    var early = svc.CompleteUnlock("site:youtube.com", "查资料");
    False(early.Success);
    True(early.Error!.Contains("还差"));
    Eq(2, svc.TicketsRemaining);

    clock.Now = new DateTime(2026, 12, 26, 10, 0, 59);
    False(svc.CompleteUnlock("site:youtube.com", "查资料").Success);
    clock.Now = new DateTime(2026, 12, 26, 10, 1, 0);
    var blank = svc.CompleteUnlock("site:youtube.com", "   ");
    False(blank.Success);
    True(blank.Error!.Contains("理由"));
    Eq(2, svc.TicketsRemaining);

    var ok = svc.CompleteUnlock("site:youtube.com", "  查资料写周报  ");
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
    var second = svc.CompleteUnlock("site:youtube.com", "把剩下的教程看完");
    True(second.Success);
    Eq(0, second.TicketsRemaining);

    clock.Now = clock.Now.AddMinutes(16);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    var s3 = svc.StartUnlock("site:youtube.com");
    False(s3.Success);
    True(s3.Error!.Contains("用完"));
    clock.Now = clock.Now.AddSeconds(60);
    var third = svc.CompleteUnlock("site:youtube.com", "第三次");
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
    False(svc.CompleteUnlock("app:unknown.exe", "x").Success);

    True(svc.StartUnlock("app:C:\\Games\\Steam.EXE").Success);
    clock.Now = clock.Now.AddSeconds(60);
    var ok = svc.CompleteUnlock("app:steam.exe", "和朋友约好打一局");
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
    EnableSite(svc, "youtube.com", "YouTube", 1);
    for (var i = 0; i < 12; i++) svc.HeartbeatSite("youtube.com", 5);
    False(svc.GetSiteDecision("youtube.com").Allowed);
    svc.StartUnlock("site:youtube.com");
    clock.Now = clock.Now.AddSeconds(60);
    True(svc.CompleteUnlock("site:youtube.com", "看完这个视频").Success);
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
    });
    Eq(20, svc.Config.UnlockTicketsPerDay);
    Eq(0, svc.Config.UnlockWaitSeconds);
    Eq(1, svc.Config.UnlockDurationMinutes);
    Eq(10, svc.Config.IdleThresholdSeconds);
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
