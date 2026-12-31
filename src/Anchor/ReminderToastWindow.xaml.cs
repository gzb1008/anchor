using System.Windows;
using System.Windows.Threading;

namespace Anchor;

/// <summary>
/// Always-on-top, non-activating reminder toast used instead of system tray balloons, so the percentage
/// and final-3-minutes warnings stay visible even when a fullscreen game is in the foreground.
/// </summary>
public partial class ReminderToastWindow : Window
{
    private readonly DispatcherTimer _timer;
    public event Action? Dismissed;

    public ReminderToastWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        _timer.Tick += (_, _) => Dismiss();
    }

    public void ShowReminder(string title, string message)
    {
        TitleText.Text = title;
        MessageText.Text = message;
        Position();
        if (!IsVisible) Show();
        Topmost = true;
        _timer.Stop();
        _timer.Start();
    }

    private void Position()
    {
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left + 8, area.Right - Width - 8);
        Top = area.Top + 8;
    }

    public void Dismiss()
    {
        _timer.Stop();
        if (IsVisible) Hide();
        Dismissed?.Invoke();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Dismiss();
}
