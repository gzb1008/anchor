using System.Globalization;

namespace Anchor.Core;

/// <summary>Pure, clock-injected rule logic so every boundary can be unit tested.</summary>
public static class RuleEvaluator
{
    public static string NormalizeServiceGroup(string? raw) => (raw ?? "").Trim().ToLowerInvariant();

    public static void SanitizeServiceConfig(AnchorConfig config)
    {
        foreach (var r in config.AppRules) r.ServiceGroup = (r.ServiceGroup ?? "").Trim();
        foreach (var r in config.SiteRules) r.ServiceGroup = (r.ServiceGroup ?? "").Trim();
        config.UsageCategories ??= new List<string> { "学习", "工作", "娱乐", "社交", "游戏", "其他" };
        var categories = config.UsageCategories
            .Select(c => (c ?? "").Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(30)
            .ToList();
        if (categories.Count == 0) categories = new List<string> { "学习", "工作", "娱乐", "社交", "游戏", "其他" };
        config.UsageCategories = categories;
        config.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.ServiceCategories)
        {
            var key = (pair.Key ?? "").Trim();
            var value = (pair.Value ?? "").Trim();
            if (key.Length > 0 && value.Length > 0) cleaned[key] = value;
        }
        config.ServiceCategories = cleaned;
    }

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

    /// <summary>Normalized service id: explicit group if the rule belongs to one, otherwise its own target key.</summary>
    public static string ServiceId(AnchorConfig config, string? target)
    {
        var raw = (target ?? "").Trim();
        if (raw.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var p = NormalizeProcessName(raw[4..]);
            var rule = FindAppRule(config, p);
            var g = NormalizeServiceGroup(rule?.ServiceGroup);
            return g.Length > 0 ? "group:" + g : "app:" + p;
        }
        if (raw.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var d = NormalizeDomain(raw[5..]);
            var rule = FindSiteRule(config, d);
            var g = NormalizeServiceGroup(rule?.ServiceGroup);
            return g.Length > 0 ? "group:" + g : "site:" + d;
        }
        return raw;
    }

    public static string GrantKey(AnchorConfig config, string target) => ServiceId(config, target);

    /// <summary>Sum of app + site seconds for all rules sharing this target's explicit service group (or its own bucket).</summary>
    public static int GetCombinedUsedSeconds(AnchorConfig config, DailyUsage usage, string? target)
    {
        var raw = (target ?? "").Trim();
        var serviceId = ServiceId(config, raw);
        if (serviceId.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = serviceId[6..];
            var total = 0;
            foreach (var r in config.AppRules)
            {
                if (NormalizeServiceGroup(r.ServiceGroup) != group) continue;
                var p = NormalizeProcessName(r.ProcessName);
                if (usage.AppSeconds.TryGetValue(p, out var s)) total += s;
            }
            foreach (var r in config.SiteRules)
            {
                if (NormalizeServiceGroup(r.ServiceGroup) != group) continue;
                var d = NormalizeDomain(r.Domain);
                if (usage.SiteSeconds.TryGetValue(d, out var s)) total += s;
            }
            return total;
        }
        if (serviceId.StartsWith("app:", StringComparison.Ordinal))
        {
            var p = serviceId[4..];
            return usage.AppSeconds.TryGetValue(p, out var s) ? s : 0;
        }
        if (serviceId.StartsWith("site:", StringComparison.Ordinal))
        {
            var d = serviceId[5..];
            return usage.SiteSeconds.TryGetValue(d, out var s) ? s : 0;
        }
        return 0;
    }

    /// <summary>
    /// Effective daily limit for a target. Explicit service groups share the strictest positive limit among their
    /// enabled member rules (0/unlimited if all enabled members are unlimited).
    /// </summary>
    public static int GetEffectiveLimitMinutes(AnchorConfig config, string? target)
    {
        var serviceId = ServiceId(config, target);
        if (serviceId.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = serviceId[6..];
            var limits = config.AppRules.Where(r => r.Enabled && NormalizeServiceGroup(r.ServiceGroup) == group)
                .Select(r => r.DailyLimitMinutes)
                .Concat(config.SiteRules.Where(r => r.Enabled && NormalizeServiceGroup(r.ServiceGroup) == group).Select(r => r.DailyLimitMinutes))
                .Where(m => m > 0)
                .ToList();
            return limits.Count > 0 ? limits.Min() : 0;
        }
        if (serviceId.StartsWith("app:", StringComparison.Ordinal))
        {
            var rule = FindAppRule(config, serviceId[4..]);
            return rule is { Enabled: true } ? rule.DailyLimitMinutes : 0;
        }
        if (serviceId.StartsWith("site:", StringComparison.Ordinal))
        {
            var rule = FindSiteRule(config, serviceId[5..]);
            return rule is { Enabled: true } ? rule.DailyLimitMinutes : 0;
        }
        return 0;
    }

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
        var used = GetCombinedUsedSeconds(config, usage, target);
        var limitMinutes = GetEffectiveLimitMinutes(config, target);
        return Evaluate(target, rule.DisplayName, limitMinutes, rule.BlockedWindows, used, usage, now, config.NightLock, GrantKey(config, target));
    }

    public static RuleDecision EvaluateSite(AnchorConfig config, DailyUsage usage, string? hostOrDomain, DateTime now)
    {
        var rule = FindSiteRule(config, hostOrDomain);
        var host = NormalizeDomain(hostOrDomain);
        if (rule is null || !rule.Enabled)
            return Allowed("site:" + host, rule?.DisplayName ?? "", 0, 0);
        var domain = NormalizeDomain(rule.Domain);
        var target = "site:" + domain;
        var used = GetCombinedUsedSeconds(config, usage, target);
        var limitMinutes = GetEffectiveLimitMinutes(config, target);
        return Evaluate(target, rule.DisplayName, limitMinutes, rule.BlockedWindows, used, usage, now, config.NightLock, GrantKey(config, target));
    }

    private static RuleDecision Evaluate(
        string target,
        string ruleName,
        int dailyLimitMinutes,
        List<TimeWindow>? windows,
        int usedSeconds,
        DailyUsage usage,
        DateTime now,
        NightLockConfig? nightLock,
        string grantKey)
    {
        var limitSeconds = dailyLimitMinutes > 0 ? dailyLimitMinutes * 60 : 0;
        var remaining = limitSeconds > 0 ? Math.Max(0, limitSeconds - usedSeconds) : -1;

        if ((usage.UnlockGrants.TryGetValue(grantKey, out var until) && until > now)
            || (grantKey != target && usage.UnlockGrants.TryGetValue(target, out until) && until > now))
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

    public static string ServiceNameForGrant(AnchorConfig config, string targetOrGroupKey)
    {
        var key = (targetOrGroupKey ?? "").Trim();
        if (key.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
        {
            var g = NormalizeServiceGroup(key[6..]);
            var app = config.AppRules.FirstOrDefault(r => NormalizeServiceGroup(r.ServiceGroup) == g && !string.IsNullOrWhiteSpace(r.DisplayName));
            var site = config.SiteRules.FirstOrDefault(r => NormalizeServiceGroup(r.ServiceGroup) == g && !string.IsNullOrWhiteSpace(r.DisplayName));
            return app?.DisplayName ?? site?.DisplayName ?? key[6..];
        }
        if (key.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var p = NormalizeProcessName(key[4..]);
            var rule = FindAppRule(config, p);
            return string.IsNullOrWhiteSpace(rule?.DisplayName) ? p : rule!.DisplayName!;
        }
        if (key.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var d = NormalizeDomain(key[5..]);
            var rule = FindSiteRule(config, d);
            return string.IsNullOrWhiteSpace(rule?.DisplayName) ? d : rule!.DisplayName!;
        }
        return key;
    }

    /// <summary>
    /// Daily usage rows for the dashboard: explicit service groups merge their app + site rules into one row;
    /// every other tracked app/site (including ones with no rule or unlimited rules) gets its own row.
    /// </summary>
    public static List<ServiceUsageInfo> BuildServiceUsage(AnchorConfig config, DailyUsage usage)
    {
        var map = new Dictionary<string, UsageAcc>(StringComparer.OrdinalIgnoreCase);
        UsageAcc Get(string id) => map.TryGetValue(id, out var a) ? a : map[id] = new UsageAcc { ServiceId = id };

        var ruledApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ruledSites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in config.AppRules)
        {
            var p = NormalizeProcessName(r.ProcessName);
            if (p.Length == 0) continue;
            ruledApps.Add(p);
            var group = NormalizeServiceGroup(r.ServiceGroup);
            var id = group.Length > 0 ? "group:" + group : "app:" + p;
            var a = Get(id);
            a.GroupKey = group;
            a.HasAppRule = true;
            a.Enabled |= r.Enabled;
            if (r.Enabled && r.DailyLimitMinutes > 0) a.EnabledLimits.Add(r.DailyLimitMinutes);
            if (!string.IsNullOrWhiteSpace(r.DisplayName)) a.Names.Add(r.DisplayName.Trim());
            a.UsedSeconds += LookupSeconds(usage.AppSeconds, p);
        }
        foreach (var r in config.SiteRules)
        {
            var d = NormalizeDomain(r.Domain);
            if (d.Length == 0) continue;
            ruledSites.Add(d);
            var group = NormalizeServiceGroup(r.ServiceGroup);
            var id = group.Length > 0 ? "group:" + group : "site:" + d;
            var a = Get(id);
            a.GroupKey = group;
            a.HasSiteRule = true;
            a.Enabled |= r.Enabled;
            if (r.Enabled && r.DailyLimitMinutes > 0) a.EnabledLimits.Add(r.DailyLimitMinutes);
            if (!string.IsNullOrWhiteSpace(r.DisplayName)) a.Names.Add(r.DisplayName.Trim());
            a.UsedSeconds += LookupSeconds(usage.SiteSeconds, d);
        }

        foreach (var pair in usage.AppSeconds)
        {
            var p = NormalizeProcessName(pair.Key);
            if (p.Length == 0 || p == "anchor.exe" || ruledApps.Contains(p)) continue;
            var a = Get("app:" + p);
            a.UsedSeconds += pair.Value;
            if (string.IsNullOrWhiteSpace(a.FallbackName)) a.FallbackName = p;
        }
        foreach (var pair in usage.SiteSeconds)
        {
            var d = NormalizeDomain(pair.Key);
            if (d.Length == 0 || ruledSites.Contains(d)) continue;
            // A tracked hosted page that already maps to a rule bucket was accounted for in the rule loop.
            if (config.SiteRules.Any(r => NormalizeServiceGroup(r.ServiceGroup).Length == 0 && NormalizeDomain(r.Domain) == d)) continue;
            var a = Get("site:" + d);
            a.UsedSeconds += pair.Value;
            if (string.IsNullOrWhiteSpace(a.FallbackName)) a.FallbackName = d;
        }

        return map.Values
            .Where(a => a.UsedSeconds > 0 || a.HasAppRule || a.HasSiteRule)
            .Select(a => new ServiceUsageInfo
            {
                ServiceId = a.ServiceId,
                Name = a.Names.FirstOrDefault() ?? a.FallbackName ?? a.ServiceId,
                KindLabel = a.HasAppRule && a.HasSiteRule
                    ? "应用 + 网站"
                    : a.HasSiteRule || a.ServiceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase) ? "网站" : "应用",
                GroupKey = a.GroupKey,
                HasAppRule = a.HasAppRule,
                HasSiteRule = a.HasSiteRule,
                Enabled = a.Enabled,
                UsedSeconds = a.UsedSeconds,
                LimitMinutes = a.EnabledLimits.Count > 0 ? a.EnabledLimits.Min() : 0,
                Category = config.ServiceCategories is not null && config.ServiceCategories.TryGetValue(a.ServiceId, out var c) ? c : "",
            })
            .OrderByDescending(a => a.UsedSeconds)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int LookupSeconds(Dictionary<string, int> map, string key)
    {
        if (map.TryGetValue(key, out var exact)) return exact;
        foreach (var p in map)
            if (string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return 0;
    }

    private sealed class UsageAcc
    {
        public string ServiceId { get; set; } = "";
        public string GroupKey { get; set; } = "";
        public bool HasAppRule { get; set; }
        public bool HasSiteRule { get; set; }
        public bool Enabled { get; set; }
        public string FallbackName { get; set; } = "";
        public List<string> Names { get; } = new();
        public List<int> EnabledLimits { get; } = new();
        public int UsedSeconds { get; set; }
    }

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

    /// <summary>
    /// True once a finite daily quota has at most three minutes left but is not exhausted yet. The fixed
    /// "only 3 minutes left" reminder uses this boundary; quotas shorter than 3 minutes trigger it as soon
    /// as any time has been used.
    /// </summary>
    public static bool IsQuotaFinalStretch(int usedSeconds, int limitMinutes)
    {
        if (limitMinutes <= 0 || usedSeconds <= 0) return false;
        var limitSeconds = (long)limitMinutes * 60;
        return usedSeconds < limitSeconds && limitSeconds - usedSeconds <= 180;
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
