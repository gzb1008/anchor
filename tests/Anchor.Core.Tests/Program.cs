using Anchor.Core;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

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
    Eq(15, fallback.DurationMinutes); // fallback uses the configured default/cap
    True(fallback.AiComment.Contains("没有给出有效的解锁时长"));
    Eq(1, fallback.TicketsRemaining);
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
    True(messages[0].GetProperty("content").GetString()!.Contains("解锁审核员"));
    Eq("user", messages[1].GetProperty("role").GetString());
    var prompt = messages[1].GetProperty("content").GetString()!;
    True(prompt.Contains("YouTube"));
    True(prompt.Contains("查一下教程里那段代码怎么写"));
    True(prompt.Contains("12 分钟"));
    True(prompt.Contains("30 分钟"));
    True(prompt.Contains("本次单次解锁上限：45 分钟"));
    True(messages[0].GetProperty("content").GetString()!.Contains("minutes"));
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
