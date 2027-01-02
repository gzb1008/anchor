using System.Text.Json;
using System.Text.Encodings.Web;

namespace Anchor.Core;

/// <summary>
/// Thread-safe facade over rules, local storage and the unlock-ticket state machine.
/// The clock is injectable so time-based behaviour is deterministic in tests.
/// </summary>
public sealed class AnchorService
{
    private static readonly JsonSerializerOptions AiHistoryJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly AnchorStore _store;
    private readonly Func<DateTime> _clock;
    private readonly IAiJudge _aiJudge;
    private readonly IAiReviewer _aiReviewer;
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTime> _pendingUnlocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _blockStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NegotiationState> _negotiations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _negotiating = new(StringComparer.Ordinal);
    private const int MaxConcurrentNegotiations = 2;
    private readonly object _usageWriteGate = new();
    private AnchorConfig _config;
    private DailyUsage _usage;
    private long _usageRevision;
    private long _usageSavedRevision;
    private int _usageDirty;
    private DateTime _lastUsageFlushAttemptUtc = DateTime.MinValue;
    private string _foregroundProcess = "";
    private static readonly TimeSpan DefaultRelaxationCooldown = TimeSpan.FromMinutes(15);
    private readonly TimeSpan _relaxationCooldown;
    private readonly Func<long> _monotonicMs;
    private AnchorConfig? _pendingConfig;
    private long _pendingStartedTick;
    private long _pendingRemainingMs;
    private DateTime _pendingEffectiveUtc;
    private readonly Dictionary<string, long> _grantDeadlinesMono = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _pendingEligibleMono = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _pendingExpiryMono = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _mediaActiveUntilMono = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _pendingAttemptIds = new(StringComparer.Ordinal);
    private long _attemptSequence;
    private readonly List<DailyUsage> _deferredUsageWrites = new();
    private int _deferredUsagePending;
    private readonly List<(long At, string Process)> _foregroundHistory = new();

    public AnchorService(AnchorStore store, Func<DateTime>? clock = null, IAiJudge? aiJudge = null, IAiReviewer? aiReviewer = null,
        TimeSpan? relaxationCooldown = null, Func<long>? monotonicMs = null)
    {
        _store = store;
        _clock = clock ?? (() => DateTime.Now);
        _aiJudge = aiJudge ?? new OpenAiCompatibleJudge();
        _aiReviewer = aiReviewer ?? new OpenAiCompatibleReviewer();
        // Direct construction (unit/integration tests) stays immediate; CreateDefault enables the
        // production 15-minute cooling window for loosening changes.
        _relaxationCooldown = relaxationCooldown ?? TimeSpan.Zero;
        // Production uses the real monotonic clock so wall-clock changes cannot move unlock waits or
        // grants. Callers that inject a virtual wall clock for deterministic tests get a monotonic
        // clock derived from that same clock unless they inject an explicit monotonic source.
        if (monotonicMs is not null)
        {
            _monotonicMs = monotonicMs;
        }
        else if (clock is not null)
        {
            var baseWall = _clock();
            _monotonicMs = () => (_clock() - baseWall).Ticks / TimeSpan.TicksPerMillisecond;
        }
        else
        {
            _monotonicMs = () => Environment.TickCount64;
        }
        lock (_sync)
        {
            _config = _store.LoadConfig();
            var now = _clock();
            _usage = LoadOrCreateUsage(DateKey(now));
            InitializeGrantDeadlinesLocked(now);
            var pending = _store.LoadPendingConfigChange();
            if (pending is not null)
            {
                _pendingConfig = pending.Value.Config;
                _pendingEffectiveUtc = pending.Value.EffectiveAtUtc.ToUniversalTime();
                var monoNow = _monotonicMs();
                var sameBoot = pending.Value.MonotonicDeadlineMs > 0
                               && monoNow >= pending.Value.MonotonicUptimeAtWrite;
                var remainingFromMono = sameBoot ? pending.Value.MonotonicDeadlineMs - monoNow : long.MinValue;
                _pendingRemainingMs = remainingFromMono != long.MinValue
                    ? Math.Max(0, remainingFromMono)
                    : Math.Max(0, (long)Math.Ceiling((_pendingEffectiveUtc - now.ToUniversalTime()).TotalMilliseconds));
                _pendingStartedTick = monoNow;
                if (_pendingRemainingMs <= 0) ApplyPendingConfigIfDueLocked(now);
            }
        }
    }

    /// <summary>
    /// Resolves where the app keeps its data. An explicit --data-dir / ANCHOR_DATA_DIR is used strictly.
    /// Otherwise a true portable data folder next to the exe keeps priority. If the "portable" folder is
    /// actually under the user's LocalAppData (the old low-integrity fallback for the installed app), its
    /// data is copied once to %LOCALAPPDATA%\Anchor and the default location is preferred from then on.
    /// If the default folder is not writable, fall back to the portable folder. The chosen folder is
    /// verified with a real write before the app starts using it.
    /// </summary>
    public static AnchorService CreateDefault(Func<DateTime>? clock = null, TimeSpan? relaxationCooldown = null)
    {
        var cooldown = relaxationCooldown ?? DefaultRelaxationCooldown;
        var overridden = Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
            return new AnchorService(new AnchorStore(new AnchorPaths(Path.GetFullPath(overridden))), clock,
                relaxationCooldown: cooldown);

        var portable = AnchorPaths.PortableRoot;
        var local = AnchorPaths.LocalAppDataRoot;
        var localBase = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installedPortable = IsPathUnder(portable, localBase);
        var portableHasConfig = File.Exists(Path.Combine(portable, "config.json"));
        var localHasConfig = File.Exists(Path.Combine(local, "config.json"));
        if (installedPortable && portableHasConfig && !localHasConfig)
        {
            if (TryMigrateDataDirectory(portable, local)) localHasConfig = true;
        }
        var candidates = new List<string>();
        if (installedPortable)
        {
            if (localHasConfig || !portableHasConfig)
            {
                candidates.Add(local);
                if (!string.Equals(local, portable, StringComparison.OrdinalIgnoreCase)) candidates.Add(portable);
            }
            else
            {
                // Migration was not possible; never silently start a new empty config in the default folder.
                candidates.Add(portable);
                candidates.Add(local);
            }
        }
        else
        {
            if (portableHasConfig) candidates.Add(portable);
            if (!string.Equals(local, portable, StringComparison.OrdinalIgnoreCase)) candidates.Add(local);
            if (!candidates.Contains(portable, StringComparer.OrdinalIgnoreCase)) candidates.Add(portable);
        }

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
                return new AnchorService(store, clock, relaxationCooldown: cooldown);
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

    /// <summary>Copies an installed app's old fallback data folder to the default LocalAppData location.</summary>
    public static bool TryMigrateDataDirectory(string source, string target)
    {
        try
        {
            var sourceFull = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
            var targetFull = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(sourceFull, targetFull, StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(Path.Combine(sourceFull, "config.json"))) return false;
            if (File.Exists(Path.Combine(targetFull, "config.json"))) return false;
            if (Directory.Exists(targetFull) && Directory.EnumerateFileSystemEntries(targetFull).Any()) return false;
            var targetExisted = Directory.Exists(targetFull);
            // Serialise migration attempts from multiple processes. Without this, one process that
            // fails halfway could delete files the other process just copied into the target.
            FileStream? gate = null;
            try
            {
                var parent = Path.GetDirectoryName(targetFull);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                gate = new FileStream(targetFull + ".migrating.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            try
            {
                using (gate)
                {
                    // Re-check under the lock: another process may have completed the migration.
                    if (File.Exists(Path.Combine(targetFull, "config.json"))) return false;
                    if (Directory.Exists(targetFull) && Directory.EnumerateFileSystemEntries(targetFull).Any()) return false;
                    Directory.CreateDirectory(targetFull);
                    CopyDataFolder(sourceFull, targetFull);
                    return File.Exists(Path.Combine(targetFull, "config.json"));
                }
            }
            catch
            {
                try
                {
                    // Only remove a target folder this call created. Never wipe a pre-existing or
                    // shared folder on failure.
                    if (!targetExisted && Directory.Exists(targetFull)) Directory.Delete(targetFull, recursive: true);
                }
                catch { /* best effort cleanup */ }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDataFolder(string source, string target)
    {
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, "updates", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDataFolder(dir, Path.Combine(target, name));
        }
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(".write-test-", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(target, name), overwrite: true);
        }
    }

    private static bool IsPathUnder(string path, string root)
    {
        try
        {
            var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public AnchorConfig Config { get { lock (_sync) return _config; } }
    public DailyUsage Usage { get { lock (_sync) { Rollover(_clock()); return _usage; } } }
    public string RootDir => _store.Paths.RootDir;
    public string? LoadWarning => _store.LastLoadWarning;
    public bool ApiKeyUnavailable => _store.ApiKeyUnavailable;
    public bool ApiKeyMigrated => _store.ApiKeyMigrated;
    public int ProcessIdleThresholdSeconds { get { lock (_sync) return _config.IdleThresholdSeconds; } }

    public DateTime Now { get { lock (_sync) return _clock(); } }

    /// <summary>
    /// Read-only usage snapshot for the history view. Today is returned as an isolated deep copy of the live data;
    /// past days are loaded from their saved usage-YYYY-MM-DD.json files; future or missing days return null.
    /// </summary>
    public DailyUsage? GetUsageForDate(DateTime date)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var target = date.Date;
            if (target > now.Date) return null;
            if (target == now.Date)
            {
                var clone = JsonSerializer.Deserialize<DailyUsage>(JsonSerializer.Serialize(_usage)) ?? new DailyUsage();
                clone.AppSeconds ??= new();
                clone.SiteSeconds ??= new();
                clone.UnlockGrants ??= new();
                clone.Unlocks ??= new();
                return clone;
            }
            return _store.LoadUsageReadOnly(DateKey(target));
        }
    }

    /// <summary>
    /// Unlock records for an inclusive local date range, newest first. Today comes from the live data;
    /// past days are read from their usage files; missing days and future dates are skipped. Read-only.
    /// </summary>
    public List<UnlockRecord> GetUnlockRecords(DateTime fromDate, DateTime toDate)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var today = now.Date;
            var start = fromDate.Date;
            var end = toDate.Date > today ? today : toDate.Date;
            var result = new List<UnlockRecord>();
            if (start > end) return result;
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                if (day == today)
                {
                    if (_usage.Unlocks is { Count: > 0 }) result.AddRange(_usage.Unlocks);
                }
                else
                {
                    var usage = _store.LoadUsageReadOnly(DateKey(day));
                    if (usage?.Unlocks is { Count: > 0 }) result.AddRange(usage.Unlocks);
                }
            }
            return result.OrderByDescending(r => r.At).ToList();
        }
    }

    /// <summary>
    /// Every unlock record kept on this machine: each saved usage day plus today's live records, newest first.
    /// Only files named usage-YYYY-MM-DD.json are read; corrupt backups and other files are ignored.
    /// </summary>
    public List<UnlockRecord> GetAllUnlockRecords()
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var result = new List<UnlockRecord>();
            foreach (var day in _store.ListUsageDates())
            {
                if (day >= now.Date) continue;
                var usage = _store.LoadUsageReadOnly(DateKey(day));
                if (usage?.Unlocks is { Count: > 0 }) result.AddRange(usage.Unlocks);
            }
            result.AddRange(_usage.Unlocks);
            return result.OrderByDescending(r => r.At).ToList();
        }
    }

    public int TicketsRemaining
    {
        get { lock (_sync) { var now = _clock(); Rollover(now); return TicketsRemainingAt(now); } }
    }

    /// <summary>Tests endpoint/auth/chat availability with a tiny one-off request using the supplied (possibly unsaved) settings.</summary>
    public Task<AiTestResult> TestAiConnectionAsync(AiJudgeConfig settings, CancellationToken cancellationToken = default)
    {
        if (_aiJudge is OpenAiCompatibleJudge judge) return judge.TestConnectionAsync(settings, cancellationToken);
        return Task.FromResult(new AiTestResult { Success = false, Error = "当前注入的 AI 裁判不支持连接测试。" });
    }

    /// <summary>Runs a user-triggered usage review. The caller builds and stores the resulting SavedReview.</summary>
    public Task<AiReviewResult> ReviewUsageAsync(AiReviewRequest request, CancellationToken cancellationToken = default)
        => _aiReviewer.ReviewAsync(request, cancellationToken);

    public SavedReview? LoadReview(string kind, DateTime periodStart)
    {
        lock (_sync) return _store.LoadReview(kind, periodStart);
    }

    public void SaveReview(SavedReview review)
    {
        lock (_sync) _store.SaveReview(review);
    }

    public bool WeeklyReviewReminderShown(DateTime weekStart)
    {
        lock (_sync) return _store.ReviewReminderShown(weekStart);
    }

    public void MarkWeeklyReviewReminderShown(DateTime weekStart)
    {
        lock (_sync) _store.MarkReviewReminderShown(weekStart);
    }

    /// <summary>
    /// Start date of last week's review that can still be generated, or null when review is off, there was no recorded
    /// usage that week, or a review already exists. This is read-only and never sends anything.
    /// </summary>
    public DateTime? PendingWeeklyReview(DateTime now)
    {
        lock (_sync)
        {
            if (_config.Ai is not { ReviewEnabled: true }) return null;
            var (start, end) = UsagePeriodBuilder.LastCompletedWeek(now);
            var hasData = _store.ListUsageDates().Any(d => d >= start && d <= end);
            if (!hasData) return null;
            return _store.LoadReview("week", start) is null ? start : null;
        }
    }

    /// <summary>True while a started unlock attempt is still waiting or within its 10-minute window.</summary>
    public bool HasActiveUnlockAttempt(string? rawTarget)
    {
        lock (_sync)
        {
            Rollover(_clock());
            var (target, _) = ResolveTargetLocked(rawTarget);
            return target is not null && IsPendingUnlockActiveLocked(target);
        }
    }

    /// <summary>True when quitting would stop at least one active protection mechanism.</summary>
    public bool HasActiveProtection
    {
        get
        {
            lock (_sync)
            {
                if (_config.AppRules.Any(r => r.Enabled)) return true;
                if (_config.SiteRules.Any(r => r.Enabled)) return true;
                if (_config.NightLock is { Enabled: true }) return true;
                if (_config.CategoryLimits is not null && _config.CategoryLimits.Values.Any(v => v > 0)) return true;
                return false;
            }
        }
    }

    /// <summary>Snapshot of unlock grants that are still in force (target key + local expiry), for reminders/diagnostics.</summary>
    public List<(string Target, DateTime Until)> ActiveUnlockGrants()
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            return _usage.UnlockGrants
                .Where(kv => kv.Value > now)
                .Select(kv => (Target: kv.Key, Until: kv.Value))
                .ToList();
        }
    }

    /// <summary>
    /// Applies a settings change. Returns true when it took effect immediately, false when it was
    /// queued because it loosens protection and the cooling window is active.
    /// </summary>
    public bool UpdateConfig(Action<AnchorConfig> mutate)
    {
        lock (_sync)
        {
            var now = _clock();
            ApplyPendingConfigIfDueLocked(now);
            // Mutate a copy, persist it first, and only then swap the live config. A failed disk write
            // must not leave the running app silently different from what is saved on disk.
            var candidate = CloneConfig(_config);
            mutate(candidate);
            NormalizeConfig(candidate);
            if (_relaxationCooldown > TimeSpan.Zero)
            {
                if (_pendingConfig is not null)
                {
                    // Never re-run the UI closure on the pending snapshot: the closure reads fields
                    // from the live form and would overwrite unrelated queued changes (or fail on a
                    // rule the queue is deleting). Merge only the fields that actually changed.
                    ConfigChangeMerge.MergeIntoPending(_pendingConfig, _config, candidate);
                    NormalizeConfig(_pendingConfig);
                    if (ConfigChangePolicy.IsLoosening(_config, candidate))
                    {
                        // Another loosening change during the cooling window extends the window.
                        QueueRelaxationLocked(_pendingConfig, now);
                        return false;
                    }
                    // Tightening (or neutral) changes apply at once. Save the merged pending snapshot
                    // first; a failure writing the live config then leaves the tightening queued
                    // rather than losing it or reviving an old loosening later.
                    if (!ConfigChangePolicy.IsLoosening(_config, _pendingConfig))
                    {
                        _pendingConfig = null;
                        _pendingRemainingMs = 0;
                        _store.ClearPendingConfigChange();
                        _store.SaveConfig(candidate);
                        _config = candidate;
                        return true;
                    }
                    SavePendingConfigLocked();
                    _store.SaveConfig(candidate);
                    _config = candidate;
                    return true;
                }
                if (ConfigChangePolicy.IsLoosening(_config, candidate))
                {
                    QueueRelaxationLocked(candidate, now);
                    return false;
                }
            }
            _store.SaveConfig(candidate);
            _config = candidate;
            return true;
        }
    }

    private AnchorConfig CloneConfig(AnchorConfig config)
    {
        return JsonSerializer.Deserialize<AnchorConfig>(
                   JsonSerializer.Serialize(config, AiHistoryJson), AiHistoryJson)
               ?? throw new InvalidOperationException("Unable to clone config.");
    }

    private static void NormalizeConfig(AnchorConfig candidate)
    {
        candidate.UnlockTicketsPerDay = Math.Clamp(candidate.UnlockTicketsPerDay, 0, 20);
        candidate.UnlockWaitSeconds = Math.Clamp(candidate.UnlockWaitSeconds, 0, 3600);
        candidate.UnlockDurationMinutes = Math.Clamp(candidate.UnlockDurationMinutes, 1, 480);
        candidate.IdleThresholdSeconds = Math.Clamp(candidate.IdleThresholdSeconds, 10, 3600);
        candidate.QuotaReminderPercent = Math.Clamp(candidate.QuotaReminderPercent, 0, 99);
        candidate.UnlockReminderSeconds = Math.Clamp(candidate.UnlockReminderSeconds, 0, 600);
        candidate.Ai ??= new AiJudgeConfig();
        if (string.IsNullOrWhiteSpace(candidate.Ai.Endpoint)) candidate.Ai.Endpoint = AiJudgeConfig.DefaultEndpoint;
        if (string.IsNullOrWhiteSpace(candidate.Ai.Model)) candidate.Ai.Model = AiJudgeConfig.DefaultModel;
        candidate.Ai.ApiKey ??= "";
        candidate.Ai.FallbackUnlockMinutes = Math.Clamp(candidate.Ai.FallbackUnlockMinutes, 1, 30);
        candidate.Ai.TimeoutSeconds = Math.Clamp(candidate.Ai.TimeoutSeconds, 1, 120);
        candidate.Ai.MaxRounds = Math.Clamp(candidate.Ai.MaxRounds, 1, 10);
        candidate.NightLock ??= new NightLockConfig();
        RuleEvaluator.SanitizeNightLock(candidate.NightLock);
        RuleEvaluator.SanitizeServiceConfig(candidate);
    }

    private void QueueRelaxationLocked(AnchorConfig candidate, DateTime now)
    {
        var effective = now.Add(_relaxationCooldown);
        var remaining = Math.Max(1, (long)Math.Ceiling(_relaxationCooldown.TotalMilliseconds));
        var monoStart = _monotonicMs();
        _store.SavePendingConfigChange(candidate, effective, monoStart + remaining, monoStart);
        _pendingConfig = candidate;
        _pendingEffectiveUtc = effective.ToUniversalTime();
        _pendingRemainingMs = remaining;
        _pendingStartedTick = monoStart;
    }

    private void SavePendingConfigLocked()
    {
        if (_pendingConfig is null) return;
        var monoNow = _monotonicMs();
        var remaining = Math.Max(0, _pendingRemainingMs - (monoNow - _pendingStartedTick));
        _pendingRemainingMs = remaining;
        _pendingStartedTick = monoNow;
        _store.SavePendingConfigChange(_pendingConfig, _pendingEffectiveUtc, monoNow + remaining, monoNow);
    }

    private void ApplyPendingConfigIfDueLocked(DateTime now)
    {
        if (_pendingConfig is null) return;
        var elapsed = _monotonicMs() - _pendingStartedTick;
        if (elapsed < _pendingRemainingMs) return;
        var candidate = _pendingConfig;
        candidate.Ai ??= new AiJudgeConfig();
        // The API key change is not a protection restriction and must never be reverted by an
        // older pending snapshot.
        candidate.Ai.ApiKey = _config.Ai?.ApiKey ?? "";
        try
        {
            _store.SaveConfig(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the pending change and retry; never mark it applied when the disk write failed.
            _pendingRemainingMs = 30_000;
            _pendingStartedTick = _monotonicMs();
            _pendingEffectiveUtc = now.ToUniversalTime().AddSeconds(30);
            try { SavePendingConfigLocked(); } catch { /* keep retrying in memory */ }
            return;
        }
        _config = candidate;
        _pendingConfig = null;
        _pendingRemainingMs = 0;
        _store.ClearPendingConfigChange();
    }

    /// <summary>Applies a queued loosening change if its cooling period has elapsed.</summary>
    public void ApplyPendingRelaxationIfDue()
    {
        lock (_sync) ApplyPendingConfigIfDueLocked(_clock());
    }

    public bool HasPendingRelaxation
    {
        get { lock (_sync) return _pendingConfig is not null; }
    }

    public int? PendingRelaxationSecondsRemaining
    {
        get
        {
            lock (_sync)
            {
                if (_pendingConfig is null) return null;
                var elapsed = _monotonicMs() - _pendingStartedTick;
                var remaining = Math.Max(0, _pendingRemainingMs - elapsed);
                return (int)Math.Ceiling(remaining / 1000.0);
            }
        }
    }

    public bool CancelPendingRelaxation()
    {
        lock (_sync)
        {
            if (_pendingConfig is null) return false;
            _pendingConfig = null;
            _pendingRemainingMs = 0;
            _store.ClearPendingConfigChange();
            return true;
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
                MarkUsageDirtyLocked();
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
    public RuleDecision HeartbeatSite(string hostOrDomain, int seconds, bool audible = false)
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
            var currentBrowser = RuleEvaluator.NormalizeProcessName(_foregroundProcess);
            if (UsageDisplay.IsBrowserProcess("app:" + currentBrowser))
            {
                if (audible)
                    _mediaActiveUntilMono[currentBrowser] = _monotonicMs() + 135_000;
                else
                    _mediaActiveUntilMono.Remove(currentBrowser);
            }
            if (seconds > 0 && bucket.Length > 0)
            {
                // MV3 alarms are nominally 30 s but can arrive late; accept up to 120 s of real
                // elapsed time (the extension never reports more than 120 s per heartbeat).
                var add = Math.Clamp(seconds, 0, 120);
                _usage.SiteSeconds[bucket] = GetSeconds(_usage.SiteSeconds, bucket) + add;
                // Attribute the website seconds to the browser process that was foreground when
                // they arrived, so category de-duplication can subtract them from that same
                // browser's row instead of shifting time between unrelated categories.
                AddBrowserSiteSecondsLocked(bucket, add, _monotonicMs());
                MarkUsageDirtyLocked();
            }

            var decision = RuleEvaluator.EvaluateSite(_config, _usage, host, now);
            NoteBlockStateLocked("site:" + bucket, !decision.Allowed, now);
            return decision;
        }
    }

    /// <summary>Latest foreground process reported by the desktop guard; used only for website attribution.</summary>
    public void NoteForegroundProcess(string? processName)
    {
        var normalized = RuleEvaluator.NormalizeProcessName(processName);
        if (normalized.Length == 0) return;
        lock (_sync)
        {
            var monoNow = _monotonicMs();
            if (_foregroundHistory.Count == 0 || _foregroundHistory[^1].Process != normalized)
            {
                _foregroundHistory.Add((monoNow, normalized));
                if (_foregroundHistory.Count > 512) _foregroundHistory.RemoveRange(0, 128);
            }
            _foregroundProcess = normalized;
        }
    }

    /// <summary>True while a focused browser tab reported audible playback recently.</summary>
    public bool IsMediaActiveForProcess(string? processName)
    {
        lock (_sync)
        {
            var p = RuleEvaluator.NormalizeProcessName(processName);
            if (p.Length == 0 || !_mediaActiveUntilMono.TryGetValue(p, out var until)) return false;
            if (until > _monotonicMs()) return true;
            _mediaActiveUntilMono.Remove(p);
            return false;
        }
    }

    private void AddBrowserSiteSecondsLocked(string bucket, int seconds, long monoNow)
    {
        if (seconds <= 0) return;
        _usage.BrowserSiteSeconds ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var windowStart = monoNow - seconds * 1000L;
        var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long attributedMs = 0;
        for (var i = 0; i < _foregroundHistory.Count; i++)
        {
            var start = _foregroundHistory[i].At;
            var end = i + 1 < _foregroundHistory.Count ? _foregroundHistory[i + 1].At : monoNow;
            if (i == 0 && start > windowStart) start = windowStart;
            start = Math.Max(start, windowStart);
            end = Math.Min(end, monoNow);
            if (end <= start) continue;
            var process = RuleEvaluator.NormalizeProcessName(_foregroundHistory[i].Process);
            if (!UsageDisplay.IsBrowserProcess("app:" + process)) continue;
            totals[process] = totals.GetValueOrDefault(process) + (end - start);
            attributedMs += end - start;
        }
        if (attributedMs <= 0)
        {
            var current = RuleEvaluator.NormalizeProcessName(_foregroundProcess);
            if (UsageDisplay.IsBrowserProcess("app:" + current))
                totals[current] = 1;
            else
                return;
            attributedMs = 1;
        }
        var remaining = seconds;
        var keys = totals.Keys.ToList();
        for (var i = 0; i < keys.Count && remaining > 0; i++)
        {
            var share = i == keys.Count - 1
                ? remaining
                : (int)Math.Floor(seconds * totals[keys[i]] / (double)attributedMs);
            share = Math.Min(share, remaining);
            if (share <= 0) continue;
            var key = keys[i] + "|" + bucket;
            _usage.BrowserSiteSeconds[key] = GetSeconds(_usage.BrowserSiteSeconds, key) + share;
            remaining -= share;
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

            // Reopening/refreshing the unlock page within the same attempt must not grant a fresh
            // round budget or wipe the history/offer. The wait and the ten-minute validity window
            // are tracked on the monotonic clock so changing the system time cannot skip or extend them.
            var monoNow = _monotonicMs();
            if (!_pendingUnlocks.TryGetValue(target, out var eligibleAt)
                || !_pendingExpiryMono.TryGetValue(target, out var expiryMono)
                || monoNow >= expiryMono)
            {
                var waitMs = Math.Max(0, _config.UnlockWaitSeconds) * 1000L;
                var eligibleMono = monoNow + waitMs;
                eligibleAt = now.AddMilliseconds(waitMs);
                _pendingUnlocks[target] = eligibleAt;
                _pendingEligibleMono[target] = eligibleMono;
                _pendingExpiryMono[target] = eligibleMono + 10 * 60 * 1000L;
                _pendingAttemptIds[target] = ++_attemptSequence;
                _negotiations.Remove(target);
            }
            else
            {
                // Keep the returned wall-clock time aligned with the real monotonic remainder.
                var remaining = Math.Max(0, _pendingEligibleMono.GetValueOrDefault(target, monoNow) - monoNow);
                eligibleAt = now.AddMilliseconds(remaining);
                _pendingUnlocks[target] = eligibleAt;
            }
            _negotiations.TryGetValue(target, out var existingNegotiation);

            return new UnlockStartResult
            {
                Success = true, Target = target, EligibleAt = eligibleAt,
                WaitSeconds = _config.UnlockWaitSeconds, TicketsRemaining = tickets, AiEnabled = aiEnabled,
                MaxGrantMinutes = Math.Max(1, _config.UnlockDurationMinutes),
                AiMaxRounds = Math.Clamp(_config.Ai?.MaxRounds ?? 5, 1, 10),
                Round = existingNegotiation?.Rounds ?? 0,
                HasOffer = existingNegotiation?.OfferMinutes is > 0,
                OfferedMinutes = existingNegotiation?.OfferMinutes ?? 0,
                AiComment = existingNegotiation?.OfferComment ?? "",
                AiChecked = existingNegotiation?.OfferAiChecked ?? false,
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
                MaxGrantMinutes = gate.MaxGrantMinutes, ContextNote = gate.ContextNote, Now = gate.Now, Settings = gate.Ai,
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
            if (gate.Ai.AllowWhenUnavailable && !verdict.ConfigurationError)
            {
                // Explicit opt-in fallback: unavailable AI lets a written reason through, but the unlock still costs a ticket.
                return ApplyUnlockLocked(gate, FallbackMinutes(gate.Ai, gate.MaxGrantMinutes), aiChecked: false, aiApproved: false,
                    aiComment: "AI 审核不可用，已按备用设置放行：" + unavailable, aiModel: "");
            }
            return new UnlockCompleteResult
            {
                Success = false,
                Error = (verdict.ConfigurationError ? "AI 审核配置或安全策略需要修正，不能使用备用放行，未扣券：" : "AI 审核暂时不可用，未扣券：") + unavailable,
                Target = gate.Target,
                TicketsRemaining = tickets,
            };
        }
    }

    /// <summary>
    /// One round of the optional multi-round AI negotiation. The caller sends a user message (reason / desired
    /// minutes / counter-argument); the AI may answer with an offer (HasOffer with OfferedMinutes, not yet granted)
    /// or a refusal. No ticket is consumed here. AcceptNegotiationOffer is needed to actually unlock.
    /// </summary>
    public async Task<NegotiationReply> NegotiateAsync(string rawTarget, string message, CancellationToken cancellationToken = default)
    {
        UnlockGate gate;
        NegotiationState? existing;
        List<AiChatTurn> history;
        var reserved = false;
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            if (_config.Ai is null || !_config.Ai.Enabled)
                return new NegotiationReply { Success = false, Error = "AI 审核未开启，请按普通解锁流程操作。", AiEnabled = false };
            var maxRounds = Math.Clamp(_config.Ai.MaxRounds, 1, 10);
            var cleaned = (message ?? "").Trim();
            if (cleaned.Length > 200) cleaned = cleaned[..200];
            gate = CheckUnlockGateLocked(rawTarget, cleaned, now);
            _negotiations.TryGetValue(gate.Target, out existing);
            if (gate.Failure is not null)
            {
                return new NegotiationReply
                {
                    Success = false, Error = gate.Failure.Error, Target = gate.Target, AiEnabled = true,
                    Round = existing?.Rounds ?? 0, MaxRounds = maxRounds,
                    RoundLimitReached = (existing?.Rounds ?? 0) >= maxRounds,
                    HasOffer = existing?.OfferMinutes is > 0, OfferedMinutes = existing?.OfferMinutes ?? 0,
                    AiComment = existing?.OfferComment ?? "", AiChecked = existing?.OfferAiChecked ?? false,
                    TicketsRemaining = gate.TicketsRemaining,
                };
            }
            if (existing is not null && existing.Rounds >= gate.Ai.MaxRounds)
            {
                return new NegotiationReply
                {
                    Success = false,
                    Error = $"已经达到本次协商的最大轮数（{gate.Ai.MaxRounds} 轮）。你可以接受 AI 当前的报价，或放弃本次解锁。",
                    Target = gate.Target, AiEnabled = true, Round = existing.Rounds, MaxRounds = gate.Ai.MaxRounds,
                    RoundLimitReached = true, HasOffer = existing.OfferMinutes is > 0,
                    OfferedMinutes = existing.OfferMinutes ?? 0, AiComment = existing.OfferComment,
                    AiChecked = existing.OfferAiChecked, TicketsRemaining = gate.TicketsRemaining,
                };
            }
            var priorUserMessages = existing?.History.Where(t => string.Equals(t.Role, "user", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Content).ToList();
            var requestCheck = NegotiationRequestValidator.Validate(gate.Reason, priorUserMessages);
            if (!requestCheck.Valid)
            {
                return new NegotiationReply
                {
                    Success = false, Error = requestCheck.Error, Target = gate.Target, AiEnabled = true,
                    Round = existing?.Rounds ?? 0, MaxRounds = gate.Ai.MaxRounds,
                    HasOffer = existing?.OfferMinutes is > 0, OfferedMinutes = existing?.OfferMinutes ?? 0,
                    AiComment = existing?.OfferComment ?? "", AiChecked = existing?.OfferAiChecked ?? false,
                    TicketsRemaining = gate.TicketsRemaining,
                };
            }
            history = existing is null
                ? new List<AiChatTurn>()
                : existing.History.Select(t => new AiChatTurn { Role = t.Role, Content = t.Content }).ToList();
            history.Add(new AiChatTurn { Role = "user", Content = gate.Reason });
            var sameTarget = _negotiating.Contains(gate.Target);
            if (sameTarget || _negotiating.Count >= MaxConcurrentNegotiations)
            {
                return new NegotiationReply
                {
                    Success = false,
                    Error = sameTarget
                        ? "上一条 AI 协商还在等待回复，请稍候再试。"
                        : "当前同时进行的 AI 协商太多，请稍候再试。",
                    Target = gate.Target, AiEnabled = true, Round = existing?.Rounds ?? 0, MaxRounds = gate.Ai.MaxRounds,
                    HasOffer = existing?.OfferMinutes is > 0, OfferedMinutes = existing?.OfferMinutes ?? 0,
                    AiComment = existing?.OfferComment ?? "", AiChecked = existing?.OfferAiChecked ?? false,
                    TicketsRemaining = gate.TicketsRemaining,
                };
            }
            _negotiating.Add(gate.Target);
            reserved = true;
        }

        try
        {
            AiVerdict verdict;
            try
            {
                verdict = await _aiJudge.JudgeAsync(new AiJudgeRequest
                {
                    TargetKind = gate.TargetKind, TargetName = gate.RuleName, TargetKey = gate.Target,
                    History = history, ContextNote = gate.ContextNote, UsedSeconds = gate.UsedSeconds,
                    LimitMinutes = gate.LimitMinutes, MaxGrantMinutes = gate.MaxGrantMinutes, Now = gate.Now, Settings = gate.Ai,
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
            var maxRounds = gate.Ai.MaxRounds;
            _negotiations.TryGetValue(gate.Target, out var stateBefore);
            var (stillTarget, _) = ResolveTargetLocked(gate.Target);
            if (stillTarget is null || tickets <= 0 || !IsAttemptCurrentLocked(gate.Target, gate.AttemptId))
            {
                return new NegotiationReply
                {
                    Success = false, Error = "规则或解锁状态已经变化，本次协商未生效，请重新发起解锁。",
                    ErrorCode = "attempt_expired",
                    Target = gate.Target, AiEnabled = true, Round = stateBefore?.Rounds ?? 0, MaxRounds = maxRounds,
                    HasOffer = stateBefore?.OfferMinutes is > 0, OfferedMinutes = stateBefore?.OfferMinutes ?? 0,
                    AiComment = stateBefore?.OfferComment ?? "", AiChecked = stateBefore?.OfferAiChecked ?? false,
                    TicketsRemaining = tickets,
                };
            }
            if (stateBefore is not null && stateBefore.Rounds >= maxRounds)
            {
                return new NegotiationReply
                {
                    Success = false, Error = $"已经达到本次协商的最大轮数（{maxRounds} 轮）。你可以接受 AI 当前的报价，或放弃本次解锁。",
                    Target = gate.Target, AiEnabled = true, Round = stateBefore.Rounds, MaxRounds = maxRounds,
                    RoundLimitReached = true, HasOffer = stateBefore.OfferMinutes is > 0,
                    OfferedMinutes = stateBefore.OfferMinutes ?? 0, AiComment = stateBefore.OfferComment,
                    AiChecked = stateBefore.OfferAiChecked, TicketsRemaining = tickets,
                };
            }

            var validOffer = verdict.Available && verdict.Approved && verdict.Minutes > 0;
            var validReject = verdict.Available && !verdict.Approved;
            if (validOffer || validReject)
            {
                var state = stateBefore ?? new NegotiationState { Target = gate.Target };
                state.AttemptId = gate.AttemptId;
                state.History.Add(new AiChatTurn { Role = "user", Content = gate.Reason });
                var assistantRaw = string.IsNullOrWhiteSpace(verdict.RawContent)
                    ? JsonSerializer.Serialize(new { approved = validOffer, minutes = validOffer ? verdict.Minutes : 0, comment = verdict.Comment ?? "" }, AiHistoryJson)
                    : verdict.RawContent;
                state.History.Add(new AiChatTurn { Role = "assistant", Content = assistantRaw });
                state.Rounds++;
                state.LastUserMessage = gate.Reason;
                state.OfferComment = verdict.Comment ?? "";
                state.OfferModel = string.IsNullOrWhiteSpace(verdict.Model) ? gate.Ai.Model : verdict.Model;
                state.OfferAiChecked = true;
                state.OfferAiApproved = validOffer;
                state.OfferMinutes = validOffer ? Math.Clamp(verdict.Minutes, 1, gate.MaxGrantMinutes) : null;
                state.LastUpdatedAt = now;
                _negotiations[gate.Target] = state;
                return new NegotiationReply
                {
                    Success = true, Target = gate.Target, AiEnabled = true, Round = state.Rounds, MaxRounds = maxRounds,
                    RoundLimitReached = state.Rounds >= maxRounds, HasOffer = validOffer,
                    OfferedMinutes = state.OfferMinutes ?? 0, AiComment = state.OfferComment,
                    AiChecked = true, TicketsRemaining = tickets,
                };
            }

            var unavailable = verdict.Available && verdict.Approved && verdict.Minutes <= 0
                ? "AI 同意放行但没有给出有效的解锁时长。"
                : (verdict.Error ?? "AI 审核暂时不可用。");
            if (gate.Ai.AllowWhenUnavailable && !verdict.ConfigurationError)
            {
                // Explicit opt-in fallback: offer the fixed per-unlock cap; still requires the user to accept and spend a ticket.
                var state = stateBefore ?? new NegotiationState { Target = gate.Target };
                state.AttemptId = gate.AttemptId;
                state.LastUserMessage = gate.Reason;
                state.OfferMinutes = FallbackMinutes(gate.Ai, gate.MaxGrantMinutes);
                state.OfferComment = "AI 审核不可用，已按备用设置放行：" + unavailable;
                state.OfferAiChecked = false;
                state.OfferAiApproved = false;
                state.OfferModel = "";
                state.LastUpdatedAt = now;
                _negotiations[gate.Target] = state;
                return new NegotiationReply
                {
                    Success = true, Target = gate.Target, AiEnabled = true, Round = state.Rounds, MaxRounds = maxRounds,
                    RoundLimitReached = state.Rounds >= maxRounds, HasOffer = true, OfferedMinutes = state.OfferMinutes ?? 0,
                    AiComment = state.OfferComment, AiChecked = false, TicketsRemaining = tickets,
                };
            }
                return new NegotiationReply
                {
                    Success = false,
                    Error = (verdict.ConfigurationError ? "AI 审核配置或安全策略需要修正，不能使用备用放行，未扣券：" : "AI 审核暂时不可用，未扣券：") + unavailable,
                    Target = gate.Target, AiEnabled = true,
                    Round = stateBefore?.Rounds ?? 0, MaxRounds = maxRounds, HasOffer = stateBefore?.OfferMinutes is > 0,
                    OfferedMinutes = stateBefore?.OfferMinutes ?? 0, AiComment = stateBefore?.OfferComment ?? "",
                    AiChecked = stateBefore?.OfferAiChecked ?? false, TicketsRemaining = tickets,
                };
            }
        }
        finally
        {
            if (reserved)
            {
                lock (_sync) _negotiating.Remove(gate.Target);
            }
        }
    }

    /// <summary>Accepts the AI's latest offer and finally consumes one ticket. Re-validates tickets, wait and rule state.</summary>
    public UnlockCompleteResult AcceptNegotiationOffer(string rawTarget)
    {
        lock (_sync)
        {
            var now = _clock();
            Rollover(now);
            var (target, _) = ResolveTargetLocked(rawTarget);
            if (target is null)
                return new UnlockCompleteResult { Success = false, Error = "找不到对应的规则，无法使用解锁券。", TicketsRemaining = TicketsRemainingAt(now) };
            if (!_negotiations.TryGetValue(target, out var state) || state.OfferMinutes is not > 0)
                return new UnlockCompleteResult
                {
                    Success = false, Error = "当前没有可接受的 AI 报价。请先向 AI 说明理由，等它愿意放行并给出时长后再接受。",
                    Target = target, TicketsRemaining = TicketsRemainingAt(now),
                };
            var gate = CheckUnlockGateLocked(target, state.LastUserMessage, now);
            if (gate.Failure is not null) return gate.Failure;
            var result = ApplyUnlockLocked(gate, state.OfferMinutes.Value, aiChecked: state.OfferAiChecked,
                aiApproved: state.OfferAiApproved, aiComment: state.OfferComment, aiModel: state.OfferModel);
            if (result.Success) _negotiations.Remove(target);
            return result;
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
    private bool IsPendingUnlockActiveLocked(string target)
    {
        if (!_pendingUnlocks.ContainsKey(target)) return false;
        var monoNow = _monotonicMs();
        if (!_pendingEligibleMono.TryGetValue(target, out var eligibleMono)) return true;
        var expiryMono = _pendingExpiryMono.GetValueOrDefault(target, eligibleMono + 10 * 60 * 1000L);
        return monoNow < expiryMono;
    }

    private bool IsPendingUnlockEligibleLocked(string target)
        => _pendingEligibleMono.TryGetValue(target, out var eligibleMono) && _monotonicMs() >= eligibleMono;

    private bool IsAttemptCurrentLocked(string target, long attemptId)
        => attemptId > 0
           && _pendingAttemptIds.TryGetValue(target, out var current)
           && current == attemptId
           && IsPendingUnlockActiveLocked(target);

    private static int FallbackMinutes(AiJudgeConfig ai, int maxGrantMinutes)
        => Math.Max(1, Math.Min(maxGrantMinutes, Math.Clamp(ai.FallbackUnlockMinutes, 1, 30)));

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
        gate.AttemptId = _pendingAttemptIds.TryGetValue(target, out var attemptId) ? attemptId : 0;

        if (gate.TicketsRemaining <= 0)
        {
            gate.Failure = new UnlockCompleteResult { Success = false, Error = "今天的解锁券已经用完了，明天再来。", Target = target, TicketsRemaining = 0 };
            return gate;
        }
        if (!_pendingUnlocks.TryGetValue(target, out _)
            || !_pendingEligibleMono.TryGetValue(target, out var eligibleMono))
        {
            gate.Failure = new UnlockCompleteResult { Success = false, Error = "请先点「使用解锁券」，等倒计时结束再继续。", Target = target, TicketsRemaining = gate.TicketsRemaining };
            return gate;
        }
        var monoNow = _monotonicMs();
        var expiryMono = _pendingExpiryMono.GetValueOrDefault(target, eligibleMono + 10 * 60 * 1000L);
        if (monoNow < eligibleMono)
        {
            var wait = (int)Math.Ceiling((eligibleMono - monoNow) / 1000.0);
            gate.Failure = new UnlockCompleteResult { Success = false, Error = $"还差 {wait} 秒，先等倒计时走完。", Target = target, TicketsRemaining = gate.TicketsRemaining };
            return gate;
        }
        if (monoNow >= expiryMono)
        {
            // A started unlock is valid for ten minutes after its countdown. Without this, a local
            // API caller (or a tab left open all day) could skip the pause much later with stale state.
            _pendingUnlocks.Remove(target);
            _pendingAttemptIds.Remove(target);
            _negotiations.Remove(target);
            gate.Failure = new UnlockCompleteResult
            {
                Success = false, Error = "解锁流程已过期，请重新点「使用解锁券」并等待倒计时。", Target = target,
                ErrorCode = "attempt_expired",
                TicketsRemaining = gate.TicketsRemaining,
            };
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
        if (_config.NightLock is not null && RuleEvaluator.IsNightLockActive(_config, now)
            && RuleEvaluator.IsNightLockInScope(_config, target))
        {
            gate.ContextNote = $"当前处于统一夜间禁用时段（{_config.NightLock.Start}–{_config.NightLock.End}）。" +
                               "请更严格：只对确实紧急且必要的事给出报价，并只给刚好够用的分钟数。";
        }

        var ai = _config.Ai ?? new AiJudgeConfig();
        gate.Ai = new AiJudgeConfig
        {
            Enabled = ai.Enabled, Endpoint = ai.Endpoint, Model = ai.Model, ApiKey = ai.ApiKey,
            TimeoutSeconds = ai.TimeoutSeconds, AllowWhenUnavailable = ai.AllowWhenUnavailable, MaxRounds = ai.MaxRounds,
            FallbackUnlockMinutes = ai.FallbackUnlockMinutes,
        };

        if (target.StartsWith("app:", StringComparison.Ordinal))
        {
            var p = target[4..];
            gate.TargetKind = "应用";
            gate.UsedSeconds = RuleEvaluator.GetCombinedUsedSeconds(_config, _usage, target);
            gate.LimitMinutes = RuleEvaluator.GetEffectiveLimitMinutes(_config, target);
        }
        else
        {
            var domain = target[5..];
            gate.TargetKind = "网站";
            gate.UsedSeconds = RuleEvaluator.GetCombinedUsedSeconds(_config, _usage, target);
            gate.LimitMinutes = RuleEvaluator.GetEffectiveLimitMinutes(_config, target);
        }
        var categoryName = RuleEvaluator.GetCategoryForService(_config, target);
        var categoryLimit = RuleEvaluator.GetCategoryLimitMinutes(_config, categoryName);
        if (categoryLimit > 0)
        {
            var categoryUsed = RuleEvaluator.GetCategoryUsedSeconds(_config, _usage, categoryName);
            var categoryBlocking = categoryUsed >= categoryLimit * 60;
            if (categoryBlocking)
            {
                // When the shared category quota is what blocked the request, give the AI that quota's numbers.
                gate.UsedSeconds = categoryUsed;
                gate.LimitMinutes = categoryLimit;
            }
            var categoryNote = $"该服务属于「{categoryName}」分类：分类每日总限额 {categoryLimit} 分钟，今日分类累计已用约 {Math.Ceiling(categoryUsed / 60.0):0} 分钟" +
                               (categoryBlocking
                                   ? "；当前拦截来自分类总限额。接受解锁只放行本次请求的这个服务/分组，不会清零分类已用时间，分类里的其他服务仍然会被拦。"
                                   : "。") +
                               "请结合服务自身规则和分类总额度一起判断，只给刚好够用的分钟数。";
            gate.ContextNote = string.IsNullOrWhiteSpace(gate.ContextNote) ? categoryNote : gate.ContextNote + "\n" + categoryNote;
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
        if (!IsAttemptCurrentLocked(target, gate.AttemptId) || !IsPendingUnlockEligibleLocked(target))
            return new UnlockCompleteResult { Success = false, Error = "解锁流程已失效，请重新点「使用解锁券」。", ErrorCode = "attempt_expired", Target = target, TicketsRemaining = remainingTickets, AiChecked = aiChecked, AiComment = aiComment };

        // Re-clamp against the current configuration: the cap may have been lowered while the AI was answering.
        var grantedMinutes = Math.Clamp(requestedDurationMinutes, 1, Math.Max(1, _config.UnlockDurationMinutes));
        var grantKey = RuleEvaluator.GrantKey(_config, target);
        var baseUntil = now;
        if (_usage.UnlockGrants.TryGetValue(grantKey, out var existingUntil) && existingUntil > baseUntil)
            baseUntil = existingUntil;
        if (!string.Equals(grantKey, target, StringComparison.OrdinalIgnoreCase)
            && _usage.UnlockGrants.TryGetValue(target, out var existingTargetUntil)
            && existingTargetUntil > baseUntil)
            baseUntil = existingTargetUntil;
        // New time extends the existing active grant instead of shrinking it. A shorter second offer
        // must never cost a ticket and reduce the remaining time.
        var until = baseUntil.AddMinutes(grantedMinutes);
        _usage.UnlockGrants[grantKey] = until;
        var grantDeadline = _monotonicMs() + (long)Math.Ceiling(Math.Max(0, (until - now).TotalMilliseconds));
        _grantDeadlinesMono[grantKey] = grantDeadline;
        _usage.UnlockGrantDeadlinesMono[grantKey] = grantDeadline;
        var record = new UnlockRecord
        {
            At = now, Target = target, TargetName = ruleName, Reason = gate.Reason,
            DurationMinutes = grantedMinutes,
            AiChecked = aiChecked, AiApproved = aiChecked && aiApproved, AiComment = aiComment ?? "", AiModel = aiModel ?? "",
        };
        _usage.Unlocks.Add(record);
        _pendingUnlocks.Remove(target);
        _pendingAttemptIds.Remove(target);
        _negotiations.Remove(target);
        SaveUsageImmediateLocked();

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
        public string ContextNote { get; set; } = "";
        public AiJudgeConfig Ai { get; set; } = new();
        public long AttemptId { get; set; }
    }

    private sealed class NegotiationState
    {
        public string Target { get; set; } = "";
        public long AttemptId { get; set; }
        public List<AiChatTurn> History { get; set; } = new();
        public int Rounds { get; set; }
        public int? OfferMinutes { get; set; }
        public string OfferComment { get; set; } = "";
        public bool OfferAiChecked { get; set; }
        public bool OfferAiApproved { get; set; }
        public string OfferModel { get; set; } = "";
        public string LastUserMessage { get; set; } = "";
        public DateTime LastUpdatedAt { get; set; }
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
            var key = "app:" + p;
            var rule = RuleEvaluator.FindAppRule(_config, p);
            if (rule is { Enabled: true })
                return (key, string.IsNullOrWhiteSpace(rule.DisplayName) ? p : rule.DisplayName);
            var category = RuleEvaluator.GetCategoryForService(_config, key);
            if (RuleEvaluator.GetCategoryLimitMinutes(_config, category) <= 0
                && !RuleEvaluator.IsNightLockCoveringRuleless(_config, key, _clock()))
                return (null, "");
            var appName = !string.IsNullOrWhiteSpace(rule?.DisplayName) ? rule!.DisplayName!
                : (!string.IsNullOrWhiteSpace(category) ? category : p);
            return (key, appName);
        }
        if (raw.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var host = RuleEvaluator.NormalizeDomain(raw[5..]);
            var rule = RuleEvaluator.FindSiteRule(_config, host);
            // Evaluation (RuleEvaluator.EvaluateSite) keys a matched rule by its canonical domain even
            // when that rule is disabled. Unlock grants and tickets must use the same key, otherwise a
            // subdomain such as m.youtube.com would consume a ticket but never match the block.
            var key = "site:" + (rule is not null ? RuleEvaluator.NormalizeDomain(rule.Domain) : host);
            if (rule is null || !rule.Enabled)
            {
                var category = RuleEvaluator.GetCategoryForService(_config, key);
                if (RuleEvaluator.GetCategoryLimitMinutes(_config, category) <= 0
                    && !RuleEvaluator.IsNightLockCoveringRuleless(_config, key, _clock()))
                    return (null, "");
                var siteName = !string.IsNullOrWhiteSpace(rule?.DisplayName) ? rule!.DisplayName!
                    : (!string.IsNullOrWhiteSpace(category) ? category : host);
                return (key, siteName);
            }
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
            // Never block the overlay on a disk write, and never retry the counter in a tight loop
            // if the disk is full or denied: persist through the regular debounced/exit flush.
            MarkUsageDirtyLocked();
        }
        _blockStates[target] = blocked;
    }

    private void InitializeGrantDeadlinesLocked(DateTime now, IReadOnlyDictionary<string, long>? overrides = null)
    {
        _grantDeadlinesMono.Clear();
        var monoNow = _monotonicMs();
        var storedUptime = _usage.MonotonicUptimeAtWrite;
        var sameBoot = monoNow >= storedUptime && _usage.UnlockGrantDeadlinesMono.Count > 0;
        foreach (var pair in _usage.UnlockGrants)
        {
            if (overrides is not null && overrides.TryGetValue(pair.Key, out var overrideDeadline))
                _grantDeadlinesMono[pair.Key] = overrideDeadline;
            else if (sameBoot && _usage.UnlockGrantDeadlinesMono.TryGetValue(pair.Key, out var persistedDeadline))
                _grantDeadlinesMono[pair.Key] = persistedDeadline;
            else
                _grantDeadlinesMono[pair.Key] = monoNow
                    + (long)Math.Ceiling(Math.Max(0, (pair.Value - now).TotalMilliseconds));
        }
        _usage.UnlockGrantDeadlinesMono = new Dictionary<string, long>(_grantDeadlinesMono, StringComparer.Ordinal);
        _usage.MonotonicUptimeAtWrite = monoNow;
    }

    /// <summary>
    /// Keeps persisted grant expiry aligned with the monotonic clock. Moving the system clock cannot
    /// shorten, extend, or immediately expire an unlock that is already running.
    /// </summary>
    private void SyncGrantClocksLocked(DateTime now)
    {
        if (_usage.UnlockGrants.Count == 0)
        {
            _grantDeadlinesMono.Clear();
            return;
        }
        var monoNow = _monotonicMs();
        var changed = false;
        foreach (var key in _usage.UnlockGrants.Keys.ToList())
        {
            var until = _usage.UnlockGrants[key];
            if (!_grantDeadlinesMono.TryGetValue(key, out var deadline))
            {
                deadline = monoNow + (long)Math.Ceiling((until - now).TotalMilliseconds);
                _grantDeadlinesMono[key] = deadline;
                _usage.UnlockGrantDeadlinesMono[key] = deadline;
                changed = true;
            }
            var remaining = deadline - monoNow;
            if (remaining <= 0)
            {
                _usage.UnlockGrants.Remove(key);
                _grantDeadlinesMono.Remove(key);
                _usage.UnlockGrantDeadlinesMono.Remove(key);
                changed = true;
                continue;
            }
            var expected = now.AddMilliseconds(remaining);
            if (Math.Abs((expected - until).TotalMilliseconds) > 1000)
            {
                _usage.UnlockGrants[key] = expected;
                changed = true;
            }
        }
        if (changed) MarkUsageDirtyLocked();
    }

    private void Rollover(DateTime now)
    {
        // Align grant expiry with the monotonic clock before deciding whether the day changed.
        SyncGrantClocksLocked(now);
        var date = DateKey(now);
        if (_usage.Date == date) return;
        // The last seconds of the old day may still be in the debounced background queue; write them
        // synchronously before replacing _usage, otherwise the midnight rollover would drop them.
        if (_usageSavedRevision < _usageRevision) SaveUsageImmediateLocked(deferOnFailure: true);
        var oldDate = _usage.Date;
        // Moving the clock back to an earlier day is not a normal midnight rollover. Dropping active
        // grants (and any grants already stored in the earlier day) prevents the "unlock tomorrow,
        // then set the date back" trick from producing a free grant that is absent from today's records.
        var rolledBack = string.CompareOrdinal(date, oldDate) < 0;
        var leavingBackdated = _usage.Backdated;
        var noCarry = rolledBack || leavingBackdated;
        if (noCarry && _usage.UnlockGrants.Count > 0)
        {
            // Clear the grants on the day being left too, so setting the clock back and forth cannot
            // retrieve a grant from the other side.
            _usage.UnlockGrants.Clear();
            SaveUsageImmediateLocked(deferOnFailure: true);
        }
        var carryGrants = noCarry
            ? new Dictionary<string, DateTime>(StringComparer.Ordinal)
            : _usage.UnlockGrants.Where(kv => kv.Value > now)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var carriedDeadlines = noCarry
            ? new Dictionary<string, long>(StringComparer.Ordinal)
            : _grantDeadlinesMono.Where(kv => carryGrants.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        _usage = LoadOrCreateUsage(date);
        _grantDeadlinesMono.Clear();
        if (rolledBack)
        {
            _usage.UnlockGrants.Clear();
            _usage.UnlockGrantDeadlinesMono.Clear();
            _usage.MonotonicUptimeAtWrite = _monotonicMs();
            // A day entered by moving the clock backwards is marked. Its grants are never carried
            // forward, even if a ticket is later used while the clock is still set to that day.
            _usage.Backdated = true;
            SaveUsageImmediateLocked(deferOnFailure: true);
        }
        else
        {
            // A ticket approved just before midnight must still run for its granted minutes after 00:00.
            foreach (var kv in carryGrants) _usage.UnlockGrants[kv.Key] = kv.Value;
            InitializeGrantDeadlinesLocked(now, carriedDeadlines);
            if (carryGrants.Count > 0) SaveUsageImmediateLocked();
        }
        _blockStates.Clear();
        _pendingUnlocks.Clear();
        _pendingAttemptIds.Clear();
        _pendingEligibleMono.Clear();
        _pendingExpiryMono.Clear();
        _negotiations.Clear();
    }

    private DailyUsage LoadOrCreateUsage(string date)
    {
        var existing = _store.LoadUsage(date);
        if (existing is not null) return existing;
        var fresh = new DailyUsage { Date = date };
        _usage = fresh;
        SaveUsageImmediateLocked();
        return _usage;
    }

    /// <summary>
    /// Queues a debounced background snapshot if usage changed and at least <paramref name="minimumInterval"/>
    /// elapsed since the last attempt. UI/guard code never blocks on the disk write.
    /// </summary>
    public void FlushUsageIfDue(TimeSpan minimumInterval)
    {
        DailyUsage? snapshot = null;
        long revision = 0;
        var hasDeferred = Volatile.Read(ref _deferredUsagePending) != 0;
        lock (_sync)
        {
            if (_usageSavedRevision >= _usageRevision && !hasDeferred) return;
            var nowUtc = DateTime.UtcNow;
            if (nowUtc - _lastUsageFlushAttemptUtc < minimumInterval) return;
            _lastUsageFlushAttemptUtc = nowUtc;
            if (_usageSavedRevision < _usageRevision)
            {
                snapshot = SnapshotCurrentUsageLocked();
                revision = _usageRevision;
            }
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (snapshot is not null) WriteUsageSnapshot(snapshot, revision);
                else FlushDeferredUsage();
            }
            catch { /* keep dirty state; the next flush attempt retries */ }
        });
    }

    /// <summary>Synchronously writes the latest in-memory usage. Call on app exit (and in tests that inspect the file).</summary>
    public void FlushUsage()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            DailyUsage? snapshot = null;
            long revision = 0;
            lock (_sync)
            {
                if (_usageSavedRevision < _usageRevision)
                {
                    snapshot = SnapshotCurrentUsageLocked();
                    revision = _usageRevision;
                }
            }
            var currentOk = snapshot is null || WriteUsageSnapshot(snapshot, revision);
            var deferredOk = FlushDeferredUsage();
            if (currentOk && deferredOk)
            {
                lock (_sync)
                {
                    if (_usageSavedRevision >= _usageRevision
                        && Volatile.Read(ref _deferredUsagePending) == 0) return;
                }
            }
            Thread.Sleep(40 * (attempt + 1));
        }
    }

    private void MarkUsageDirtyLocked()
    {
        _usageRevision++;
        Interlocked.Exchange(ref _usageDirty, 1);
    }

    /// <summary>Critical state (unlock grant, block count, rollover, a fresh day) is persisted immediately.</summary>
    private bool SaveUsageImmediateLocked(bool deferOnFailure = false)
    {
        var revision = ++_usageRevision;
        var snapshot = SnapshotCurrentUsageLocked();
        lock (_usageWriteGate)
        {
            try
            {
                if (!_store.SaveUsage(snapshot))
                {
                    Interlocked.Exchange(ref _usageDirty, 1);
                    if (deferOnFailure) QueueDeferredUsageLocked(snapshot);
                    return false;
                }
                Volatile.Write(ref _usageSavedRevision, revision);
                if (Volatile.Read(ref _usageRevision) == revision) Interlocked.Exchange(ref _usageDirty, 0);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the state dirty so exit/next flush retries; never let a disk failure stop blocking.
                Interlocked.Exchange(ref _usageDirty, 1);
                if (deferOnFailure) QueueDeferredUsageLocked(snapshot);
                return false;
            }
        }
    }

    private void QueueDeferredUsageLocked(DailyUsage snapshot)
    {
        _deferredUsageWrites.RemoveAll(u => string.Equals(u.Date, snapshot.Date, StringComparison.Ordinal));
        _deferredUsageWrites.Add(CloneUsage(snapshot));
        Interlocked.Exchange(ref _deferredUsagePending, 1);
    }

    private bool FlushDeferredUsageLocked()
    {
        if (_deferredUsageWrites.Count == 0)
        {
            Interlocked.Exchange(ref _deferredUsagePending, 0);
            return true;
        }
        var pending = new List<DailyUsage>();
        foreach (var usage in _deferredUsageWrites)
        {
            try
            {
                if (!_store.SaveUsage(usage)) pending.Add(usage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pending.Add(usage);
            }
        }
        _deferredUsageWrites.Clear();
        _deferredUsageWrites.AddRange(pending);
        Interlocked.Exchange(ref _deferredUsagePending, pending.Count > 0 ? 1 : 0);
        return pending.Count == 0;
    }

    private bool FlushDeferredUsage()
    {
        lock (_usageWriteGate) return FlushDeferredUsageLocked();
    }

    private bool WriteUsageSnapshot(DailyUsage snapshot, long revision)
    {
        lock (_usageWriteGate)
        {
            if (revision <= Volatile.Read(ref _usageSavedRevision))
            {
                _ = FlushDeferredUsageLocked();
                return true;
            }
            try
            {
                if (!_store.SaveUsage(snapshot))
                {
                    Interlocked.Exchange(ref _usageDirty, 1);
                    _ = FlushDeferredUsageLocked();
                    return false;
                }
                Volatile.Write(ref _usageSavedRevision, revision);
                if (Volatile.Read(ref _usageRevision) == revision) Interlocked.Exchange(ref _usageDirty, 0);
                _ = FlushDeferredUsageLocked();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Exchange(ref _usageDirty, 1);
                _ = FlushDeferredUsageLocked();
                return false;
            }
        }
    }

    private DailyUsage SnapshotCurrentUsageLocked()
    {
        var snapshot = CloneUsage(_usage);
        snapshot.UnlockGrantDeadlinesMono = new Dictionary<string, long>(_grantDeadlinesMono, StringComparer.Ordinal);
        snapshot.MonotonicUptimeAtWrite = _monotonicMs();
        return snapshot;
    }

    private static DailyUsage CloneUsage(DailyUsage usage)
    {
        var clone = JsonSerializer.Deserialize<DailyUsage>(JsonSerializer.Serialize(usage, AiHistoryJson), AiHistoryJson);
        if (clone is null) throw new InvalidOperationException("Unable to snapshot usage.");
        clone.Date = usage.Date;
        clone.AppSeconds ??= new();
        clone.SiteSeconds ??= new();
        clone.BrowserSiteSeconds ??= new();
        clone.UnlockGrants ??= new();
        clone.UnlockGrantDeadlinesMono ??= new();
        clone.Unlocks ??= new();
        return clone;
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
