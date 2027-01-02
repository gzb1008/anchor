namespace Anchor.Core;

/// <summary>
/// Applies the difference between the live config and a UI-edited candidate to the pending
/// cooling snapshot. It never re-runs a UI closure: unchanged form fields produce no difference
/// and therefore cannot overwrite queued changes. Rules are matched by Id and dictionaries/list
/// changes are merged by key/membership, so an earlier queued change for another field survives.
/// </summary>
public static class ConfigChangeMerge
{
    public static void MergeIntoPending(AnchorConfig pending, AnchorConfig live, AnchorConfig candidate)
    {
        if (candidate.UnlockTicketsPerDay != live.UnlockTicketsPerDay) pending.UnlockTicketsPerDay = candidate.UnlockTicketsPerDay;
        if (candidate.UnlockWaitSeconds != live.UnlockWaitSeconds) pending.UnlockWaitSeconds = candidate.UnlockWaitSeconds;
        if (candidate.UnlockDurationMinutes != live.UnlockDurationMinutes) pending.UnlockDurationMinutes = candidate.UnlockDurationMinutes;
        if (candidate.AutoStart != live.AutoStart) pending.AutoStart = candidate.AutoStart;
        if (candidate.IdleThresholdSeconds != live.IdleThresholdSeconds) pending.IdleThresholdSeconds = candidate.IdleThresholdSeconds;
        if (candidate.QuotaReminderPercent != live.QuotaReminderPercent) pending.QuotaReminderPercent = candidate.QuotaReminderPercent;
        if (candidate.UnlockReminderSeconds != live.UnlockReminderSeconds) pending.UnlockReminderSeconds = candidate.UnlockReminderSeconds;
        if (candidate.ReminderSound != live.ReminderSound) pending.ReminderSound = candidate.ReminderSound;

        MergeStringList(pending.UsageCategories, live.UsageCategories, candidate.UsageCategories);
        MergeDictionary(pending.ServiceCategories, live.ServiceCategories, candidate.ServiceCategories);
        MergeDictionary(pending.CategoryLimits, live.CategoryLimits, candidate.CategoryLimits);
        MergeAppRules(pending.AppRules, live.AppRules, candidate.AppRules);
        MergeSiteRules(pending.SiteRules, live.SiteRules, candidate.SiteRules);

        if (candidate.Ai is not null && live.Ai is not null)
        {
            if (candidate.Ai.Enabled != live.Ai.Enabled) pending.Ai.Enabled = candidate.Ai.Enabled;
            if (candidate.Ai.ReviewEnabled != live.Ai.ReviewEnabled) pending.Ai.ReviewEnabled = candidate.Ai.ReviewEnabled;
            if (candidate.Ai.Endpoint != live.Ai.Endpoint) pending.Ai.Endpoint = candidate.Ai.Endpoint;
            if (candidate.Ai.Model != live.Ai.Model) pending.Ai.Model = candidate.Ai.Model;
            if (candidate.Ai.ApiKey != live.Ai.ApiKey) pending.Ai.ApiKey = candidate.Ai.ApiKey;
            if (candidate.Ai.TimeoutSeconds != live.Ai.TimeoutSeconds) pending.Ai.TimeoutSeconds = candidate.Ai.TimeoutSeconds;
            if (candidate.Ai.AllowWhenUnavailable != live.Ai.AllowWhenUnavailable) pending.Ai.AllowWhenUnavailable = candidate.Ai.AllowWhenUnavailable;
            if (candidate.Ai.MaxRounds != live.Ai.MaxRounds) pending.Ai.MaxRounds = candidate.Ai.MaxRounds;
            if (candidate.Ai.FallbackUnlockMinutes != live.Ai.FallbackUnlockMinutes) pending.Ai.FallbackUnlockMinutes = candidate.Ai.FallbackUnlockMinutes;
        }
        if (candidate.NightLock is not null && live.NightLock is not null)
        {
            if (candidate.NightLock.Enabled != live.NightLock.Enabled) pending.NightLock.Enabled = candidate.NightLock.Enabled;
            if (candidate.NightLock.Start != live.NightLock.Start) pending.NightLock.Start = candidate.NightLock.Start;
            if (candidate.NightLock.End != live.NightLock.End) pending.NightLock.End = candidate.NightLock.End;
            if (candidate.NightLock.ScopeAll != live.NightLock.ScopeAll) pending.NightLock.ScopeAll = candidate.NightLock.ScopeAll;
            if (candidate.NightLock.IncludeRuleless != live.NightLock.IncludeRuleless) pending.NightLock.IncludeRuleless = candidate.NightLock.IncludeRuleless;
            MergeStringList(pending.NightLock.ScopeTargets, live.NightLock.ScopeTargets, candidate.NightLock.ScopeTargets);
            MergeStringList(pending.NightLock.ScopeCategories, live.NightLock.ScopeCategories, candidate.NightLock.ScopeCategories);
        }
    }

    private static void MergeDictionary(Dictionary<string, string> pending, Dictionary<string, string> live, Dictionary<string, string> candidate)
    {
        var keys = live.Keys.Concat(candidate.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var key in keys)
        {
            var hasLive = live.TryGetValue(key, out var oldValue);
            var hasCandidate = candidate.TryGetValue(key, out var newValue);
            if (hasLive && hasCandidate && string.Equals(oldValue, newValue, StringComparison.Ordinal)) continue;
            if (hasCandidate) pending[key] = newValue!;
            else pending.Remove(key);
        }
    }

    private static void MergeDictionary(Dictionary<string, int> pending, Dictionary<string, int> live, Dictionary<string, int> candidate)
    {
        var keys = live.Keys.Concat(candidate.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var key in keys)
        {
            var hasLive = live.TryGetValue(key, out var oldValue);
            var hasCandidate = candidate.TryGetValue(key, out var newValue);
            if (hasLive && hasCandidate && oldValue == newValue) continue;
            if (hasCandidate) pending[key] = newValue;
            else pending.Remove(key);
        }
    }

    private static void MergeStringList(List<string> pending, List<string>? live, List<string>? candidate)
    {
        var oldItems = live ?? new List<string>();
        var newItems = candidate ?? new List<string>();
        var oldSet = new HashSet<string>(oldItems, StringComparer.OrdinalIgnoreCase);
        var newSet = new HashSet<string>(newItems, StringComparer.OrdinalIgnoreCase);
        foreach (var removed in oldSet.Where(x => !newSet.Contains(x)))
            pending.RemoveAll(x => string.Equals(x, removed, StringComparison.OrdinalIgnoreCase));
        foreach (var added in newItems.Where(x => !oldSet.Contains(x)))
            if (!pending.Any(x => string.Equals(x, added, StringComparison.OrdinalIgnoreCase))) pending.Add(added);
    }

    private static void MergeAppRules(List<AppRule> pending, List<AppRule> live, List<AppRule> candidate)
    {
        var oldById = live.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var newById = candidate.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var id in oldById.Keys.Union(newById.Keys, StringComparer.Ordinal).ToList())
        {
            oldById.TryGetValue(id, out var oldRule);
            newById.TryGetValue(id, out var newRule);
            if (oldRule is not null && newRule is null)
            {
                pending.RemoveAll(r => r.Id == id);
                continue;
            }
            if (newRule is null) continue;
            if (oldRule is null)
            {
                if (!pending.Any(r => r.Id == id)) pending.Add(CloneRule(newRule));
                continue;
            }
            if (RuleEquals(oldRule, newRule)) continue;
            var existing = pending.FirstOrDefault(r => r.Id == id);
            if (existing is null) pending.Add(CloneRule(newRule));
            else CopyRule(newRule, existing);
        }
    }

    private static void MergeSiteRules(List<SiteRule> pending, List<SiteRule> live, List<SiteRule> candidate)
    {
        var oldById = live.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var newById = candidate.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var id in oldById.Keys.Union(newById.Keys, StringComparer.Ordinal).ToList())
        {
            oldById.TryGetValue(id, out var oldRule);
            newById.TryGetValue(id, out var newRule);
            if (oldRule is not null && newRule is null)
            {
                pending.RemoveAll(r => r.Id == id);
                continue;
            }
            if (newRule is null) continue;
            if (oldRule is null)
            {
                if (!pending.Any(r => r.Id == id)) pending.Add(CloneRule(newRule));
                continue;
            }
            if (RuleEquals(oldRule, newRule)) continue;
            var existing = pending.FirstOrDefault(r => r.Id == id);
            if (existing is null) pending.Add(CloneRule(newRule));
            else CopyRule(newRule, existing);
        }
    }

    private static bool RuleEquals(AppRule a, AppRule b)
        => a.ProcessName == b.ProcessName && a.DisplayName == b.DisplayName && a.Enabled == b.Enabled
           && a.DailyLimitMinutes == b.DailyLimitMinutes && a.ServiceGroup == b.ServiceGroup
           && WindowsEqual(a.BlockedWindows, b.BlockedWindows);

    private static bool RuleEquals(SiteRule a, SiteRule b)
        => a.Domain == b.Domain && a.DisplayName == b.DisplayName && a.Enabled == b.Enabled
           && a.DailyLimitMinutes == b.DailyLimitMinutes && a.ServiceGroup == b.ServiceGroup
           && WindowsEqual(a.BlockedWindows, b.BlockedWindows);

    private static bool WindowsEqual(List<TimeWindow>? a, List<TimeWindow>? b)
    {
        var left = a ?? new List<TimeWindow>();
        var right = b ?? new List<TimeWindow>();
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (left[i].Start != right[i].Start || left[i].End != right[i].End) return false;
        return true;
    }

    private static AppRule CloneRule(AppRule r) => new()
    {
        Id = r.Id, ProcessName = r.ProcessName, DisplayName = r.DisplayName, Enabled = r.Enabled,
        DailyLimitMinutes = r.DailyLimitMinutes, ServiceGroup = r.ServiceGroup,
        BlockedWindows = (r.BlockedWindows ?? new List<TimeWindow>()).Select(w => new TimeWindow { Start = w.Start, End = w.End }).ToList(),
    };

    private static void CopyRule(AppRule from, AppRule to)
    {
        to.ProcessName = from.ProcessName;
        to.DisplayName = from.DisplayName;
        to.Enabled = from.Enabled;
        to.DailyLimitMinutes = from.DailyLimitMinutes;
        to.ServiceGroup = from.ServiceGroup;
        to.BlockedWindows = (from.BlockedWindows ?? new List<TimeWindow>()).Select(w => new TimeWindow { Start = w.Start, End = w.End }).ToList();
    }

    private static SiteRule CloneRule(SiteRule r) => new()
    {
        Id = r.Id, Domain = r.Domain, DisplayName = r.DisplayName, Enabled = r.Enabled,
        DailyLimitMinutes = r.DailyLimitMinutes, ServiceGroup = r.ServiceGroup,
        BlockedWindows = (r.BlockedWindows ?? new List<TimeWindow>()).Select(w => new TimeWindow { Start = w.Start, End = w.End }).ToList(),
    };

    private static void CopyRule(SiteRule from, SiteRule to)
    {
        to.Domain = from.Domain;
        to.DisplayName = from.DisplayName;
        to.Enabled = from.Enabled;
        to.DailyLimitMinutes = from.DailyLimitMinutes;
        to.ServiceGroup = from.ServiceGroup;
        to.BlockedWindows = (from.BlockedWindows ?? new List<TimeWindow>()).Select(w => new TimeWindow { Start = w.Start, End = w.End }).ToList();
    }
}
