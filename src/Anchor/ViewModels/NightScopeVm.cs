using System.ComponentModel;

namespace Anchor.ViewModels;

/// <summary>One selectable category or app/site service in the night-lock scope picker.</summary>
public sealed class NightScopeOptionVm : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Detail { get; init; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
