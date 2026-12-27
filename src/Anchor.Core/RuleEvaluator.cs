using System.Globalization;

namespace Anchor.Core;

/// <summary>Pure, clock-injected rule logic so every boundary can be unit tested.</summary>
public static class RuleEvaluator
{
    public static string NormalizeProcessName(string? raw)
    {
        var s = (raw ?? "").Trim().Trim('"');
        if (s.Length == 0) return "";
        try { s = Path.GetFileName(s); } catch { /* keep the raw value */ }
        s = s.ToLowerInvariant();
        if (!s.EndsWith(".exe", StringComparison.Ordinal)) s += ".exe";
        return s;
    }

    public static string NormalizeDomain(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return "";
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(s, UriKind.Absolute, out var uri)) s = uri.Host;
        }
        else
        {
            var cut = s.IndexOfAny(new[] { '/', '?', '#' });
            if (cut >= 0) s = s[..cut];
            var colon = s.IndexOf(':');
            if (colon >= 0) s = s[..colon];
        }
        s = s.Trim().TrimEnd('.');
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        return s;
    }

    public static string AppKey(string? processName) => "app:" + NormalizeProcessName(processName);
    public static string SiteKey(string? domain) => "site:" + NormalizeDomain(domain);

    public static bool TryParseClock(string? hhmm, out TimeSpan value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(hhmm)) return false;
        var s = hhmm.Trim();
        if (!TimeSpan.TryParseExact(s, new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out value)) return false;
        return value >= TimeSpan.Zero && value < TimeSpan.FromDays(1);
    }

    public static bool IsInWindow(TimeSpan time, TimeWindow window)
    {
        if (!TryParseClock(window.Start, out var start) || !TryParseClock(window.End, out var end)) return false;
        if (start == end) return false;
        if (start < end) return time >= start && time < end;
        return time >= start || time < end; // overnight, e.g. 22:00–08:00
    }

    public static AppRule? FindAppRule(AnchorConfig config, string? processName)
    {
        var p = NormalizeProcessName(processName);
        if (p.Length == 0) return null;
        return config.AppRules
            .Where(r => NormalizeProcessName(r.ProcessName) == p)
            .OrderByDescending(r => r.Enabled)
            .FirstOrDefault();
    }

    /// <summary>Longest suffix match wins, so bilibili.com covers www.bilibili.com and live.bilibili.com.</summary>
    public static SiteRule? FindSiteRule(AnchorConfig config, string? hostOrDomain)
    {
        var host = NormalizeDomain(hostOrDomain);
        if (host.Length == 0) return null;
        return config.SiteRules
            .Where(r =>
            {
                var d = NormalizeDomain(r.Domain);
                return d.Length > 0 && (host == d || host.EndsWith("." + d, StringComparison.Ordinal));
            })
            .OrderByDescending(r => NormalizeDomain(r.Domain).Length)
            .ThenByDescending(r => r.Enabled)
            .FirstOrDefault();
    }

    public static RuleDecision EvaluateApp(AnchorConfig config, DailyUsage usage, string? processName, DateTime now)
    {
        var rule = FindAppRule(config, processName);
        var normalized = NormalizeProcessName(processName);
        var target = "app:" + normalized;
        if (rule is null || !rule.Enabled)
            return Allowed(target, rule?.DisplayName ?? "", 0, 0);
        usage.AppSeconds.TryGetValue(normalized, out var used);
        return Evaluate(target, rule.DisplayName, rule.DailyLimitMinutes, rule.BlockedWindows, used, usage, now, config.NightLock);
    }

    public static RuleDecision EvaluateSite(AnchorConfig config, DailyUsage usage, string? hostOrDomain, DateTime now)
    {
        var rule = FindSiteRule(config, hostOrDomain);
        var host = NormalizeDomain(hostOrDomain);
        if (rule is null || !rule.Enabled)
            return Allowed("site:" + host, rule?.DisplayName ?? "", 0, 0);
        var domain = NormalizeDomain(rule.Domain);
        usage.SiteSeconds.TryGetValue(domain, out var used);
        return Evaluate("site:" + domain, rule.DisplayName, rule.DailyLimitMinutes, rule.BlockedWindows, used, usage, now, config.NightLock);
    }

    private static RuleDecision Evaluate(
        string target,
        string ruleName,
        int dailyLimitMinutes,
        List<TimeWindow>? windows,
        int usedSeconds,
        DailyUsage usage,
        DateTime now,
        NightLockConfig? nightLock)
    {
        var limitSeconds = dailyLimitMinutes > 0 ? dailyLimitMinutes * 60 : 0;
        var remaining = limitSeconds > 0 ? Math.Max(0, limitSeconds - usedSeconds) : -1;

        if (usage.UnlockGrants.TryGetValue(target, out var until) && until > now)
        {
            return new RuleDecision
            {
                Allowed = true, Code = DecisionCode.Allowed, Target = target, RuleName = ruleName,
                UsedSeconds = usedSeconds, LimitSeconds = limitSeconds, RemainingSeconds = remaining,
                ActiveUnlock = true, UnlockUntil = until,
            };
        }

        if (nightLock is not null && nightLock.Enabled && IsInWindow(now.TimeOfDay, new TimeWindow { Start = nightLock.Start, End = nightLock.End }))
        {
            return new RuleDecision
            {
                Allowed = false, Code = DecisionCode.NightBlocked, Target = target, RuleName = ruleName,
                Message = $"现在是统一夜间禁用时段（{nightLock.Start}–{nightLock.End}）",
                UsedSeconds = usedSeconds, LimitSeconds = limitSeconds, RemainingSeconds = remaining,
            };
        }

        if (windows is not null)
        {
            var time = now.TimeOfDay;
            foreach (var w in windows)
            {
                if (!IsInWindow(time, w)) continue;
                return new RuleDecision
                {
                    Allowed = false, Code = DecisionCode.ScheduleBlocked, Target = target, RuleName = ruleName,
                    Message = $"现在处于禁用时段（{w.Start}–{w.End}）",
                    UsedSeconds = usedSeconds, LimitSeconds = limitSeconds, RemainingSeconds = remaining,
                };
            }
        }

        if (limitSeconds > 0 && usedSeconds >= limitSeconds)
        {
            return new RuleDecision
            {
                Allowed = false, Code = DecisionCode.LimitReached, Target = target, RuleName = ruleName,
                Message = "今天的额度已经用完",
                UsedSeconds = usedSeconds, LimitSeconds = limitSeconds, RemainingSeconds = 0,
            };
        }

        return new RuleDecision
        {
            Allowed = true, Code = DecisionCode.Allowed, Target = target, RuleName = ruleName,
            UsedSeconds = usedSeconds, LimitSeconds = limitSeconds, RemainingSeconds = remaining,
        };
    }

    private static RuleDecision Allowed(string target, string ruleName, int usedSeconds, int limitSeconds) => new()
    {
        Allowed = true, Code = DecisionCode.Allowed, Target = target, RuleName = ruleName,
        UsedSeconds = usedSeconds, LimitSeconds = limitSeconds,
    };

    /// <summary>
    /// True once a rule with a finite daily limit has used at least the reminder threshold (default 80%)
    /// but has not reached/exceeded the limit yet. At 100% the normal block takes over instead.
    /// </summary>
    public static bool IsQuotaNearingLimit(int usedSeconds, int limitMinutes, int thresholdPercent = 80)
    {
        if (limitMinutes <= 0 || usedSeconds <= 0) return false;
        var limitSeconds = (long)limitMinutes * 60;
        return usedSeconds < limitSeconds && (long)usedSeconds * 100 >= limitSeconds * thresholdPercent;
    }

    /// <summary>True when the global night lock is enabled and the local clock is inside its daily window. Unlock grants bypass it elsewhere.</summary>
    public static bool IsNightLockActive(AnchorConfig config, DateTime now)
        => config.NightLock is not null && config.NightLock.Enabled
           && IsInWindow(now.TimeOfDay, new TimeWindow { Start = config.NightLock.Start, End = config.NightLock.End });

    public static void SanitizeNightLock(NightLockConfig? night)
    {
        if (night is null) return;
        if (string.IsNullOrWhiteSpace(night.Start)) night.Start = "00:00";
        if (string.IsNullOrWhiteSpace(night.End)) night.End = "07:00";
        if (!TryParseClock(night.Start, out var start) || !TryParseClock(night.End, out var end) || start == end)
        {
            night.Start = "00:00";
            night.End = "07:00";
        }
    }
}
