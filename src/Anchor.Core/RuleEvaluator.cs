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
        config.CategoryLimits ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.CategoryLimits)
        {
            var key = (pair.Key ?? "").Trim();
            if (key.Length > 30) key = key[..30];
            if (key.Length == 0 || key == "未分类" || pair.Value <= 0) continue;
            limits[key] = Math.Clamp(pair.Value, 1, 1440);
        }
        config.CategoryLimits = limits;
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

    /// <summary>Category assigned to the service behind a target (via its service id / group), or "" when unassigned.</summary>
    public static string GetCategoryForService(AnchorConfig config, string? target)
    {
        var serviceId = ServiceId(config, target);
        if (serviceId.Length == 0 || config.ServiceCategories is null) return "";
        if (config.ServiceCategories.TryGetValue(serviceId, out var category))
        {
            var exact = (category ?? "").Trim();
            return exact == "未分类" ? "" : exact;
        }
        // A site category may be assigned to a parent domain (site:example.com) while the
        // current host is a subdomain (live.example.com). Use the longest matching site key.
        if (serviceId.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var host = NormalizeDomain(serviceId[5..]);
            string? bestCategory = null;
            var bestLength = -1;
            foreach (var pair in config.ServiceCategories)
            {
                var key = (pair.Key ?? "").Trim();
                if (!key.StartsWith("site:", StringComparison.OrdinalIgnoreCase)) continue;
                var domain = NormalizeDomain(key[5..]);
                if (domain.Length == 0) continue;
                if (host != domain && !host.EndsWith("." + domain, StringComparison.Ordinal)) continue;
                if (domain.Length <= bestLength) continue;
                var candidate = (pair.Value ?? "").Trim();
                if (candidate.Length == 0 || candidate == "未分类") continue;
                bestLength = domain.Length;
                bestCategory = candidate;
            }
            if (!string.IsNullOrEmpty(bestCategory)) return bestCategory;
        }
        return "";
    }

    /// <summary>Shared daily total limit (minutes) for a category; 0 = no category limit. "未分类" never has a limit.</summary>
    public static int GetCategoryLimitMinutes(AnchorConfig config, string? category)
    {
        var name = (category ?? "").Trim();
        if (name.Length == 0 || name == "未分类") return 0;
        return config.CategoryLimits is not null && config.CategoryLimits.TryGetValue(name, out var minutes)
            ? Math.Clamp(minutes, 0, 1440)
            : 0;
    }

    /// <summary>Seconds counted toward a category's shared total: every app, site and merged service row assigned to it.</summary>
    public static int GetCategoryUsedSeconds(AnchorConfig config, DailyUsage usage, string? category)
    {
        var name = (category ?? "").Trim();
        if (name.Length == 0 || name == "未分类") return 0;
        return BuildCategoryAttributedSeconds(config, usage)
            .TryGetValue(name, out var used) ? used : 0;
    }

    private static bool SameCategoryName(string? a, string? b)
        => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    public static int CountCategoryServices(AnchorConfig config, string? category)
    {
        var name = (category ?? "").Trim();
        if (name.Length == 0 || name == "未分类" || config.ServiceCategories is null) return 0;
        return config.ServiceCategories.Values.Count(v => SameCategoryName(v, name));
    }

    /// <summary>
    /// Renames a category across the category list, every service assignment and its daily total limit.
    /// The operation is validated completely before anything is changed, so a failure leaves the config untouched.
    /// </summary>
    public static bool TryRenameCategory(AnchorConfig config, string? oldNameRaw, string? newNameRaw, out string error)
    {
        error = "";
        config.UsageCategories ??= new List<string>();
        config.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        config.CategoryLimits ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var oldName = (oldNameRaw ?? "").Trim();
        var newName = (newNameRaw ?? "").Trim();
        if (oldName.Length == 0 || oldName == "未分类") { error = "找不到要改名的分类。"; return false; }
        if (newName.Length == 0) { error = "分类名不能为空。"; return false; }
        if (newName.Length > 30) { error = "分类名最多 30 个字。"; return false; }
        if (newName == "未分类") { error = "“未分类”是保留名称，不能用作分类名。"; return false; }

        var inList = config.UsageCategories.Any(c => SameCategoryName(c, oldName));
        var inUse = config.ServiceCategories.Values.Any(v => SameCategoryName(v, oldName));
        var limitKey = config.CategoryLimits.Keys.FirstOrDefault(k => SameCategoryName(k, oldName));
        if (!inList && !inUse && limitKey is null) { error = $"找不到名为「{oldName}」的分类。"; return false; }
        if (SameCategoryName(oldName, newName)) { error = "新的分类名和原来一样。"; return false; }
        if (config.UsageCategories.Any(c => SameCategoryName(c, newName))
            || config.CategoryLimits.Keys.Any(k => SameCategoryName(k, newName))
            || config.ServiceCategories.Values.Any(v => SameCategoryName(v, newName)))
        {
            error = $"已经有名为「{newName}」的分类了，请换一个名字，或先删除/合并旧分类。";
            return false;
        }

        var replaced = false;
        for (var i = 0; i < config.UsageCategories.Count; i++)
        {
            if (!SameCategoryName(config.UsageCategories[i], oldName)) continue;
            config.UsageCategories[i] = newName;
            replaced = true;
        }
        if (!replaced && config.UsageCategories.Count < 30) config.UsageCategories.Add(newName);
        foreach (var key in config.ServiceCategories.Keys.ToList())
            if (SameCategoryName(config.ServiceCategories[key], oldName))
                config.ServiceCategories[key] = newName;
        if (limitKey is not null)
        {
            var limit = config.CategoryLimits[limitKey];
            config.CategoryLimits.Remove(limitKey);
            config.CategoryLimits[newName] = limit;
        }
        if (config.NightLock?.ScopeCategories is { Count: > 0 } nightCategories)
        {
            var renamed = false;
            for (var i = 0; i < nightCategories.Count; i++)
            {
                if (!SameCategoryName(nightCategories[i], oldName)) continue;
                nightCategories[i] = newName;
                renamed = true;
            }
            if (renamed)
                config.NightLock.ScopeCategories = nightCategories
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        return true;
    }

    /// <summary>
    /// Deletes a category and moves its services back to 未分类 (their rules are untouched). The last remaining
    /// category in the category list is protected so the category menu never ends up empty.
    /// </summary>
    public static bool TryDeleteCategory(AnchorConfig config, string? categoryRaw, out int affectedServices, out string error)
    {
        affectedServices = 0;
        error = "";
        config.UsageCategories ??= new List<string>();
        config.ServiceCategories ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        config.CategoryLimits ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var name = (categoryRaw ?? "").Trim();
        if (name.Length == 0 || name == "未分类") { error = "“未分类”不能删除。"; return false; }
        var inList = config.UsageCategories.Any(c => SameCategoryName(c, name));
        var serviceKeys = config.ServiceCategories.Keys.Where(k => SameCategoryName(config.ServiceCategories[k], name)).ToList();
        var limitKey = config.CategoryLimits.Keys.FirstOrDefault(k => SameCategoryName(k, name));
        if (!inList && serviceKeys.Count == 0 && limitKey is null) { error = $"找不到名为「{name}」的分类。"; return false; }
        var remaining = config.UsageCategories.Where(c => !SameCategoryName(c, name)).ToList();
        if (inList && remaining.Count == 0)
        {
            error = "至少要保留一个分类（可以改名，但不能删掉列表里的最后一个分类）。";
            return false;
        }
        config.UsageCategories = remaining;
        foreach (var key in serviceKeys) config.ServiceCategories.Remove(key);
        if (limitKey is not null) config.CategoryLimits.Remove(limitKey);
        if (config.NightLock?.ScopeCategories is { Count: > 0 } nightCategories)
            config.NightLock.ScopeCategories = nightCategories
                .Where(c => !SameCategoryName(c, name)).ToList();
        affectedServices = serviceKeys.Count;
        return true;
    }

    /// <summary>Today's usage per category (including 未分类) with shared limits, largest usage first — for totals and quota reminders.</summary>
    public static List<CategoryUsageInfo> BuildCategoryUsage(AnchorConfig config, DailyUsage usage)
    {
        return BuildCategoryAttributedSeconds(config, usage)
            .Select(pair => new CategoryUsageInfo
            {
                Name = pair.Key,
                UsedSeconds = pair.Value,
                LimitMinutes = GetCategoryLimitMinutes(config, pair.Key),
            })
            .Where(c => c.UsedSeconds > 0)
            .OrderByDescending(c => c.UsedSeconds)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Category seconds with browser/website overlap removed. Site seconds reported by the extension are a
    /// subset of browser foreground time, so when both a browser process and site records exist we subtract
    /// the reported site portion from browser rows. This keeps one physical minute from consuming two category
    /// quotas while still crediting the site's own category. Unruled shell noise is excluded from the ledger.
    /// </summary>
    private static Dictionary<string, int> BuildCategoryAttributedSeconds(AnchorConfig config, DailyUsage usage)
    {
        var rows = BuildServiceUsage(config, usage).Where(UsageDisplay.IsDisplayRow).ToList();
        // Only a named category takes over the website portion from the browser's category.
        // "未分类" has no quota; its website seconds stay with the browser foreground entry.
        var siteTotal = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Category) && r.Category.Trim() != "未分类")
            .Sum(r => r.SiteUsedSeconds);
        var browserRows = rows
            .Where(r => r.AppUsedSeconds > 0 && HasBrowserAppPortion(config, r))
            .OrderBy(r => r.AppUsedSeconds)
            .ToList();
        var deduction = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var attributed = 0;
        // New data records which browser process was foreground for each website heartbeat.
        // Subtract that browser's own website time from its own row, so time never moves between
        // unrelated browser categories (e.g. a 工作 Chrome row vs an 娱乐 Firefox row).
        foreach (var row in browserRows)
        {
            var cut = BrowserAttributedNamedSiteSeconds(config, usage, row);
            cut = Math.Min(cut, row.AppUsedSeconds);
            if (cut <= 0) continue;
            deduction[row.ServiceId] = cut;
            attributed += cut;
        }
        // Older usage files have no per-browser attribution at all; only then fall back to the
        // approximate global allocation. When attribution exists, never redistribute one browser's
        // excess website time (for example audible media while the desktop clock was idle) onto a
        // different browser's foreground time.
        var hasAttribution = usage.BrowserSiteSeconds is { Count: > 0 };
        var residual = hasAttribution ? 0 : Math.Max(0, siteTotal - attributed);
        if (!hasAttribution && residual > 0)
        {
            var candidates = browserRows
                .Select(row => (Row: row, Remaining: Math.Max(0, row.AppUsedSeconds - (deduction.TryGetValue(row.ServiceId, out var cut) ? cut : 0))))
                .Where(x => x.Remaining > 0)
                .ToList();
            var capacity = candidates.Sum(x => x.Remaining);
            var reduce = Math.Min(residual, capacity);
            var remaining = reduce;
            for (var i = 0; i < candidates.Count && remaining > 0; i++)
            {
                var candidate = candidates[i];
                var cut = i == candidates.Count - 1
                    ? remaining
                    : (int)Math.Floor(candidate.Remaining * (double)reduce / capacity);
                cut = Math.Min(cut, Math.Min(candidate.Remaining, remaining));
                if (cut <= 0) continue;
                deduction[candidate.Row.ServiceId] = deduction.TryGetValue(candidate.Row.ServiceId, out var prior) ? prior + cut : cut;
                remaining -= cut;
            }
        }

        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var category = string.IsNullOrWhiteSpace(row.Category) ? "未分类" : row.Category.Trim();
            var cut = deduction.TryGetValue(row.ServiceId, out var value) ? value : 0;
            int effective;
            if (category == "未分类")
            {
                // A standalone unclassified site is already part of the browser foreground row, so
                // adding it to 未分类 would double count. A merged service group, however, owns its
                // website portion and must keep it in 未分类 totals.
                effective = row.GroupKey.Length > 0
                    ? Math.Max(0, row.UsedSeconds - cut)
                    : Math.Max(0, row.AppUsedSeconds - cut);
            }
            else
            {
                effective = Math.Max(0, row.UsedSeconds - cut);
            }
            if (effective <= 0) continue;
            totals[category] = totals.TryGetValue(category, out var prior) ? prior + effective : effective;
        }
        return totals;
    }

    private static int BrowserAttributedNamedSiteSeconds(AnchorConfig config, DailyUsage usage, ServiceUsageInfo row)
    {
        if (usage.BrowserSiteSeconds is null || usage.BrowserSiteSeconds.Count == 0) return 0;
        var processes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (row.ServiceId.StartsWith("app:", StringComparison.OrdinalIgnoreCase))
        {
            var p = NormalizeProcessName(row.ServiceId[4..]);
            if (UsageDisplay.IsBrowserProcess("app:" + p)) processes.Add(p);
        }
        if (row.GroupKey.Length > 0)
        {
            foreach (var rule in config.AppRules)
            {
                if (!string.Equals(NormalizeServiceGroup(rule.ServiceGroup), row.GroupKey, StringComparison.OrdinalIgnoreCase)) continue;
                var p = NormalizeProcessName(rule.ProcessName);
                if (UsageDisplay.IsBrowserProcess("app:" + p)) processes.Add(p);
            }
        }
        if (processes.Count == 0) return 0;
        var total = 0;
        foreach (var pair in usage.BrowserSiteSeconds)
        {
            var key = pair.Key ?? "";
            var separator = key.IndexOf('|');
            if (separator <= 0 || separator == key.Length - 1) continue;
            var process = NormalizeProcessName(key[..separator]);
            if (!processes.Contains(process)) continue;
            var domain = NormalizeDomain(key[(separator + 1)..]);
            var category = GetCategoryForService(config, "site:" + domain);
            if (string.IsNullOrWhiteSpace(category) || category.Trim() == "未分类") continue;
            total += Math.Max(0, pair.Value);
        }
        return total;
    }

    private static bool HasBrowserAppPortion(AnchorConfig config, ServiceUsageInfo row)
    {
        if (UsageDisplay.IsBrowserProcess(row.ServiceId)) return true;
        if (row.GroupKey.Length == 0) return false;
        return config.AppRules.Any(r =>
            string.Equals(NormalizeServiceGroup(r.ServiceGroup), row.GroupKey, StringComparison.OrdinalIgnoreCase)
            && UsageDisplay.IsBrowserProcess("app:" + NormalizeProcessName(r.ProcessName)));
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
            // An enabled parent rule must never be shadowed by a longer disabled child rule.
            // (The extension uses the same "enabled rules only, longest suffix wins" semantics.)
            .OrderByDescending(r => r.Enabled)
            .ThenByDescending(r => NormalizeDomain(r.Domain).Length)
            .FirstOrDefault();
    }

    public static RuleDecision EvaluateApp(AnchorConfig config, DailyUsage usage, string? processName, DateTime now)
    {
        var rule = FindAppRule(config, processName);
        var normalized = NormalizeProcessName(processName);
        var target = "app:" + normalized;
        RuleDecision own;
        if (rule is null || !rule.Enabled)
        {
            var night = NightLockForRuleless(config, target, now);
            if (night is not null)
            {
                var category = GetCategoryForService(config, target);
                var name = !string.IsNullOrWhiteSpace(rule?.DisplayName) ? rule!.DisplayName!
                    : (!string.IsNullOrWhiteSpace(category) ? category : normalized);
                own = Evaluate(target, name, 0, null, 0, usage, now, night, GrantKey(config, target));
            }
            else
            {
                own = Allowed(target, rule?.DisplayName ?? "", 0, 0);
            }
        }
        else
        {
            var used = GetCombinedUsedSeconds(config, usage, target);
            var limitMinutes = GetEffectiveLimitMinutes(config, target);
            own = Evaluate(target, rule.DisplayName, limitMinutes, rule.BlockedWindows, used, usage, now, NightLockFor(config, target), GrantKey(config, target));
        }
        return ApplyCategoryLimit(config, usage, target, own, now);
    }

    public static RuleDecision EvaluateSite(AnchorConfig config, DailyUsage usage, string? hostOrDomain, DateTime now)
    {
        var rule = FindSiteRule(config, hostOrDomain);
        var host = NormalizeDomain(hostOrDomain);
        // A disabled rule still names the service bucket the user assigned a category to.
        // Use that effective bucket for category/grant checks instead of the raw subdomain.
        var domain = rule is not null ? NormalizeDomain(rule.Domain) : host;
        var target = "site:" + domain;
        RuleDecision own;
        if (rule is null || !rule.Enabled)
        {
            var night = NightLockForRuleless(config, target, now);
            if (night is not null)
            {
                var category = GetCategoryForService(config, target);
                var name = !string.IsNullOrWhiteSpace(rule?.DisplayName) ? rule!.DisplayName!
                    : (!string.IsNullOrWhiteSpace(category) ? category : domain);
                own = Evaluate(target, name, 0, null, 0, usage, now, night, GrantKey(config, target));
            }
            else
            {
                own = Allowed(target, rule?.DisplayName ?? "", 0, 0);
            }
        }
        else
        {
            var used = GetCombinedUsedSeconds(config, usage, target);
            var limitMinutes = GetEffectiveLimitMinutes(config, target);
            own = Evaluate(target, rule.DisplayName, limitMinutes, rule.BlockedWindows, used, usage, now, NightLockFor(config, target), GrantKey(config, target));
        }
        return ApplyCategoryLimit(config, usage, target, own, now);
    }

    private static DateTime? ActiveGrantUntil(DailyUsage usage, string grantKey, string target, DateTime now)
    {
        if (usage.UnlockGrants.TryGetValue(grantKey, out var until) && until > now) return until;
        if (grantKey != target && usage.UnlockGrants.TryGetValue(target, out until) && until > now) return until;
        return null;
    }

    /// <summary>
    /// A category's shared daily limit is an extra quota on top of each service's own rule and applies even when the
    /// service has no rule or its rule is disabled. A per-service (or merged-group) unlock grant bypasses it for that
    /// service only; the category total keeps accumulating, so the other members remain blocked.
    /// </summary>
    private static RuleDecision ApplyCategoryLimit(AnchorConfig config, DailyUsage usage, string target, RuleDecision own, DateTime now)
    {
        if (!own.Allowed) return own;
        var category = GetCategoryForService(config, target);
        var limitMinutes = GetCategoryLimitMinutes(config, category);
        if (limitMinutes <= 0) return own;
        var grantUntil = ActiveGrantUntil(usage, GrantKey(config, target), target, now);
        if (grantUntil.HasValue)
        {
            if (own.ActiveUnlock) return own;
            // The service has no enabled rule of its own (or none at all): surface the active grant explicitly.
            return new RuleDecision
            {
                Allowed = true, Code = DecisionCode.Allowed, Target = target,
                RuleName = string.IsNullOrWhiteSpace(own.RuleName) ? category : own.RuleName,
                UsedSeconds = own.UsedSeconds, LimitSeconds = own.LimitSeconds, RemainingSeconds = own.RemainingSeconds,
                ActiveUnlock = true, UnlockUntil = grantUntil,
            };
        }
        var used = GetCategoryUsedSeconds(config, usage, category);
        var limitSeconds = limitMinutes * 60;
        if (used < limitSeconds) return own;
        return new RuleDecision
        {
            Allowed = false, Code = DecisionCode.CategoryLimitReached, Target = target, RuleName = category,
            Message = "这个分类今天的使用总限额已经用完",
            UsedSeconds = used, LimitSeconds = limitSeconds, RemainingSeconds = 0,
        };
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
            var appSeconds = LookupSeconds(usage.AppSeconds, p);
            a.UsedSeconds += appSeconds;
            a.AppUsedSeconds += appSeconds;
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
            var siteSeconds = LookupSeconds(usage.SiteSeconds, d);
            a.UsedSeconds += siteSeconds;
            a.SiteUsedSeconds += siteSeconds;
        }

        foreach (var pair in usage.AppSeconds)
        {
            var p = NormalizeProcessName(pair.Key);
            if (p.Length == 0 || p == "anchor.exe" || ruledApps.Contains(p)) continue;
            var a = Get("app:" + p);
            a.UsedSeconds += pair.Value;
            a.AppUsedSeconds += pair.Value;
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
            a.SiteUsedSeconds += pair.Value;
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
                AppUsedSeconds = a.AppUsedSeconds,
                SiteUsedSeconds = a.SiteUsedSeconds,
                LimitMinutes = a.EnabledLimits.Count > 0 ? a.EnabledLimits.Min() : 0,
                Category = GetCategoryForService(config, a.ServiceId),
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
        public int AppUsedSeconds { get; set; }
        public int SiteUsedSeconds { get; set; }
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

    // Windows shell and input helpers that must remain usable during an "all apps" night lock.
    // They are exempt only when they have no enabled rule of their own.
    private static readonly HashSet<string> NightRulelessExemptProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "anchor.exe", "explorer.exe", "searchhost.exe", "startmenuexperiencehost.exe",
        "shellexperiencehost.exe", "lockapp.exe", "textinputhost.exe", "ctfmon.exe",
        "dwm.exe", "winlogon.exe", "logonui.exe", "consent.exe", "applicationframehost.exe",
        "runtimebroker.exe", "taskmgr.exe",
    };

    public static bool IsNightRulelessExemptProcess(string? processName)
    {
        var p = NormalizeProcessName(processName);
        if (p.Length == 0) return false;
        if (NightRulelessExemptProcesses.Contains(p)) return true;
        // Browsers are enforced per-site by the extension. Blocking an unruled browser at night would
        // hide the local unlock page and require a second ticket; an explicit app rule still applies.
        return UsageDisplay.IsBrowserProcess("app:" + p);
    }

    /// <summary>
    /// Whether the configured night scope would cover this target even without an enabled rule.
    /// This is time-independent so /api/rules can hand the browser the site list ahead of the window.
    /// </summary>
    public static bool IsNightLockRulelessInScope(AnchorConfig config, string? target)
    {
        if (config.NightLock is not { Enabled: true, IncludeRuleless: true } night) return false;
        if (!IsNightLockInScope(config, target)) return false;
        var key = (target ?? "").Trim();
        if (key.StartsWith("app:", StringComparison.OrdinalIgnoreCase)
            && IsNightRulelessExemptProcess(key[4..]))
            return false;
        var serviceId = ServiceId(config, key);
        if (night.ScopeTargets is not null
            && night.ScopeTargets.Any(t => ScopeTargetCovers(t, serviceId)))
            return true;
        if (night.ScopeAll)
        {
            // "All" still means all enabled rules. Unruled objects join only when the user has
            // classified them, so a fresh install does not become an all-app night lockdown.
            return GetCategoryForService(config, serviceId).Length > 0;
        }
        return true;
    }

    public static bool IsNightLockCoveringRuleless(AnchorConfig config, string? target, DateTime now)
        => IsNightLockActive(config, now) && IsNightLockRulelessInScope(config, target);

    private static NightLockConfig? NightLockForRuleless(AnchorConfig config, string target, DateTime now)
        => IsNightLockCoveringRuleless(config, target, now) ? config.NightLock : null;

    /// <summary>
    /// Whether the configured night-lock scope covers this service target. ScopeAll=true covers everything;
    /// otherwise a target is covered when its service id is selected or its category is selected.
    /// </summary>
    public static bool IsNightLockInScope(AnchorConfig config, string? target)
    {
        var night = config.NightLock;
        if (night is null) return false;
        if (night.ScopeAll) return true;
        var serviceId = ServiceId(config, target);
        if (serviceId.Length == 0) return false;
        if (night.ScopeTargets is not null
            && night.ScopeTargets.Any(t => ScopeTargetCovers(t, serviceId)))
            return true;
        if (night.ScopeCategories is null || night.ScopeCategories.Count == 0) return false;
        var category = GetCategoryForService(config, serviceId);
        return category.Length > 0
               && night.ScopeCategories.Any(c => string.Equals((c ?? "").Trim(), category, StringComparison.OrdinalIgnoreCase));
    }

    private static NightLockConfig? NightLockFor(AnchorConfig config, string target)
        => config.NightLock is { Enabled: true } night && IsNightLockInScope(config, target) ? night : null;

    private static bool ScopeTargetCovers(string? scopeTarget, string serviceId)
    {
        var scope = (scopeTarget ?? "").Trim();
        var target = (serviceId ?? "").Trim();
        if (scope.Length == 0 || target.Length == 0) return false;
        if (string.Equals(scope, target, StringComparison.OrdinalIgnoreCase)) return true;
        if (scope.StartsWith("site:", StringComparison.OrdinalIgnoreCase)
            && target.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var selected = NormalizeDomain(scope[5..]);
            var host = NormalizeDomain(target[5..]);
            return selected.Length > 0 && host.Length > 0
                   && (string.Equals(host, selected, StringComparison.OrdinalIgnoreCase)
                       || host.EndsWith("." + selected, StringComparison.OrdinalIgnoreCase));
        }
        if (scope.StartsWith("group:", StringComparison.OrdinalIgnoreCase)
            && target.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
            return string.Equals(NormalizeServiceGroup(scope[6..]), NormalizeServiceGroup(target[6..]), StringComparison.Ordinal);
        return false;
    }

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
        night.ScopeTargets = (night.ScopeTargets ?? new List<string>())
            .Select(t => (t ?? "").Trim())
            .Where(t => t.StartsWith("app:", StringComparison.OrdinalIgnoreCase)
                        || t.StartsWith("site:", StringComparison.OrdinalIgnoreCase)
                        || t.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
        night.ScopeCategories = (night.ScopeCategories ?? new List<string>())
            .Select(c => (c ?? "").Trim())
            .Where(c => c.Length > 0 && c != "未分类")
            .Select(c => c.Length > 30 ? c[..30] : c)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(60)
            .ToList();
    }
}
