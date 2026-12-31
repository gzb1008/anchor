using System.Windows;
using System.Windows.Input;

namespace Anchor;

public partial class CategoryRenameWindow : Window
{
    private readonly string _oldName;
    private readonly HashSet<string> _existingNames;

    public string NewName { get; private set; } = "";

    public CategoryRenameWindow(string oldName, IEnumerable<string> existingNames, int serviceCount, int limitMinutes)
    {
        InitializeComponent();
        _oldName = oldName;
        _existingNames = new HashSet<string>(
            (existingNames ?? Enumerable.Empty<string>()).Select(n => (n ?? "").Trim()).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        SubtitleText.Text = $"把分类「{oldName}」改成新的名字。";
        var parts = new List<string>
        {
            serviceCount > 0 ? $"{serviceCount} 个服务的分类归属" : "没有服务归在这个分类",
        };
        if (limitMinutes > 0) parts.Add($"每日总限额 {limitMinutes} 分钟");
        HintText.Text = "改名后会一起迁移：" + string.Join("、", parts) + "。只改分类名，不会改动规则本身。";
        Loaded += (_, _) =>
        {
            NameBox.Text = oldName;
            NameBox.Focus();
            NameBox.SelectAll();
        };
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
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.Enter) { Save_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        var name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0) { ShowError("分类名不能为空。"); return; }
        if (name.Length > 30) { ShowError("分类名最多 30 个字。"); return; }
        if (name == "未分类") { ShowError("“未分类”是保留名称，不能用作分类名。"); return; }
        if (string.Equals(name, _oldName, StringComparison.OrdinalIgnoreCase)) { ShowError("新的分类名和原来一样。"); return; }
        if (_existingNames.Contains(name)) { ShowError($"已经有名为「{name}」的分类了，请换一个名字。"); return; }
        NewName = name;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        NameBox.Focus();
    }
}
