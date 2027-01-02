namespace Anchor.Core;

/// <summary>
/// Decides whether a settings change makes protection weaker ("loosening"). A loosening change
/// is held for the configured cooling period before it takes effect; tightening can apply at once.
/// The comparison is deliberately conservative: when a change cannot be proven to tighten or keep
/// the same protection, it is treated as loosening.
/// </summary>
public static class ConfigChangePolicy
{
    public static bool IsLoosening(AnchorConfig before, AnchorConfig after)
    {
        if (before is null || after is null) return false;
        if (after.UnlockTicketsPerDay > before.UnlockTicketsPerDay) return true;
        if (after.UnlockWaitSeconds < before.UnlockWaitSeconds) return true;
        if (after.UnlockDurationMinutes > before.UnlockDurationMinutes) return true;
        // A longer idle threshold keeps counting after longer inactivity, so a shorter one is looser.
        if (after.IdleThresholdSeconds < before.IdleThresholdSeconds) return true;
        if (before.AutoStart && !after.AutoStart) return true;

        if (after.Ai is not null && before.Ai is not null)
        {
            if (before.Ai.Enabled && !after.Ai.Enabled) return true;
            if (!before.Ai.AllowWhenUnavailable && after.Ai.AllowWhenUnavailable) return true;
            if (after.Ai.TimeoutSeconds > before.Ai.TimeoutSeconds) return true;
            if (after.Ai.MaxRounds > before.Ai.MaxRounds) return true;
            if (after.Ai.FallbackUnlockMinutes > before.Ai.FallbackUnlockMinutes) return true;
            // With AI enabled, changing the endpoint/model/key can replace the judge with a
            // permissive one (or make AI unavailable and trigger a fallback offer), so it is a
            // loosening change even though the new value might also be stricter.
            if ((before.Ai.Enabled || after.Ai.Enabled)
                && (!string.Equals(before.Ai.Endpoint, after.Ai.Endpoint, StringComparison.Ordinal)
                    || !string.Equals(before.Ai.Model, after.Ai.Model, StringComparison.Ordinal)
                    || !string.Equals(before.Ai.ApiKey, after.Ai.ApiKey, StringComparison.Ordinal)))
                return true;
        }

        if (RulesLoosened(before, after)) return true;
        if (CategoryLimitsLoosened(before, after)) return true;
        if (CategoriesLoosened(before, after)) return true;
        if (NightLoosened(before, after)) return true;
        return false;
    }

    private static bool RulesLoosened(AnchorConfig before, AnchorConfig after)
    {
        var oldApps = before.AppRules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var newApps = after.AppRules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var oldRule in before.AppRules)
        {
            if (!newApps.TryGetValue(oldRule.Id, out var newRule))
            {
                if (oldRule.Enabled) return true;
                continue;
            }
            if (RuleLoosened(oldRule, newRule)) return true;
        }
        // Adding a disabled rule for an app is the explicit opt-out from launcher inheritance.
        // If any launcher rule is enabled, treat that new opt-out as a loosening change too.
        var hasEnabledLauncher = before.AppRules.Any(r => r.Enabled && AppProcessInheritance.IsInheritanceLauncher(r.ProcessName));
        if (hasEnabledLauncher)
        {
            foreach (var newRule in after.AppRules)
            {
                if (!oldApps.ContainsKey(newRule.Id) && !newRule.Enabled) return true;
            }
        }

        var oldSites = before.SiteRules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var newSites = after.SiteRules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var oldRule in before.SiteRules)
        {
            if (!newSites.TryGetValue(oldRule.Id, out var newRule))
            {
                if (oldRule.Enabled) return true;
                continue;
            }
            if (RuleLoosened(oldRule, newRule)) return true;
        }
        return false;
    }

    private static bool RuleLoosened(AppRule oldRule, AppRule newRule)
    {
        if (oldRule.Enabled && !newRule.Enabled) return true;
        if (!oldRule.Enabled) return false;
        if (!string.Equals(RuleEvaluator.NormalizeProcessName(oldRule.ProcessName),
                RuleEvaluator.NormalizeProcessName(newRule.ProcessName), StringComparison.OrdinalIgnoreCase)) return true;
        if (LimitLoosened(oldRule.DailyLimitMinutes, newRule.DailyLimitMinutes)) return true;
        if (CoverageLost(oldRule.BlockedWindows, newRule.BlockedWindows)) return true;
        // Grouping changes which shared quota and unlock target apply; treat any change as loosening
        // unless it is clearly the same mapping.
        if (!string.Equals(RuleEvaluator.NormalizeServiceGroup(oldRule.ServiceGroup),
                RuleEvaluator.NormalizeServiceGroup(newRule.ServiceGroup), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool RuleLoosened(SiteRule oldRule, SiteRule newRule)
    {
        if (oldRule.Enabled && !newRule.Enabled) return true;
        if (!oldRule.Enabled) return false;
        if (!string.Equals(RuleEvaluator.NormalizeDomain(oldRule.Domain),
                RuleEvaluator.NormalizeDomain(newRule.Domain), StringComparison.OrdinalIgnoreCase)) return true;
        if (LimitLoosened(oldRule.DailyLimitMinutes, newRule.DailyLimitMinutes)) return true;
        if (CoverageLost(oldRule.BlockedWindows, newRule.BlockedWindows)) return true;
        if (!string.Equals(RuleEvaluator.NormalizeServiceGroup(oldRule.ServiceGroup),
                RuleEvaluator.NormalizeServiceGroup(newRule.ServiceGroup), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool LimitLoosened(int oldMinutes, int newMinutes)
    {
        if (oldMinutes <= 0) return false; // already unlimited
        return newMinutes <= 0 || newMinutes > oldMinutes;
    }

    private static bool CoverageLost(IEnumerable<TimeWindow>? oldWindows, IEnumerable<TimeWindow>? newWindows)
    {
        var oldCoverage = WindowCoverage(oldWindows);
        var newCoverage = WindowCoverage(newWindows);
        for (var minute = 0; minute < 1440; minute++)
            if (oldCoverage[minute] && !newCoverage[minute]) return true;
        return false;
    }

    private static bool[] WindowCoverage(IEnumerable<TimeWindow>? windows)
    {
        var coverage = new bool[1440];
        if (windows is null) return coverage;
        foreach (var window in windows)
        {
            if (window is null) continue;
            if (!RuleEvaluator.TryParseClock(window.Start, out var start) || !RuleEvaluator.TryParseClock(window.End, out var end)) continue;
            if (start == end) continue;
            var startMinute = (int)start.TotalMinutes;
            var endMinute = (int)end.TotalMinutes;
            for (var minute = 0; minute < 1440; minute++)
            {
                var active = startMinute < endMinute
                    ? minute >= startMinute && minute < endMinute
                    : minute >= startMinute || minute < endMinute;
                if (active) coverage[minute] = true;
            }
        }
        return coverage;
    }

    private static bool CategoryLimitsLoosened(AnchorConfig before, AnchorConfig after)
    {
        var oldLimits = NormalizeLimits(before.CategoryLimits);
        var newLimits = NormalizeLimits(after.CategoryLimits);
        foreach (var key in oldLimits.Keys.Concat(newLimits.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            oldLimits.TryGetValue(key, out var oldMinutes);
            newLimits.TryGetValue(key, out var newMinutes);
            if (LimitLoosened(oldMinutes, newMinutes)) return true;
        }
        return false;
    }

    private static Dictionary<string, int> NormalizeLimits(Dictionary<string, int>? limits)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (limits is null) return result;
        foreach (var pair in limits) result[(pair.Key ?? "").Trim()] = Math.Clamp(pair.Value, 0, 1440);
        return result;
    }

    private static bool CategoriesLoosened(AnchorConfig before, AnchorConfig after)
    {
        var oldMap = NormalizeCategories(before.ServiceCategories);
        var newMap = NormalizeCategories(after.ServiceCategories);
        foreach (var key in oldMap.Keys.Concat(newMap.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            oldMap.TryGetValue(key, out var oldCategory);
            newMap.TryGetValue(key, out var newCategory);
            if (string.Equals(oldCategory, newCategory, StringComparison.OrdinalIgnoreCase)) continue;
            var oldLimit = RuleEvaluator.GetCategoryLimitMinutes(before, oldCategory);
            var newLimit = RuleEvaluator.GetCategoryLimitMinutes(after, newCategory);
            if (oldLimit > 0 && (newLimit <= 0 || newLimit > oldLimit)) return true;
            // Moving a service out of a night-scoped category can remove it from the night lock.
            if (NightCoversService(before, key) && !NightCoversService(after, key)) return true;
        }
        return false;
    }

    private static Dictionary<string, string> NormalizeCategories(Dictionary<string, string>? map)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (map is null) return result;
        foreach (var pair in map)
        {
            var value = (pair.Value ?? "").Trim();
            if (value == "未分类") value = "";
            result[(pair.Key ?? "").Trim()] = value;
        }
        return result;
    }

    private static bool NightCoversService(AnchorConfig config, string serviceId)
    {
        var night = config.NightLock;
        if (night is null || !night.Enabled) return false;
        // Use the same evaluator rules as actual blocking. For an enabled rule, ScopeAll or the
        // selected categories/targets apply. For a ruleless service, IncludeRuleless and the
        // ScopeAll-means-classified rule also apply, so moving it to 未分类 is a real loosening.
        return HasEnabledRuleForService(config, serviceId)
            ? RuleEvaluator.IsNightLockInScope(config, serviceId)
            : RuleEvaluator.IsNightLockRulelessInScope(config, serviceId);
    }

    private static bool HasEnabledRuleForService(AnchorConfig config, string serviceId)
    {
        if (serviceId.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
        {
            var group = RuleEvaluator.NormalizeServiceGroup(serviceId[6..]);
            return config.AppRules.Any(r => r.Enabled && RuleEvaluator.NormalizeServiceGroup(r.ServiceGroup) == group)
                   || config.SiteRules.Any(r => r.Enabled && RuleEvaluator.NormalizeServiceGroup(r.ServiceGroup) == group);
        }
        if (serviceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
            return RuleEvaluator.FindAppRule(config, serviceId[4..]) is { Enabled: true };
        if (serviceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
            return RuleEvaluator.FindSiteRule(config, serviceId[5..]) is { Enabled: true };
        return false;
    }

    private static bool NightLoosened(AnchorConfig before, AnchorConfig after)
    {
        var oldNight = before.NightLock;
        var newNight = after.NightLock;
        if (newNight is null) return oldNight is not null && oldNight.Enabled;
        if (oldNight is null) return false;
        if (oldNight.Enabled && !newNight.Enabled) return true;
        if (oldNight.IncludeRuleless && !newNight.IncludeRuleless) return true;
        if (oldNight.ScopeAll && !newNight.ScopeAll) return true;
        if (!newNight.ScopeAll)
        {
            var newTargets = new HashSet<string>((newNight.ScopeTargets ?? new List<string>()).Select(t => (t ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
            if ((oldNight.ScopeTargets ?? new List<string>()).Any(t => !newTargets.Contains((t ?? "").Trim()))) return true;
            var newCategories = new HashSet<string>((newNight.ScopeCategories ?? new List<string>()).Select(c => (c ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
            if ((oldNight.ScopeCategories ?? new List<string>()).Any(c => !newCategories.Contains((c ?? "").Trim()))) return true;
        }
        // Any minute that used to be inside the night window and no longer is counts as loosening.
        if (CoverageLost(new[] { new TimeWindow { Start = oldNight.Start, End = oldNight.End } },
                new[] { new TimeWindow { Start = newNight.Start, End = newNight.End } })) return true;
        return false;
    }
}
