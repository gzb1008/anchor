using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Anchor.Core;

public sealed class AnchorPaths
{
    public string RootDir { get; }

    public AnchorPaths(string rootDir)
    {
        RootDir = Path.GetFullPath(rootDir);
    }

    public string ConfigFile => Path.Combine(RootDir, "config.json");
    public string ConfigBackupFile => Path.Combine(RootDir, "config.last-good.json");
    public string UsageDir => Path.Combine(RootDir, "usage");
    public string UsageFile(string date) => Path.Combine(UsageDir, $"usage-{date}.json");
    public string UsageBackupFile(string date) => Path.Combine(UsageDir, $"usage-{date}.last-good.json");
    public string ReviewsDir => Path.Combine(RootDir, "reviews");
    public string PendingConfigFile => Path.Combine(RootDir, "pending-config.json");

    /// <summary>ANCHOR_DATA_DIR overrides the location (used by development and tests). Default: %LOCALAPPDATA%\Anchor.</summary>
    public static string DefaultRootDir()
    {
        var overridden = Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) return Path.GetFullPath(overridden);
        return LocalAppDataRoot;
    }

    public static string LocalAppDataRoot
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "Anchor");
        }
    }

    /// <summary>Portable data folder next to Anchor.exe (used when %LOCALAPPDATA% is not writable).</summary>
    public static string PortableRoot => Path.Combine(AppContext.BaseDirectory, "data");
}

public sealed class AnchorStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };
    private static readonly Regex ApiKeyJsonRegex = new(
        "(\"(?:apiKey)\"\\s*:\\s*)\"(?:\\\\.|[^\"\\\\])*\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public AnchorPaths Paths { get; }
    public string? LastLoadWarning { get; private set; }
    private bool _configWriteBlocked;
    private bool _apiKeyUnreadable;
    private string? _unreadableApiKeyToken;
    private bool _apiKeyMigrated;
    private readonly HashSet<string> _usageWriteBlocked = new(StringComparer.Ordinal);
    private readonly object _usageBlockSync = new();

    /// <summary>True when a stored ciphertext could not be decrypted with the current Windows user.</summary>
    public bool ApiKeyUnavailable => _apiKeyUnreadable;
    public bool ApiKeyMigrated => _apiKeyMigrated;

    public AnchorStore(AnchorPaths paths)
    {
        Paths = paths;
        Directory.CreateDirectory(Paths.RootDir);
        Directory.CreateDirectory(Paths.UsageDir);
    }

    public AnchorConfig LoadConfig()
    {
        LastLoadWarning = null;
        _configWriteBlocked = false;
        _apiKeyUnreadable = false;
        _unreadableApiKeyToken = null;
        _apiKeyMigrated = false;
        if (!File.Exists(Paths.ConfigFile))
        {
            if (TryLoadConfigFile(Paths.ConfigBackupFile, out var parsedBackup))
            {
                var fromBackup = parsedBackup.Config;
                LastLoadWarning = "主配置文件不存在，已从最近可用副本恢复。";
                ApplyApiKeyState(parsedBackup);
                try
                {
                    SaveConfig(fromBackup);
                    if (parsedBackup.KeyState == ApiKeyState.LegacyPlaintext)
                        _apiKeyMigrated = true;
                }
                catch
                {
                    _configWriteBlocked = true;
                    if (parsedBackup.KeyState == ApiKeyState.LegacyPlaintext)
                        AppendWarning("旧版配置里的 AI API Key 仍是明文，本次未能完成加密迁移；请关闭占用文件的程序后重启锚点。");
                }
                return fromBackup;
            }
            var defaults = AnchorConfig.CreateDefault();
            SaveConfig(defaults);
            return defaults;
        }
        try
        {
            var parsed = ParseConfig(ReadAllTextWithRetry(Paths.ConfigFile));
            var config = parsed.Config;
            ApplyApiKeyState(parsed);
            if (parsed.KeyState == ApiKeyState.LegacyPlaintext)
            {
                // Migrate on the first load so the next write cannot leave the key in plain text.
                try
                {
                    SaveConfig(config);
                    _apiKeyMigrated = true;
                }
                catch
                {
                    try { RefreshConfigBackup(config); } catch { /* best effort */ }
                    AppendWarning("旧版配置里的 AI API Key 仍是明文，本次未能完成加密迁移；请关闭占用文件的程序后重启锚点。");
                }
            }
            else
            {
                RefreshConfigBackup(config);
            }
            return config;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backup = Path.Combine(Paths.RootDir, $"config.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            try
            {
                // Corrupt copies are for diagnosis; never leave a legacy plaintext API key in them.
                var corruptRaw = ReadAllTextWithRetry(Paths.ConfigFile);
                WriteAtomic(backup, ApiKeyJsonRegex.Replace(corruptRaw, "$1\"\""));
            }
            catch { /* best effort */ }
            if (TryLoadConfigFile(Paths.ConfigBackupFile, out var parsedRecovered))
            {
                var recovered = parsedRecovered.Config;
                LastLoadWarning = $"配置文件损坏，已备份为 {Path.GetFileName(backup)}，并从最近可用副本恢复。";
                ApplyApiKeyState(parsedRecovered);
                try
                {
                    SaveConfig(recovered);
                    if (parsedRecovered.KeyState == ApiKeyState.LegacyPlaintext) _apiKeyMigrated = true;
                }
                catch { _configWriteBlocked = true; }
                return recovered;
            }
            LastLoadWarning = $"配置文件无法读取，已备份为 {Path.GetFileName(backup)} 并恢复默认设置。";
            var defaults = AnchorConfig.CreateDefault();
            try { SaveConfig(defaults); } catch { /* leave the corrupt file in place */ }
            return defaults;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A transient sharing/lock error must never be treated as corruption and must never
            // overwrite the original file with defaults. Keep the main file intact and refuse writes
            // for this session; use the last-known-good snapshot if one is available.
            _configWriteBlocked = true;
            if (TryLoadConfigFile(Paths.ConfigBackupFile, out var parsedRecovered))
            {
                var recovered = parsedRecovered.Config;
                ApplyApiKeyState(parsedRecovered);
                LastLoadWarning = $"配置文件暂时无法读取（可能被其他程序占用），已使用最近可用副本恢复；为保护原文件，本次运行不会覆盖 config.json，请关闭占用程序后重启锚点。";
                return recovered;
            }
            LastLoadWarning = $"配置文件暂时无法读取（可能被其他程序占用）。本次使用内存中的默认设置且不会覆盖原文件；请关闭占用程序后重启锚点。";
            return AnchorConfig.CreateDefault();
        }
    }

    public void SaveConfig(AnchorConfig config)
    {
        if (_configWriteBlocked)
            throw new IOException("配置文件暂时无法读取；为避免覆盖原文件，本次运行暂停保存设置。请关闭占用程序后重启锚点。");
        var json = SerializeConfigForStorage(config);
        WriteAtomic(Paths.ConfigFile, json);
        try { WriteAtomic(Paths.ConfigBackupFile, json); } catch { /* main file is already safely written */ }
        if (_apiKeyUnreadable && !string.IsNullOrWhiteSpace(config.Ai?.ApiKey))
        {
            // The user supplied a replacement key. The old unreadable ciphertext no longer needs
            // to be preserved once the new one has been written safely.
            _apiKeyUnreadable = false;
            _unreadableApiKeyToken = null;
        }
    }

    /// <summary>Persists a delayed loosening change. The snapshot carries the API key only as DPAPI ciphertext.</summary>
    public void SavePendingConfigChange(AnchorConfig candidate, DateTime effectiveAtUtc,
        long monotonicDeadlineMs = 0, long monotonicUptimeAtWrite = 0)
    {
        if (_configWriteBlocked)
            throw new IOException("配置文件暂时无法读取；为避免覆盖原文件，本次运行暂停保存设置。请关闭占用程序后重启锚点。");
        var file = new PendingConfigFile
        {
            EffectiveAtUtc = effectiveAtUtc.ToUniversalTime(),
            ConfigJson = SerializeConfigForStorage(candidate),
            MonotonicDeadlineMs = monotonicDeadlineMs,
            MonotonicUptimeAtWrite = monotonicUptimeAtWrite,
        };
        WriteAtomic(Paths.PendingConfigFile, JsonSerializer.Serialize(file, JsonOptions));
    }

    public (AnchorConfig Config, DateTime EffectiveAtUtc, long MonotonicDeadlineMs, long MonotonicUptimeAtWrite)? LoadPendingConfigChange()
    {
        try
        {
            if (!File.Exists(Paths.PendingConfigFile)) return null;
            var raw = ReadAllTextWithRetry(Paths.PendingConfigFile);
            var file = JsonSerializer.Deserialize<PendingConfigFile>(raw, JsonOptions);
            if (file is null || file.Applied || string.IsNullOrWhiteSpace(file.ConfigJson)) return null;
            var parsed = ParseConfig(file.ConfigJson);
            return (parsed.Config, file.EffectiveAtUtc.ToUniversalTime(), file.MonotonicDeadlineMs, file.MonotonicUptimeAtWrite);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public void ClearPendingConfigChange()
    {
        try
        {
            if (File.Exists(Paths.PendingConfigFile)) File.Delete(Paths.PendingConfigFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // If deletion fails, leave an applied marker so a stale snapshot can never overwrite
            // later settings after a restart.
            try { WriteAtomic(Paths.PendingConfigFile, "{\"Applied\":true}"); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Makes an update-backup copy of config.json with the AI API key removed. The original file
    /// (and the live configuration) stay untouched. Use this rather than File.Copy for backups.
    /// </summary>
    public static void WriteRedactedConfigCopy(string sourceConfigPath, string destinationPath)
    {
        var raw = ReadAllTextWithRetry(sourceConfigPath);
        try
        {
            var config = JsonSerializer.Deserialize<AnchorConfig>(raw, JsonOptions)
                ?? throw new JsonException("Config file was empty.");
            config.Ai ??= new AiJudgeConfig();
            config.Ai.ApiKey = "";
            WriteAtomic(destinationPath, JsonSerializer.Serialize(config, JsonOptions));
        }
        catch (JsonException)
        {
            // A corrupt config must not block an update backup or leave a plaintext key in it.
            // Fall back to the same JSON-text redaction used for corrupt diagnostic copies.
            WriteAtomic(destinationPath, ApiKeyJsonRegex.Replace(raw, "$1\"\""));
        }
    }

    public DailyUsage? LoadUsage(string date)
    {
        var file = Paths.UsageFile(date);
        var backupPath = Paths.UsageBackupFile(date);
        if (!File.Exists(file))
        {
            if (File.Exists(backupPath) && TryLoadUsageFile(backupPath, date, out var recovered))
            {
                LastLoadWarning = "主用量文件不存在，已从最近可用副本恢复。";
                try { SaveUsage(recovered); } catch { /* the recovered copy remains readable */ }
                return recovered;
            }
            return null;
        }
        try
        {
            var raw = ReadAllTextWithRetry(file);
            var usage = ParseUsage(raw, date);
            RefreshUsageBackup(file, backupPath, raw);
            return usage;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backup = Path.Combine(Paths.UsageDir, $"usage-{date}.corrupt-{DateTime.Now:HHmmss}.json");
            try { File.Copy(file, backup, overwrite: true); } catch { /* best effort */ }
            if (File.Exists(backupPath) && TryLoadUsageFile(backupPath, date, out var restored))
            {
                LastLoadWarning = $"用量文件损坏，已备份为 {Path.GetFileName(backup)}，并从最近可用副本恢复。";
                try { SaveUsage(restored); } catch { /* keep the corrupted file backed up */ }
                return restored;
            }
            LastLoadWarning = $"今日用量文件无法读取，已备份为 {Path.GetFileName(backup)} 并重新开始统计。";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Do not turn a transient lock into empty usage and then overwrite the original file.
            lock (_usageBlockSync) _usageWriteBlocked.Add(date);
            if (File.Exists(backupPath) && TryLoadUsageFile(backupPath, date, out var restored))
            {
                LastLoadWarning = $"用量文件暂时无法读取（可能被其他程序占用），已使用最近可用副本；本次运行不会覆盖原文件，请关闭占用程序后重启锚点。";
                return restored;
            }
            LastLoadWarning = $"用量文件暂时无法读取（可能被其他程序占用）；本次运行保留原文件、不会用空数据覆盖，今日的新增用量暂时只在内存中，请关闭占用程序后重启锚点。";
            return null;
        }
    }

    /// <summary>
    /// Read-only history lookup. It never restores a missing main file from the backup and never
    /// writes diagnostics, so deleting a day's usage file is not undone by opening the history page.
    /// </summary>
    public DailyUsage? LoadUsageReadOnly(string date)
    {
        var file = Paths.UsageFile(date);
        if (!File.Exists(file)) return null;
        try
        {
            var raw = ReadAllTextWithRetry(file);
            return ParseUsage(raw, date);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool SaveUsage(DailyUsage usage)
    {
        bool writeBlocked;
        lock (_usageBlockSync) writeBlocked = _usageWriteBlocked.Contains(usage.Date);
        if (writeBlocked)
        {
            // A read error at startup must not permanently suppress writes for the rest of the day.
            // Keep refusing only while the existing main file is still unreadable.
            var path = Paths.UsageFile(usage.Date);
            if (File.Exists(path))
            {
                try
                {
                    // A readable but corrupt/partial file is still not safe to overwrite with an old
                    // in-memory snapshot. Require valid JSON with the expected usage shape first.
                    _ = ParseUsage(ReadAllTextWithRetry(path), usage.Date);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
                {
                    return false;
                }
            }
            lock (_usageBlockSync) _usageWriteBlocked.Remove(usage.Date);
        }
        var json = JsonSerializer.Serialize(usage, JsonOptions);
        try { WriteAtomic(Paths.UsageFile(usage.Date), json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        try { WriteAtomic(Paths.UsageBackupFile(usage.Date), json); } catch { /* main file is already safely written */ }
        return true;
    }

    /// <summary>Dates that have a real usage-YYYY-MM-DD.json file (corrupt backups and other files are ignored).</summary>
    public List<DateTime> ListUsageDates()
    {
        var dates = new List<DateTime>();
        try
        {
            if (!Directory.Exists(Paths.UsageDir)) return dates;
            foreach (var file in Directory.EnumerateFiles(Paths.UsageDir, "usage-*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith("usage-", StringComparison.Ordinal)) continue;
                if (DateTime.TryParseExact(name[6..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    dates.Add(date.Date);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable usage folder simply means no history is available right now.
        }
        dates.Sort();
        return dates;
    }

    /// <summary>Saved weekly/monthly AI review for a period start, or null when missing/unreadable.</summary>
    public SavedReview? LoadReview(string kind, DateTime periodStart)
    {
        var normalizedKind = NormalizeReviewKind(kind);
        if (normalizedKind is null) return null;
        var file = ReviewFile(normalizedKind, periodStart);
        if (!File.Exists(file)) return null;
        try
        {
            var review = JsonSerializer.Deserialize<SavedReview>(File.ReadAllText(file), JsonOptions);
            if (review is null) return null;
            review.Kind = normalizedKind;
            review.PeriodStart = periodStart.Date;
            review.Summary ??= "";
            review.UnlockReasons ??= "";
            review.Highlights ??= new();
            review.Improvements ??= new();
            review.Suggestions ??= new();
            foreach (var suggestion in review.Suggestions)
            {
                if (string.IsNullOrWhiteSpace(suggestion.Id)) suggestion.Id = Guid.NewGuid().ToString("N");
                suggestion.Kind ??= "";
                suggestion.Target ??= "";
                suggestion.Name ??= "";
                suggestion.Reason ??= "";
            }
            return review;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveReview(SavedReview review)
    {
        var normalizedKind = NormalizeReviewKind(review.Kind)
            ?? throw new ArgumentException("Review kind must be week or month.", nameof(review));
        review.Kind = normalizedKind;
        review.PeriodStart = review.PeriodStart.Date;
        review.PeriodEnd = review.PeriodEnd.Date;
        review.Summary ??= "";
        review.UnlockReasons ??= "";
        review.Highlights ??= new();
        review.Improvements ??= new();
        review.Suggestions ??= new();
        WriteAtomic(ReviewFile(normalizedKind, review.PeriodStart), JsonSerializer.Serialize(review, JsonOptions));
    }

    public bool ReviewReminderShown(DateTime weekStart) => File.Exists(ReminderMarker(weekStart));

    public void MarkReviewReminderShown(DateTime weekStart)
        => WriteAtomic(ReminderMarker(weekStart), weekStart.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    private string ReviewFile(string kind, DateTime periodStart)
        => Path.Combine(Paths.ReviewsDir, $"review-{kind}-{periodStart.Date:yyyy-MM-dd}.json");

    private string ReminderMarker(DateTime weekStart)
        => Path.Combine(Paths.ReviewsDir, $"reminded-week-{weekStart.Date:yyyy-MM-dd}.marker");

    private static string? NormalizeReviewKind(string? kind)
    {
        var value = (kind ?? "").Trim().ToLowerInvariant();
        return value is "week" or "month" ? value : null;
    }

    private enum ApiKeyState
    {
        None,
        Protected,
        LegacyPlaintext,
        Unreadable,
    }

    private sealed record ParsedConfig(AnchorConfig Config, ApiKeyState KeyState, string? RawStoredKey);

    private static ParsedConfig ParseConfig(string raw)
    {
        var config = JsonSerializer.Deserialize<AnchorConfig>(raw, JsonOptions);
        if (config is null) throw new JsonException("Config file was empty.");
        config.AppRules ??= new();
        config.SiteRules ??= new();
        config.UnlockTicketsPerDay = Math.Clamp(config.UnlockTicketsPerDay, 0, 20);
        config.UnlockWaitSeconds = Math.Clamp(config.UnlockWaitSeconds, 0, 3600);
        config.UnlockDurationMinutes = Math.Clamp(config.UnlockDurationMinutes, 1, 480);
        config.IdleThresholdSeconds = Math.Clamp(config.IdleThresholdSeconds, 10, 3600);
        config.QuotaReminderPercent = Math.Clamp(config.QuotaReminderPercent, 0, 99);
        config.UnlockReminderSeconds = Math.Clamp(config.UnlockReminderSeconds, 0, 600);
        config.Ai ??= new AiJudgeConfig();
        if (string.IsNullOrWhiteSpace(config.Ai.Endpoint)) config.Ai.Endpoint = AiJudgeConfig.DefaultEndpoint;
        if (string.IsNullOrWhiteSpace(config.Ai.Model)) config.Ai.Model = AiJudgeConfig.DefaultModel;
        var storedKey = config.Ai.ApiKey ?? "";
        config.Ai.ApiKey = storedKey;
        config.Ai.FallbackUnlockMinutes = Math.Clamp(config.Ai.FallbackUnlockMinutes, 1, 30);
        config.Ai.TimeoutSeconds = Math.Clamp(config.Ai.TimeoutSeconds, 1, 120);
        config.Ai.MaxRounds = Math.Clamp(config.Ai.MaxRounds, 1, 10);
        config.NightLock ??= new NightLockConfig();
        RuleEvaluator.SanitizeNightLock(config.NightLock);
        RuleEvaluator.SanitizeServiceConfig(config);
        var keyState = ApiKeyState.None;
        string? unreadableToken = null;
        if (storedKey.Length > 0)
        {
            if (DpapiSecretProtector.IsProtected(storedKey))
            {
                try
                {
                    config.Ai.ApiKey = DpapiSecretProtector.Unprotect(storedKey);
                    keyState = ApiKeyState.Protected;
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
                {
                    // Keep the ciphertext untouched on disk; AI clients see an empty key and the
                    // user gets an explicit warning instead of the key silently disappearing.
                    config.Ai.ApiKey = "";
                    keyState = ApiKeyState.Unreadable;
                    unreadableToken = storedKey;
                }
            }
            else
            {
                keyState = ApiKeyState.LegacyPlaintext;
            }
        }
        return new ParsedConfig(config, keyState, unreadableToken);
    }

    private void ApplyApiKeyState(ParsedConfig parsed)
    {
        _apiKeyUnreadable = parsed.KeyState == ApiKeyState.Unreadable;
        _unreadableApiKeyToken = parsed.RawStoredKey;
        if (_apiKeyUnreadable)
            AppendWarning("之前保存的 AI API Key 无法在当前 Windows 用户下解密。原密文已保留，请在设置页重新填写 API Key。");
    }

    private void AppendWarning(string message)
    {
        if (string.IsNullOrWhiteSpace(LastLoadWarning)) LastLoadWarning = message;
        else LastLoadWarning += " " + message;
    }

    private string SerializeConfigForStorage(AnchorConfig config)
    {
        // Clone through JSON so the live (decrypted) configuration is never mutated by storage.
        var copy = JsonSerializer.Deserialize<AnchorConfig>(JsonSerializer.Serialize(config, JsonOptions), JsonOptions)
            ?? throw new InvalidOperationException("Unable to clone configuration for storage.");
        copy.Ai ??= new AiJudgeConfig();
        var key = copy.Ai.ApiKey ?? "";
        if (_apiKeyUnreadable && string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(_unreadableApiKeyToken))
            key = _unreadableApiKeyToken;
        if (!string.IsNullOrEmpty(key) && !DpapiSecretProtector.IsProtected(key))
            key = DpapiSecretProtector.Protect(key);
        copy.Ai.ApiKey = key;
        return JsonSerializer.Serialize(copy, JsonOptions);
    }

    private static DailyUsage ParseUsage(string raw, string date)
    {
        var usage = JsonSerializer.Deserialize<DailyUsage>(raw, JsonOptions);
        if (usage is null) throw new JsonException("Usage file was empty.");
        usage.AppSeconds ??= new();
        usage.SiteSeconds ??= new();
        usage.BrowserSiteSeconds ??= new();
        usage.UnlockGrants ??= new();
        usage.UnlockGrantDeadlinesMono ??= new();
        usage.Unlocks ??= new();
        usage.Date = date;
        return usage;
    }

    private static string ReadAllTextWithRetry(string path)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                Thread.Sleep(25 * (attempt + 1));
            }
        }
        throw lastError ?? new IOException("Unable to read " + path);
    }

    private bool TryLoadConfigFile(string path, out ParsedConfig parsed)
    {
        parsed = null!;
        if (!File.Exists(path)) return false;
        try
        {
            parsed = ParseConfig(ReadAllTextWithRetry(path));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryLoadUsageFile(string path, string date, out DailyUsage usage)
    {
        usage = null!;
        if (!File.Exists(path)) return false;
        try
        {
            usage = ParseUsage(ReadAllTextWithRetry(path), date);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private void RefreshConfigBackup(AnchorConfig config)
    {
        try { WriteAtomic(Paths.ConfigBackupFile, SerializeConfigForStorage(config)); }
        catch { /* a missing backup must never prevent the config from loading */ }
    }

    private static void RefreshUsageBackup(string file, string backupPath, string raw)
    {
        try
        {
            if (!File.Exists(backupPath) || File.GetLastWriteTimeUtc(backupPath) < File.GetLastWriteTimeUtc(file))
                WriteAtomic(backupPath, raw);
        }
        catch { /* the main usage file is valid; a stale backup is not fatal */ }
    }

    private sealed class PendingConfigFile
    {
        public DateTime EffectiveAtUtc { get; set; }
        public string ConfigJson { get; set; } = "";
        public long MonotonicDeadlineMs { get; set; }
        public long MonotonicUptimeAtWrite { get; set; }
        public bool Applied { get; set; }
    }

    private static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // Unique temp name avoids two writers racing on the same *.tmp file. Flush(true) flushes the
        // file through the OS cache before the atomic rename; there is deliberately no in-place
        // fallback, because truncating the real file is exactly how data gets lost on a crash.
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = Encoding.UTF8.GetBytes(content);
        Exception? lastError = null;
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            // Antivirus / indexers can briefly hold a freshly written file on Windows, so a rename
            // over an existing target may fail transiently. Retry the rename, never the content write.
            for (var attempt = 0; attempt < 7; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastError = ex;
                    Thread.Sleep(12 * (attempt + 1));
                }
            }
            throw lastError ?? new IOException("Unable to replace " + path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort temp cleanup */ }
        }
    }
}
