namespace Anchor.Core;

/// <summary>
/// Thread-safe facade over rules, local storage and the unlock-ticket state machine.
/// The clock is injectable so time-based behaviour is deterministic in tests.
/// </summary>
public sealed class AnchorService
{
    private readonly AnchorStore _store;
    private readonly Func<DateTime> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTime> _pendingUnlocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _blockStates = new(StringComparer.Ordinal);
    private AnchorConfig _config;
    private DailyUsage _usage;

    public AnchorService(AnchorStore store, Func<DateTime>? clock = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTime.Now);
        lock (_sync)
        {
            _config = _store.LoadConfig();
            var now = _clock();
            _usage = LoadOrCreateUsage(DateKey(now));
        }
    }

    /// <summary>
    /// Resolves where the app keeps its data. An explicit --data-dir / ANCHOR_DATA_DIR is used strictly.
    /// Otherwise: if a portable data folder was already created next to the exe, keep using it (so the
    /// location stays stable across launches); else prefer %LOCALAPPDATA%\Anchor; if that folder is not
    /// writable (locked-down or sandboxed environments), fall back to the portable "data" folder next to
    /// the executable. The chosen folder is verified with a real write before the app starts using it.
    /// </summary>
    public static AnchorService CreateDefault(Func<DateTime>? clock = null)
    {
        var overridden = Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
            return new AnchorService(new AnchorStore(new AnchorPaths(Path.GetFullPath(overridden))), clock);

        var portable = AnchorPaths.PortableRoot;
        var local = AnchorPaths.LocalAppDataRoot;
        var candidates = new List<string>();
        if (File.Exists(Path.Combine(portable, "config.json"))) candidates.Add(portable);
        if (!string.Equals(local, portable, StringComparison.OrdinalIgnoreCase)) candidates.Add(local);
        if (!candidates.Contains(portable, StringComparer.OrdinalIgnoreCase)) candidates.Add(portable);

        Exception? lastError = null;
        var tried = new List<string>();
        foreach (var candidate in candidates)
        {
            tried.Add(candidate);
            try
            {
                var store = new AnchorStore(new AnchorPaths(candidate));
                VerifyWritable(store.Paths.RootDir);
                VerifyWritable(store.Paths.UsageDir);
                return new AnchorService(store, clock);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            "锚点无法创建或写入数据目录。已尝试：\n" + string.Join("\n", tried) +
            "\n\n请确认当前用户对其中一个目录有写入权限，或用 --data-dir 指定一个可写目录。\n\n系统信息：" +
            (lastError?.Message ?? "未知错误"), lastError);
    }

    private static void VerifyWritable(string directory)
    {
        var probe = Path.Combine(directory, ".write-test-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(probe, "ok");
        try { File.Delete(probe); } catch { /* a leftover probe file is harmless */ }
    }

    public AnchorConfig Config { get { lock (_sync) return _config; } }
    public DailyUsage Usage { get { lock (_sync) { Rollover(_clock()); return _usage; } } }
    public string RootDir => _store.Paths.RootDir;
    public string? LoadWarning => _store.LastLoadWarning;
    public int ProcessIdleThresholdSeconds { get { lock (_sync) return _config.IdleThresholdSeconds; } }

    public DateTime Now { get { lock (_sync) return _clock(); } }

    public int TicketsRemaining
    {
        get { lock (_sync) { var now = _clock(); Rollover(now); return TicketsRemainingAt(now); } }
    }

    public void UpdateConfig(Action<AnchorConfig> mutate)
    {
        lock (_sync)
        {
            mutate(_config);
            _config.UnlockTicketsPerDay = Math.Clamp(_config.UnlockTicketsPerDay, 0, 20);
            _config.UnlockWaitSeconds = Math.Clamp(_config.UnlockWaitSeconds, 0, 3600);
            _config.UnlockDurationMinutes = Math.Clamp(_config.UnlockDurationMinutes, 1, 480);
            _config.IdleThresholdSeconds = Math.Clamp(_config.IdleThresholdSeconds, 10, 3600);
            _store.SaveConfig(_config);
        }
    }

    /// <summary>Adds active seconds to an application and evaluates its rule.</summary>
    public RuleDecision RecordAppTick(string processName, int seconds)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var p = RuleEvaluator.NormalizeProcessName(processName);
            if (p.Length == 0) return new RuleDecision { Allowed = true, Code = DecisionCode.Allowed };
            if (seconds > 0)
            {
                var add = Math.Clamp(seconds, 0, 5);
                _usage.AppSeconds[p] = GetSeconds(_usage.AppSeconds, p) + add;
                _store.SaveUsage(_usage);
            }
            return RuleEvaluator.EvaluateApp(_config, _usage, p, now);
        }
    }

    public RuleDecision GetAppDecision(string processName)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            return RuleEvaluator.EvaluateApp(_config, _usage, processName, now);
        }
    }

    public RuleDecision GetSiteDecision(string hostOrDomain)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            return RuleEvaluator.EvaluateSite(_config, _usage, hostOrDomain, now);
        }
    }

    /// <summary>
    /// Called by the browser extension roughly every few seconds. Seconds are clamped to 30 per
    /// heartbeat; time is attributed to the matched rule's canonical domain so subdomains share a quota.
    /// </summary>
    public RuleDecision HeartbeatSite(string hostOrDomain, int seconds)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var host = RuleEvaluator.NormalizeDomain(hostOrDomain);
            if (host.Length == 0 || host.Contains(' '))
                return new RuleDecision { Allowed = true, Code = DecisionCode.Allowed, Message = "无效域名" };

            var rule = RuleEvaluator.FindSiteRule(_config, host);
            var bucket = rule is not null ? RuleEvaluator.NormalizeDomain(rule.Domain) : host;
            if (seconds > 0 && bucket.Length > 0)
            {
                var add = Math.Clamp(seconds, 0, 30);
                _usage.SiteSeconds[bucket] = GetSeconds(_usage.SiteSeconds, bucket) + add;
                _store.SaveUsage(_usage);
            }

            var decision = RuleEvaluator.EvaluateSite(_config, _usage, host, now);
            NoteBlockStateLocked("site:" + bucket, !decision.Allowed, now);
            return decision;
        }
    }

    /// <summary>Tracks how many separate times protection kicked in today (transition-based).</summary>
    public void NoteBlockState(string target, bool blocked)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            NoteBlockStateLocked(target, blocked, now);
        }
    }

    public UnlockStartResult StartUnlock(string rawTarget)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var (target, _) = ResolveTargetLocked(rawTarget);
            if (target is null)
                return new UnlockStartResult { Success = false, Error = "找不到对应的规则，无法使用解锁券。" };

            var tickets = TicketsRemainingAt(now);
            if (tickets <= 0)
                return new UnlockStartResult { Success = false, Error = "今天的解锁券已经用完了，明天再来。", Target = target, TicketsRemaining = 0 };

            if (!_pendingUnlocks.TryGetValue(target, out var eligibleAt) || eligibleAt <= now.AddMinutes(-10))
            {
                eligibleAt = now.AddSeconds(_config.UnlockWaitSeconds);
                _pendingUnlocks[target] = eligibleAt;
            }

            return new UnlockStartResult
            {
                Success = true, Target = target, EligibleAt = eligibleAt,
                WaitSeconds = _config.UnlockWaitSeconds, TicketsRemaining = tickets,
            };
        }
    }

    public UnlockCompleteResult CompleteUnlock(string rawTarget, string reason)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var (target, ruleName) = ResolveTargetLocked(rawTarget);
            if (target is null)
                return new UnlockCompleteResult { Success = false, Error = "找不到对应的规则，无法使用解锁券。", TicketsRemaining = TicketsRemainingAt(now) };

            var remainingTickets = TicketsRemainingAt(now);
            if (remainingTickets <= 0)
                return new UnlockCompleteResult { Success = false, Error = "今天的解锁券已经用完了，明天再来。", Target = target, TicketsRemaining = 0 };

            if (!_pendingUnlocks.TryGetValue(target, out var eligibleAt))
                return new UnlockCompleteResult { Success = false, Error = "请先点「使用解锁券」，等倒计时结束再继续。", Target = target, TicketsRemaining = remainingTickets };

            if (now < eligibleAt)
            {
                var wait = (int)Math.Ceiling((eligibleAt - now).TotalSeconds);
                return new UnlockCompleteResult { Success = false, Error = $"还差 {wait} 秒，先等倒计时走完。", Target = target, TicketsRemaining = remainingTickets };
            }

            var cleaned = (reason ?? "").Trim();
            if (cleaned.Length == 0)
                return new UnlockCompleteResult { Success = false, Error = "请写一句解锁理由，哪怕只有几个字。", Target = target, TicketsRemaining = remainingTickets };
            if (cleaned.Length > 200) cleaned = cleaned[..200];

            var until = now.AddMinutes(_config.UnlockDurationMinutes);
            _usage.UnlockGrants[target] = until;
            var record = new UnlockRecord
            {
                At = now, Target = target, TargetName = ruleName, Reason = cleaned,
                DurationMinutes = _config.UnlockDurationMinutes,
            };
            _usage.Unlocks.Add(record);
            _pendingUnlocks.Remove(target);
            _store.SaveUsage(_usage);

            return new UnlockCompleteResult
            {
                Success = true, Target = target, UnlockUntil = until, DurationMinutes = record.DurationMinutes,
                TicketsRemaining = Math.Max(0, remainingTickets - 1), Record = record,
            };
        }
    }

    private int TicketsRemainingAt(DateTime now)
    {
        var used = _usage.Unlocks.Count(u => u.At.Date == now.Date);
        return Math.Max(0, _config.UnlockTicketsPerDay - used);
    }

    private (string? Target, string RuleName) ResolveTargetLocked(string? rawTarget)
    {
        var raw = (rawTarget ?? "").Trim();
        if (raw.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var p = RuleEvaluator.NormalizeProcessName(raw[4..]);
            var rule = RuleEvaluator.FindAppRule(_config, p);
            return rule is null || !rule.Enabled
                ? (null, "")
                : ("app:" + p, string.IsNullOrWhiteSpace(rule.DisplayName) ? p : rule.DisplayName);
        }
        if (raw.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var rule = RuleEvaluator.FindSiteRule(_config, RuleEvaluator.NormalizeDomain(raw[5..]));
            if (rule is null || !rule.Enabled) return (null, "");
            var domain = RuleEvaluator.NormalizeDomain(rule.Domain);
            return ("site:" + domain, string.IsNullOrWhiteSpace(rule.DisplayName) ? domain : rule.DisplayName);
        }
        return (null, "");
    }

    private void NoteBlockStateLocked(string target, bool blocked, DateTime now)
    {
        _blockStates.TryGetValue(target, out var wasBlocked);
        if (blocked && !wasBlocked)
        {
            _usage.BlocksToday++;
            _store.SaveUsage(_usage);
        }
        _blockStates[target] = blocked;
    }

    private void Rollover(DateTime now)
    {
        var date = DateKey(now);
        if (_usage.Date == date) return;
        _usage = LoadOrCreateUsage(date);
        _blockStates.Clear();
        _pendingUnlocks.Clear();
    }

    private DailyUsage LoadOrCreateUsage(string date)
    {
        var existing = _store.LoadUsage(date);
        if (existing is not null) return existing;
        var fresh = new DailyUsage { Date = date };
        _store.SaveUsage(fresh);
        return fresh;
    }

    private static int GetSeconds(Dictionary<string, int> map, string key)
    {
        if (map.TryGetValue(key, out var v)) return v;
        // Tolerate hand-edited files whose keys differ only in case.
        foreach (var kv in map)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return 0;
    }

    private static string DateKey(DateTime now) => now.ToString("yyyy-MM-dd");
}
