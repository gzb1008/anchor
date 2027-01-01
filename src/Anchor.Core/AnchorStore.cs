using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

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

    public AnchorPaths Paths { get; }
    public string? LastLoadWarning { get; private set; }
    private bool _configWriteBlocked;
    private readonly HashSet<string> _usageWriteBlocked = new(StringComparer.Ordinal);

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
        if (!File.Exists(Paths.ConfigFile))
        {
            if (TryLoadConfigFile(Paths.ConfigBackupFile, out var fromBackup))
            {
                LastLoadWarning = "主配置文件不存在，已从最近可用副本恢复。";
                try { SaveConfig(fromBackup); } catch { _configWriteBlocked = true; }
                return fromBackup;
            }
            var defaults = AnchorConfig.CreateDefault();
            SaveConfig(defaults);
            return defaults;
        }
        try
        {
            var config = ParseConfig(ReadAllTextWithRetry(Paths.ConfigFile));
            RefreshConfigBackup(config);
            return config;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backup = Path.Combine(Paths.RootDir, $"config.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            try { File.Copy(Paths.ConfigFile, backup, overwrite: true); } catch { /* best effort */ }
            if (TryLoadConfigFile(Paths.ConfigBackupFile, out var recovered))
            {
                LastLoadWarning = $"配置文件损坏，已备份为 {Path.GetFileName(backup)}，并从最近可用副本恢复。";
                try { SaveConfig(recovered); } catch { _configWriteBlocked = true; }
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
            if (TryLoadConfigFile(Paths.ConfigBackupFile, out var recovered))
            {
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
        var json = JsonSerializer.Serialize(config, JsonOptions);
        WriteAtomic(Paths.ConfigFile, json);
        try { WriteAtomic(Paths.ConfigBackupFile, json); } catch { /* main file is already safely written */ }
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
            _usageWriteBlocked.Add(date);
            if (File.Exists(backupPath) && TryLoadUsageFile(backupPath, date, out var restored))
            {
                LastLoadWarning = $"用量文件暂时无法读取（可能被其他程序占用），已使用最近可用副本；本次运行不会覆盖原文件，请关闭占用程序后重启锚点。";
                return restored;
            }
            LastLoadWarning = $"用量文件暂时无法读取（可能被其他程序占用）；本次运行保留原文件、不会用空数据覆盖，今日的新增用量暂时只在内存中，请关闭占用程序后重启锚点。";
            return null;
        }
    }

    public void SaveUsage(DailyUsage usage)
    {
        if (_usageWriteBlocked.Contains(usage.Date)) return;
        var json = JsonSerializer.Serialize(usage, JsonOptions);
        WriteAtomic(Paths.UsageFile(usage.Date), json);
        try { WriteAtomic(Paths.UsageBackupFile(usage.Date), json); } catch { /* main file is already safely written */ }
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

    private static AnchorConfig ParseConfig(string raw)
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
        config.Ai.ApiKey ??= "";
        config.Ai.TimeoutSeconds = Math.Clamp(config.Ai.TimeoutSeconds, 1, 120);
        config.Ai.MaxRounds = Math.Clamp(config.Ai.MaxRounds, 1, 10);
        config.NightLock ??= new NightLockConfig();
        RuleEvaluator.SanitizeNightLock(config.NightLock);
        RuleEvaluator.SanitizeServiceConfig(config);
        return config;
    }

    private static DailyUsage ParseUsage(string raw, string date)
    {
        var usage = JsonSerializer.Deserialize<DailyUsage>(raw, JsonOptions);
        if (usage is null) throw new JsonException("Usage file was empty.");
        usage.AppSeconds ??= new();
        usage.SiteSeconds ??= new();
        usage.UnlockGrants ??= new();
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

    private bool TryLoadConfigFile(string path, out AnchorConfig config)
    {
        config = null!;
        if (!File.Exists(path)) return false;
        try
        {
            config = ParseConfig(ReadAllTextWithRetry(path));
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
        try { WriteAtomic(Paths.ConfigBackupFile, JsonSerializer.Serialize(config, JsonOptions)); }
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
