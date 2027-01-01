using System.Windows;
using System.Windows.Media;

namespace Anchor.ViewModels;

/// <summary>One selectable day column in the 7-day usage trend chart.</summary>
public sealed class HistoryDayVm
{
    public DateTime Date { get; init; }
    public string DateLabel { get; init; } = "";
    public string WeekLabel { get; init; } = "";
    public string TotalText { get; init; } = "";
    public double AppBarHeight { get; init; }
    public double SiteBarHeight { get; init; }
    public Visibility AppBarVisibility { get; init; } = Visibility.Collapsed;
    public Visibility SiteBarVisibility { get; init; } = Visibility.Collapsed;
    public bool IsSelected { get; init; }
}

public sealed class HistoryServiceVm
{
    public string Name { get; init; } = "";
    public string KindText { get; init; } = "";
    public string TimeText { get; init; } = "";
    public string BadgeText { get; init; } = "";
    public Brush BadgeBackground { get; init; } = Brushes.Transparent;
    public Brush BadgeForeground { get; init; } = Brushes.White;
}

public sealed class HistoryCategoryVm
{
    public string Name { get; init; } = "";
    public string TimeText { get; init; } = "";
    public double SharePercent { get; init; }
    public Brush BarBrush { get; init; } = Brushes.Transparent;
}

/// <summary>One cell of the month calendar. Placeholder cells keep the Monday-first grid aligned.</summary>
public sealed class HistoryMonthDayVm
{
    public DateTime Date { get; init; }
    public string DayLabel { get; init; } = "";
    public string TotalText { get; init; } = "";
    public string NoteText { get; init; } = "";
    public string Tooltip { get; init; } = "";
    public bool IsSelected { get; init; }
    public Visibility CellVisibility { get; init; } = Visibility.Visible;
    public Brush CellBackground { get; init; } = Brushes.Transparent;
    public Brush CellBorder { get; init; } = Brushes.Transparent;
    public Brush DayForeground { get; init; } = Brushes.White;
    public FontWeight DayFontWeight { get; init; } = FontWeights.SemiBold;
}
