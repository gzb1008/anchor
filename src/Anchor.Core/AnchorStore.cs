using System.Globalization;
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
    public string UsageDir => Path.Combine(RootDir, "usage");
    public string UsageFile(string date) => Path.Combine(UsageDir, $"usage-{date}.json");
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

    public AnchorStore(AnchorPaths paths)
    {
        Paths = paths;
        Directory.CreateDirectory(Paths.RootDir);
        Directory.CreateDirectory(Paths.UsageDir);
    }

    public AnchorConfig LoadConfig()
    {
        if (!File.Exists(Paths.ConfigFile))
        {
            var defaults = AnchorConfig.CreateDefault();
            SaveConfig(defaults);
            return defaults;
        }
        try
        {
            var config = JsonSerializer.Deserialize<AnchorConfig>(File.ReadAllText(Paths.ConfigFile), JsonOptions);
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
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            var backup = Path.Combine(Paths.RootDir, $"config.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            try { File.Copy(Paths.ConfigFile, backup, overwrite: true); } catch { /* best effort */ }
            LastLoadWarning = $"配置文件无法读取，已备份为 {Path.GetFileName(backup)} 并恢复默认设置。";
            var defaults = AnchorConfig.CreateDefault();
            try { SaveConfig(defaults); } catch { /* leave the corrupt file in place */ }
            return defaults;
        }
    }

    public void SaveConfig(AnchorConfig config) => WriteAtomic(Paths.ConfigFile, JsonSerializer.Serialize(config, JsonOptions));

    public DailyUsage? LoadUsage(string date)
    {
        var file = Paths.UsageFile(date);
        if (!File.Exists(file)) return null;
        try
        {
            var usage = JsonSerializer.Deserialize<DailyUsage>(File.ReadAllText(file), JsonOptions);
            if (usage is null) return null;
            usage.AppSeconds ??= new();
            usage.SiteSeconds ??= new();
            usage.UnlockGrants ??= new();
            usage.Unlocks ??= new();
            usage.Date = date;
            return usage;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            var backup = Path.Combine(Paths.UsageDir, $"usage-{date}.corrupt-{DateTime.Now:HHmmss}.json");
            try { File.Copy(file, backup, overwrite: true); } catch { /* best effort */ }
            LastLoadWarning = $"今日用量文件无法读取，已备份为 {Path.GetFileName(backup)} 并重新开始统计。";
            return null;
        }
    }

    public void SaveUsage(DailyUsage usage) => WriteAtomic(Paths.UsageFile(usage.Date), JsonSerializer.Serialize(usage, JsonOptions));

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

    private static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        // Antivirus / indexers can briefly hold a freshly written file on Windows, so a rename over
        // an existing target may fail transiently. Retry a few times before giving up, then fall
        // back to an in-place overwrite as a last resort.
        Exception? lastError = null;
        for (var attempt = 0; attempt < 7; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, content);
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                try { Thread.Sleep(12 * (attempt + 1)); } catch { /* ignore */ }
            }
        }
        try
        {
            File.WriteAllText(path, content);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore leftover temp */ }
        }
        catch
        {
            throw lastError ?? new IOException("Unable to write " + path);
        }
    }
}
