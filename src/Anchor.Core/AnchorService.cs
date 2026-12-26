namespace Anchor.Core;

/// <summary>
/// Thread-safe facade over rules, local storage and the unlock-ticket state machine.
/// The clock is injectable so time-based behaviour is deterministic in tests.
/// </summary>
public sealed class AnchorService
{
    private readonly AnchorStore _store;
    private readonly Func<DateTime> _clock;
    private readonly IAiJudge _aiJudge;
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTime> _pendingUnlocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _blockStates = new(StringComparer.Ordinal);
    private AnchorConfig _config;
    private DailyUsage _usage;

    public AnchorService(AnchorStore store, Func<DateTime>? clock = null, IAiJudge? aiJudge = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTime.Now);
        _aiJudge = aiJudge ?? new OpenAiCompatibleJudge();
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
            _config.Ai ??= new AiJudgeConfig();
            if (string.IsNullOrWhiteSpace(_config.Ai.Endpoint)) _config.Ai.Endpoint = AiJudgeConfig.DefaultEndpoint;
            if (string.IsNullOrWhiteSpace(_config.Ai.Model)) _config.Ai.Model = AiJudgeConfig.DefaultModel;
            _config.Ai.ApiKey ??= "";
            _config.Ai.TimeoutSeconds = Math.Clamp(_config.Ai.TimeoutSeconds, 1, 120);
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
            var aiEnabled = _config.Ai is not null && _config.Ai.Enabled;
            var (target, _) = ResolveTargetLocked(rawTarget);
            if (target is null)
                return new UnlockStartResult { Success = false, Error = "找不到对应的规则，无法使用解锁券。" };

            var tickets = TicketsRemainingAt(now);
            if (tickets <= 0)
                return new UnlockStartResult { Success = false, Error = "今天的解锁券已经用完了，明天再来。", Target = target, TicketsRemaining = 0, AiEnabled = aiEnabled };

            if (!_pendingUnlocks.TryGetValue(target, out var eligibleAt) || eligibleAt <= now.AddMinutes(-10))
            {
                eligibleAt = now.AddSeconds(_config.UnlockWaitSeconds);
                _pendingUnlocks[target] = eligibleAt;
            }

            return new UnlockStartResult
            {
                Success = true, Target = target, EligibleAt = eligibleAt,
                WaitSeconds = _config.UnlockWaitSeconds, TicketsRemaining = tickets, AiEnabled = aiEnabled,
                MaxGrantMinutes = Math.Max(1, _config.UnlockDurationMinutes),
            };
        }
    }

    /// <summary>
    /// Main unlock entry point used by the dashboard overlay and the local HTTP API. When the optional AI
    /// judge is enabled, the request is checked outside the lock first; only an approval consumes a ticket.
    /// A refusal or an unavailable judge (with fail-closed default) keeps the pending countdown and tickets.
    /// </summary>
    public async Task<UnlockCompleteResult> CompleteUnlockAsync(string rawTarget, string reason, CancellationToken cancellationToken = default)
    {
        UnlockGate gate;
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            gate = CheckUnlockGateLocked(rawTarget, reason, now);
            if (gate.Failure is not null) return gate.Failure;
            if (!gate.Ai.Enabled)
                return ApplyUnlockLocked(gate, gate.MaxGrantMinutes, aiChecked: false, aiApproved: false, aiComment: "", aiModel: "");
        }

        AiVerdict verdict;
        try
        {
            verdict = await _aiJudge.JudgeAsync(new AiJudgeRequest
            {
                TargetKind = gate.TargetKind, TargetName = gate.RuleName, TargetKey = gate.Target,
                Reason = gate.Reason, UsedSeconds = gate.UsedSeconds, LimitMinutes = gate.LimitMinutes,
                MaxGrantMinutes = gate.MaxGrantMinutes, Now = gate.Now, Settings = gate.Ai,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            verdict = new AiVerdict { Available = false, Error = "AI 审核出错：" + ex.Message };
        }

        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var tickets = TicketsRemainingAt(now);
            if (verdict.Available && verdict.Approved && verdict.Minutes > 0)
            {
                // The model proposes a duration; this machine's configured per-unlock cap is still the hard bound.
                var grantedMinutes = Math.Clamp(verdict.Minutes, 1, gate.MaxGrantMinutes);
                return ApplyUnlockLocked(gate, grantedMinutes, aiChecked: true, aiApproved: true, aiComment: verdict.Comment,
                    aiModel: string.IsNullOrWhiteSpace(verdict.Model) ? gate.Ai.Model : verdict.Model);
            }
            if (verdict.Available && !verdict.Approved)
            {
                var comment = string.IsNullOrWhiteSpace(verdict.Comment) ? "理由不够充分。" : verdict.Comment;
                return new UnlockCompleteResult
                {
                    Success = false, Error = "AI 认为这个理由还不够充分：" + comment, Target = gate.Target,
                    TicketsRemaining = tickets, AiRejected = true, AiChecked = true, AiComment = comment,
                };
            }

            var unavailable = verdict.Available && verdict.Approved
                ? "AI 同意解锁但没有给出有效的解锁时长。"
                : (verdict.Error ?? "AI 审核暂时不可用。");
            if (gate.Ai.AllowWhenUnavailable)
            {
                // Explicit opt-in fallback: unavailable AI lets a written reason through, but the unlock still costs a ticket.
                return ApplyUnlockLocked(gate, gate.MaxGrantMinutes, aiChecked: false, aiApproved: false,
                    aiComment: "AI 审核不可用，已按备用设置放行：" + unavailable, aiModel: "");
            }
            return new UnlockCompleteResult
            {
                Success = false, Error = "AI 审核暂时不可用，未扣券：" + unavailable, Target = gate.Target,
                TicketsRemaining = tickets,
            };
        }
    }

    /// <summary>Synchronous write-reason-only path (AI judge bypassed). Used by tests, development tour, and as the pre-AI baseline.</summary>
    public UnlockCompleteResult CompleteUnlockWithoutAi(string rawTarget, string reason)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var gate = CheckUnlockGateLocked(rawTarget, reason, now);
            if (gate.Failure is not null) return gate.Failure;
            return ApplyUnlockLocked(gate, gate.MaxGrantMinutes, aiChecked: false, aiApproved: false, aiComment: "", aiModel: "");
        }
    }

    /// <summary>Common synchronous checks shared by both paths. Must be called while holding _sync.</summary>
    private UnlockGate CheckUnlockGateLocked(string rawTarget, string reason, DateTime now)
    {
        var gate = new UnlockGate { Now = now };
        var (target, ruleName) = ResolveTargetLocked(rawTarget);
        gate.TicketsRemaining = TicketsRemainingAt(now);
        if (target is null)
        {
            gate.Failure = new UnlockCompleteResult { Success = false, Error = "找不到对应的规则，无法使用解锁券。", TicketsRemaining = gate.TicketsRemaining };
            return gate;
        }
        gate.Target = target;
        gate.RuleName = ruleName;

        if (gate.TicketsRemaining <= 0)
        {
            gate.Failure = new UnlockCompleteResult { Success = false, Error = "今天的解锁券已经用完了，明天再来。", Target = target, TicketsRemaining = 0 };
            return gate;
        }
        if (!_pendingUnlocks.TryGetValue(target, out var eligibleAt))
        {
            gate.Failure = new UnlockCompleteResult { Success = false, Error = "请先点「使用解锁券」，等倒计时结束再继续。", Target = target, TicketsRemaining = gate.TicketsRemaining };
            return gate;
        }
        if (now < eligibleAt)
        {
            var wait = (int)Math.Ceiling((eligibleAt - now).TotalSeconds);
            gate.Failure = new UnlockCompleteResult { Success = false, Error = $"还差 {wait} 秒，先等倒计时走完。", Target = target, TicketsRemaining = gate.TicketsRemaining };
            return gate;
        }

        var cleaned = (reason ?? "").Trim();
        if (cleaned.Length == 0)
        {
            gate.Failure = new UnlockCompleteResult { Success = false, Error = "请写一句解锁理由，哪怕只有几个字。", Target = target, TicketsRemaining = gate.TicketsRemaining };
            return gate;
        }
        if (cleaned.Length > 200) cleaned = cleaned[..200];
        gate.Reason = cleaned;
        gate.MaxGrantMinutes = Math.Max(1, _config.UnlockDurationMinutes);

        var ai = _config.Ai ?? new AiJudgeConfig();
        gate.Ai = new AiJudgeConfig
        {
            Enabled = ai.Enabled, Endpoint = ai.Endpoint, Model = ai.Model, ApiKey = ai.ApiKey,
            TimeoutSeconds = ai.TimeoutSeconds, AllowWhenUnavailable = ai.AllowWhenUnavailable,
        };

        if (target.StartsWith("app:", StringComparison.Ordinal))
        {
            var p = target[4..];
            var rule = RuleEvaluator.FindAppRule(_config, p);
            gate.TargetKind = "应用";
            gate.UsedSeconds = GetSeconds(_usage.AppSeconds, p);
            gate.LimitMinutes = rule?.DailyLimitMinutes ?? 0;
        }
        else
        {
            var domain = target[5..];
            var rule = RuleEvaluator.FindSiteRule(_config, domain);
            gate.TargetKind = "网站";
            gate.UsedSeconds = GetSeconds(_usage.SiteSeconds, domain);
            gate.LimitMinutes = rule?.DailyLimitMinutes ?? 0;
        }
        return gate;
    }

    /// <summary>Re-validates state and writes the grant + record. Must be called while holding _sync.</summary>
    private UnlockCompleteResult ApplyUnlockLocked(UnlockGate gate, int requestedDurationMinutes, bool aiChecked, bool aiApproved, string aiComment, string aiModel)
    {
        var now = _clock();
        Rollover(now);
        var (target, ruleName) = ResolveTargetLocked(gate.Target);
        var remainingTickets = TicketsRemainingAt(now);
        if (target is null)
            return new UnlockCompleteResult { Success = false, Error = "规则已变更或停用，本次解锁未生效。", TicketsRemaining = remainingTickets, AiChecked = aiChecked, AiComment = aiComment };
        if (remainingTickets <= 0)
            return new UnlockCompleteResult { Success = false, Error = "今天的解锁券已经用完了，本次解锁未生效。", Target = target, TicketsRemaining = 0, AiChecked = aiChecked, AiComment = aiComment };
        if (!_pendingUnlocks.TryGetValue(target, out var eligibleAt) || now < eligibleAt)
            return new UnlockCompleteResult { Success = false, Error = "解锁流程已失效，请重新点「使用解锁券」。", Target = target, TicketsRemaining = remainingTickets, AiChecked = aiChecked, AiComment = aiComment };

        // Re-clamp against the current configuration: the cap may have been lowered while the AI was answering.
        var grantedMinutes = Math.Clamp(requestedDurationMinutes, 1, Math.Max(1, _config.UnlockDurationMinutes));
        var until = now.AddMinutes(grantedMinutes);
        _usage.UnlockGrants[target] = until;
        var record = new UnlockRecord
        {
            At = now, Target = target, TargetName = ruleName, Reason = gate.Reason,
            DurationMinutes = grantedMinutes,
            AiChecked = aiChecked, AiApproved = aiChecked && aiApproved, AiComment = aiComment ?? "", AiModel = aiModel ?? "",
        };
        _usage.Unlocks.Add(record);
        _pendingUnlocks.Remove(target);
        _store.SaveUsage(_usage);

        return new UnlockCompleteResult
        {
            Success = true, Target = target, UnlockUntil = until, DurationMinutes = record.DurationMinutes,
            TicketsRemaining = Math.Max(0, remainingTickets - 1), Record = record,
            AiChecked = aiChecked, AiComment = aiComment ?? "",
        };
    }

    private sealed class UnlockGate
    {
        public UnlockCompleteResult? Failure { get; set; }
        public string Target { get; set; } = "";
        public string RuleName { get; set; } = "";
        public string TargetKind { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTime Now { get; set; }
        public int TicketsRemaining { get; set; }
        public int UsedSeconds { get; set; }
        public int LimitMinutes { get; set; }
        public int MaxGrantMinutes { get; set; } = 15;
        public AiJudgeConfig Ai { get; set; } = new();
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
