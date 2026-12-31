using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Anchor.Core;

namespace Anchor.ViewModels;

/// <summary>One rule row in the dashboard. Usage and status refresh live via property change notifications.</summary>
public sealed class RuleVm : INotifyPropertyChanged
{
    private static readonly Brush AccentBrush = Freeze("#34D3BD");
    private static readonly Brush AmberBrush = Freeze("#FBBF24");
    private static readonly Brush DangerBrush = Freeze("#FB7185");
    private static readonly Brush SuccessBrush = Freeze("#4ADE80");
    private static readonly Brush MutedBrush = Freeze("#7F93A6");
    private static readonly Brush AmberBg = Freeze("#3A2D12");
    private static readonly Brush DangerBg = Freeze("#3A1B25");
    private static readonly Brush SuccessBg = Freeze("#113326");
    private static readonly Brush MutedBg = Freeze("#1B2530");

    private string _name = "";
    private string _target = "";
    private string _usageLine = "";
    private string _scheduleText = "";
    private string _statusText = "";
    private string _statusShort = "";
    private Brush _statusForeground = MutedBrush;
    private Brush _statusBackground = MutedBg;
    private Brush _progressBrush = AccentBrush;
    private double _progressPercent;
    private bool _enabled;
    private Visibility _progressVisibility = Visibility.Visible;
    private string _category = "";

    public RuleVm(string id, bool isSite, Action<RuleVm, bool>? toggleRequested = null)
    {
        Id = id;
        IsSite = isSite;
        ToggleRequested = toggleRequested;
    }

    public string Id { get; }
    public bool IsSite { get; }
    public Action<RuleVm, bool>? ToggleRequested { get; }
    public string KindLabel => IsSite ? "网站" : "应用";
    public string CategoryText => "分类 · " + (string.IsNullOrWhiteSpace(_category) ? "未分类" : _category);
    public string TargetHint => _target;
    public string Name => _name;
    public string UsageLine => _usageLine;
    public string ScheduleText => _scheduleText;
    public string StatusText => _statusText;
    public string StatusShort => _statusShort;
    public Brush StatusForeground => _statusForeground;
    public Brush StatusBackground => _statusBackground;
    public Brush ProgressBrush => _progressBrush;
    public double ProgressPercent => _progressPercent;
    public Visibility ProgressVisibility => _progressVisibility;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            OnPropertyChanged();
            ToggleRequested?.Invoke(this, value);
        }
    }

    public void UpdateFrom(string name, string target, bool enabled, int limitMinutes, IReadOnlyList<TimeWindow> windows,
        int usedSeconds, RuleDecision decision, DateTime now)
    {
        _name = name;
        _target = target;
        _enabled = enabled;
        _usageLine = limitMinutes > 0
            ? $"今日 {FormatMinutes(usedSeconds)} / {limitMinutes} 分钟"
            : $"不限时长 · 今日 {FormatMinutes(usedSeconds)}";
        _scheduleText = windows.Count == 0
            ? "未设置禁用时段"
            : "禁用时段：" + string.Join("、", windows.Select(w => $"{w.Start}–{w.End}"));
        _progressPercent = limitMinutes > 0 ? Math.Min(100, usedSeconds * 100.0 / (limitMinutes * 60)) : 0;
        _progressVisibility = limitMinutes > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!enabled)
        {
            _statusText = "未启用";
            _statusShort = "已停用";
            _statusForeground = MutedBrush;
            _statusBackground = MutedBg;
            _progressBrush = AccentBrush;
        }
        else if (decision.ActiveUnlock && decision.UnlockUntil.HasValue)
        {
            var left = Math.Max(0, (int)Math.Ceiling((decision.UnlockUntil.Value - now).TotalMinutes));
            _statusText = $"解锁中 · 约剩 {left} 分钟";
            _statusShort = "解锁中";
            _statusForeground = AmberBrush;
            _statusBackground = AmberBg;
            _progressBrush = AmberBrush;
        }
        else if (decision.Code == DecisionCode.LimitReached)
        {
            _statusText = "额度已用完";
            _statusShort = "已限额";
            _statusForeground = DangerBrush;
            _statusBackground = DangerBg;
            _progressBrush = DangerBrush;
        }
        else if (decision.Code == DecisionCode.CategoryLimitReached)
        {
            _statusText = string.IsNullOrWhiteSpace(decision.RuleName) ? "分类总限额已用完" : $"「{decision.RuleName}」分类总限额已用完";
            _statusShort = "分类限额";
            _statusForeground = DangerBrush;
            _statusBackground = DangerBg;
            _progressBrush = DangerBrush;
        }
        else if (decision.Code == DecisionCode.NightBlocked)
        {
            _statusText = "当前处于统一夜间禁用时段";
            _statusShort = "夜间禁用";
            _statusForeground = DangerBrush;
            _statusBackground = DangerBg;
            _progressBrush = limitMinutes > 0 && _progressPercent >= 80 ? AmberBrush : AccentBrush;
        }
        else if (decision.Code == DecisionCode.ScheduleBlocked)
        {
            _statusText = "当前处于禁用时段";
            _statusShort = "时段禁用";
            _statusForeground = DangerBrush;
            _statusBackground = DangerBg;
            _progressBrush = limitMinutes > 0 && _progressPercent >= 80 ? AmberBrush : AccentBrush;
        }
        else
        {
            _statusText = "守护中";
            _statusShort = "守护中";
            _statusForeground = SuccessBrush;
            _statusBackground = SuccessBg;
            _progressBrush = _progressPercent >= 100 ? DangerBrush : _progressPercent >= 80 ? AmberBrush : AccentBrush;
        }
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(TargetHint));
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(UsageLine));
        OnPropertyChanged(nameof(ScheduleText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusShort));
        OnPropertyChanged(nameof(StatusForeground));
        OnPropertyChanged(nameof(StatusBackground));
        OnPropertyChanged(nameof(ProgressBrush));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressVisibility));
    }

    public void UpdateCategory(string? category)
    {
        var next = string.IsNullOrWhiteSpace(category) ? "" : category.Trim();
        if (_category == next) return;
        _category = next;
        OnPropertyChanged(nameof(CategoryText));
    }

    public static string FormatMinutes(int seconds)
    {
        if (seconds <= 0) return "0 分钟";
        if (seconds < 60) return "<1 分钟";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes} 分钟";
        return $"{minutes / 60} 小时 {minutes % 60} 分钟";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class UnlockVm
{
    public string TimeText { get; init; } = "";
    public string DateText { get; init; } = "";
    public string TargetName { get; init; } = "";
    public string TargetKey { get; init; } = "";
    public string Reason { get; init; } = "";
    public string DurationText { get; init; } = "";
    public string AiNote { get; init; } = "";
    public Visibility AiNoteVisibility { get; init; } = Visibility.Collapsed;
}

public sealed class RunningAppVm
{
    public string ProcessName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string WindowTitle { get; init; } = "";
}

/// <summary>One row in the overview's daily-usage list. Categories are chosen via the button + context menu.</summary>
public sealed class UsageVm : INotifyPropertyChanged
{
    private string _name = "";
    private string _kindText = "";
    private string _timeText = "";
    private string _category = "未分类";
    private string _badgeText = "";
    private Brush _badgeBackground = Brushes.Transparent;
    private Brush _badgeForeground = Brushes.White;

    public UsageVm(string serviceId, ObservableCollection<string> categories, Action<UsageVm, string>? categoryChanged)
    {
        ServiceId = serviceId;
        Categories = categories;
        CategoryChanged = categoryChanged;
    }

    public string ServiceId { get; }
    public ObservableCollection<string> Categories { get; }
    public Action<UsageVm, string>? CategoryChanged { get; }
    public string Name => _name;
    public string KindText => _kindText;
    public string TimeText => _timeText;
    public string CategoryDisplay => string.IsNullOrWhiteSpace(_category) ? "未分类" : _category;
    public string BadgeText => _badgeText;
    public Brush BadgeBackground => _badgeBackground;
    public Brush BadgeForeground => _badgeForeground;

    public string Category
    {
        get => _category;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "未分类" : value;
            if (_category == next) return;
            _category = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CategoryDisplay));
            CategoryChanged?.Invoke(this, next);
        }
    }

    public void Update(string name, string kindText, int usedSeconds, string category)
    {
        if (_name != name) { _name = name; OnPropertyChanged(nameof(Name)); }
        if (_kindText != kindText) { _kindText = kindText; OnPropertyChanged(nameof(KindText)); }
        var nextTime = RuleVm.FormatMinutes(usedSeconds);
        if (_timeText != nextTime) { _timeText = nextTime; OnPropertyChanged(nameof(TimeText)); }
        var nextCategory = string.IsNullOrWhiteSpace(category) ? "未分类" : category;
        if (_category != nextCategory)
        {
            _category = nextCategory;
            OnPropertyChanged(nameof(Category));
            OnPropertyChanged(nameof(CategoryDisplay));
        }
    }

    /// <summary>Update the monogram tile shown before the service name (first character + category tint).</summary>
    public void UpdateBadge(string text, Brush background, Brush foreground)
    {
        if (_badgeText != text) { _badgeText = text; OnPropertyChanged(nameof(BadgeText)); }
        if (!ReferenceEquals(_badgeBackground, background)) { _badgeBackground = background; OnPropertyChanged(nameof(BadgeBackground)); }
        if (!ReferenceEquals(_badgeForeground, foreground)) { _badgeForeground = foreground; OnPropertyChanged(nameof(BadgeForeground)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class CategoryTotalVm
{
    public string Name { get; init; } = "";
    public string TimeText { get; init; } = "";
    public Visibility ProgressVisibility { get; init; } = Visibility.Collapsed;
    public double ProgressPercent { get; init; }
    public Brush ProgressBrush { get; init; } = Brushes.Transparent;
}

/// <summary>One editable category-total-limit chip shown on the app/site rules pages (both pages share the same VMs).</summary>
public sealed class CategoryLimitVm : INotifyPropertyChanged
{
    private readonly Action _edited;
    private string _limitText = "0";
    private string _usageText = "";

    public CategoryLimitVm(string name, Action edited)
    {
        Name = name;
        _edited = edited;
    }

    public string Name { get; }
    public string UsageText => _usageText;

    public string LimitText
    {
        get => _limitText;
        set
        {
            var next = value ?? "";
            if (_limitText == next) return;
            _limitText = next;
            OnPropertyChanged();
            _edited();
        }
    }

    /// <summary>Programmatic refresh from saved config: does not mark the editor dirty.</summary>
    public void SetFromConfig(int limitMinutes)
    {
        var next = limitMinutes > 0 ? limitMinutes.ToString() : "0";
        if (_limitText == next) return;
        _limitText = next;
        OnPropertyChanged(nameof(LimitText));
    }

    public void UpdateUsage(int usedSeconds, int limitMinutes)
    {
        var used = RuleVm.FormatMinutes(usedSeconds);
        var next = limitMinutes > 0 ? $"今日 {used} / {limitMinutes} 分钟" : $"今日 {used} · 不限";
        if (_usageText == next) return;
        _usageText = next;
        OnPropertyChanged(nameof(UsageText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
