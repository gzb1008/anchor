using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Anchor.ViewModels;

namespace Anchor;

public partial class AppPickerWindow : Window
{
    private readonly List<RunningAppVm> _apps;

    public RunningAppVm? SelectedApp { get; private set; }
    public bool ManualEntry { get; private set; }

    public AppPickerWindow()
    {
        InitializeComponent();
        _apps = RunningApps.List();
        AppsList.ItemsSource = _apps;
        EmptyText.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* ignore */ }
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Manual_Click(object sender, RoutedEventArgs e)
    {
        ManualEntry = true;
        Close();
    }

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ConfirmButton.IsEnabled = AppsList.SelectedItem is RunningAppVm;

    private void AppsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (AppsList.SelectedItem is RunningAppVm) Confirm();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => Confirm();

    private void Confirm()
    {
        if (AppsList.SelectedItem is not RunningAppVm app) return;
        SelectedApp = app;
        DialogResult = true;
    }
}

public static class RunningApps
{
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "Anchor.exe", "ApplicationFrameHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
        "SearchHost.exe", "SearchApp.exe", "TextInputHost.exe", "LockApp.exe", "SystemSettings.exe",
        "Widgets.exe", "WidgetService.exe", "WidgetsHost.exe", "explorer.exe", "dwm.exe", "ctfmon.exe",
        "RuntimeBroker.exe", "ShellHost.exe", "GameBar.exe", "GameBarFTServer.exe",
    };

    /// <summary>Currently running apps that own a visible top-level window, one entry per exe name.</summary>
    public static List<RunningAppVm> List()
    {
        var result = new List<RunningAppVm>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var self = Environment.ProcessId;
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return result; }
        foreach (var process in processes)
        {
            try
            {
                if (process.Id == self || process.MainWindowHandle == IntPtr.Zero) continue;
                var processName = process.ProcessName + ".exe";
                if (Ignored.Contains(processName) || !seen.Add(processName)) continue;
                var title = (process.MainWindowTitle ?? "").Trim();
                if (title.Length == 0) continue;
                var display = ProductName(process) ?? Prettify(process.ProcessName);
                result.Add(new RunningAppVm { ProcessName = processName, DisplayName = display, WindowTitle = title });
            }
            catch
            {
                // The process may exit or deny access between enumeration and inspection.
            }
            finally
            {
                process.Dispose();
            }
        }
        return result.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string? ProductName(Process process)
    {
        try
        {
            var file = process.MainModule?.FileName;
            if (string.IsNullOrEmpty(file)) return null;
            var info = FileVersionInfo.GetVersionInfo(file);
            var product = (info.ProductName ?? "").Trim();
            if (product.Length == 0 || product.Length > 40) return null;
            if (product.Contains("Microsoft® Windows®", StringComparison.OrdinalIgnoreCase)
                || product.Contains("Microsoft Windows", StringComparison.OrdinalIgnoreCase)
                || product.Contains("Windows® Operating System", StringComparison.OrdinalIgnoreCase))
                return null;
            return product;
        }
        catch
        {
            return null;
        }
    }

    private static string Prettify(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return "";
        return char.ToUpperInvariant(processName[0]) + processName[1..];
    }
}
