namespace Anchor.ViewModels;

/// <summary>One row in the settings category manager: category name plus affected services / current limit.</summary>
public sealed class CategoryManagerVm
{
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
}
