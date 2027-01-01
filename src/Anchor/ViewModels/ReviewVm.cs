using System.Windows;

namespace Anchor.ViewModels;

/// <summary>One actionable limit suggestion shown on the review page.</summary>
public sealed class ReviewSuggestionVm
{
    public string Id { get; init; } = "";
    public string KindLabel { get; init; } = "";
    public string Name { get; init; } = "";
    public string ChangeText { get; init; } = "";
    public string Reason { get; init; } = "";
    public bool Applied { get; init; }
    public Visibility ActionsVisibility { get; init; } = Visibility.Visible;
    public Visibility AppliedVisibility { get; init; } = Visibility.Collapsed;
}
