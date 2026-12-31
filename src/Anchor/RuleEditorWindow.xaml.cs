using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Anchor.Core;

namespace Anchor;

public partial class RuleEditorWindow : Window
{
    private readonly bool _isSite;
    private readonly AppRule? _existingApp;
    private readonly SiteRule? _existingSite;
    private readonly HashSet<string> _existingTargets;
    private readonly string _initialName = "";
    private readonly string _initialTarget = "";
    private readonly string _initialLimit = "60";
    private readonly string _initialWindows = "";
    private readonly string _initialServiceGroup = "";

    public AppRule? ResultApp { get; private set; }
    public SiteRule? ResultSite { get; private set; }

    public RuleEditorWindow(bool isSite, AppRule? existingApp, SiteRule? existingSite,
        IEnumerable<string>? existingTargets, string? initialName = null, string? initialTarget = null)
    {
        _isSite = isSite;
        _existingApp = existingApp;
        _existingSite = existingSite;
        _existingTargets = new HashSet<string>(StringComparer.Ordinal);
        if (existingTargets is not null)
        {
            foreach (var raw in existingTargets)
            {
                var normalized = isSite ? RuleEvaluator.NormalizeDomain(raw) : RuleEvaluator.NormalizeProcessName(raw);
                if (normalized.Length > 0) _existingTargets.Add(normalized);
            }
        }
        InitializeComponent();

        var isEdit = existingApp is not null || existingSite is not null;
        EditorTitle.Text = (isEdit ? "编辑" : "添加") + (isSite ? "网站规则" : "应用规则");
        EditorSubtitle.Text = isSite
            ? "到点后，浏览器扩展会把这个网站换成一张需要等待的拦截页。"
            : "到点后，窗口会被最小化，屏幕上会出现一张需要等待的提醒。";
        TargetLabel.Text = isSite ? "域名" : "进程名";
        TargetHint.Text = isSite
            ? "填域名即可，例如 douyin.com；它的子域名会自动包含在内。"
            : "填进程名即可，例如 steam.exe；不区分大小写，也可以直接填 steam。";
        NameLabel.Text = "显示名称";

        if (_existingApp is not null)
        {
            _initialName = _existingApp.DisplayName ?? "";
            _initialTarget = RuleEvaluator.NormalizeProcessName(_existingApp.ProcessName);
            _initialLimit = _existingApp.DailyLimitMinutes.ToString();
            _initialWindows = FormatWindows(_existingApp.BlockedWindows);
            _initialServiceGroup = _existingApp.ServiceGroup ?? "";
        }
        else if (_existingSite is not null)
        {
            _initialName = _existingSite.DisplayName ?? "";
            _initialTarget = RuleEvaluator.NormalizeDomain(_existingSite.Domain);
            _initialLimit = _existingSite.DailyLimitMinutes.ToString();
            _initialWindows = FormatWindows(_existingSite.BlockedWindows);
            _initialServiceGroup = _existingSite.ServiceGroup ?? "";
        }
        else
        {
            _initialName = initialName ?? "";
            _initialTarget = initialTarget ?? "";
            _initialLimit = isSite ? "30" : "60";
            _initialWindows = "";
        }
        // Assign after the first layout pass: TextBoxes that were never rendered yet could stay blank.
        Loaded += (_, _) =>
        {
            NameBox.Text = _initialName;
            TargetBox.Text = _initialTarget;
            LimitBox.Text = _initialLimit;
            WindowsBox.Text = _initialWindows;
            ServiceGroupBox.Text = _initialServiceGroup;
        };
    }

    private static string FormatWindows(IReadOnlyList<TimeWindow>? windows)
        => windows is null || windows.Count == 0 ? "" : string.Join(", ", windows.Select(w => $"{w.Start}-{w.End}"));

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

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var normalizedTarget, out var windows, out var error))
        {
            ShowError(error!);
            return;
        }

        var display = NameBox.Text.Trim();
        if (display.Length == 0) display = normalizedTarget;
        if (display.Length > 40) display = display[..40];
        var serviceGroup = (ServiceGroupBox.Text ?? "").Trim();
        if (serviceGroup.Length > 40) serviceGroup = serviceGroup[..40];
        var limit = int.Parse(LimitBox.Text.Trim(), CultureInfo.InvariantCulture);

        if (_isSite)
        {
            ResultSite = new SiteRule
            {
                Id = _existingSite?.Id ?? Guid.NewGuid().ToString("N"),
                Domain = normalizedTarget,
                DisplayName = display,
                Enabled = _existingSite?.Enabled ?? true,
                DailyLimitMinutes = limit,
                BlockedWindows = windows,
                ServiceGroup = serviceGroup,
            };
            ResultApp = null;
        }
        else
        {
            ResultApp = new AppRule
            {
                Id = _existingApp?.Id ?? Guid.NewGuid().ToString("N"),
                ProcessName = normalizedTarget,
                DisplayName = display,
                Enabled = _existingApp?.Enabled ?? true,
                DailyLimitMinutes = limit,
                BlockedWindows = windows,
                ServiceGroup = serviceGroup,
            };
            ResultSite = null;
        }
        DialogResult = true;
    }

    private bool Validate(out string normalizedTarget, out List<TimeWindow> windows, out string? error)
    {
        normalizedTarget = "";
        windows = new List<TimeWindow>();
        error = null;
        ErrorPanel.Visibility = Visibility.Collapsed;

        var rawTarget = TargetBox.Text.Trim();
        if (rawTarget.Length == 0)
        {
            error = _isSite ? "请填写要限制的网站域名。" : "请填写要限制的应用进程名。";
            return false;
        }

        if (_isSite)
        {
            normalizedTarget = RuleEvaluator.NormalizeDomain(rawTarget);
            if (normalizedTarget.Length == 0 || !normalizedTarget.Contains('.') || normalizedTarget.Contains(' ')
                || normalizedTarget.Any(ch => !(char.IsLetterOrDigit(ch) || ch == '.' || ch == '-')))
            {
                error = "域名格式不对，请填类似 douyin.com 这样的域名（不要带 https:// 或路径）。";
                return false;
            }
        }
        else
        {
            normalizedTarget = RuleEvaluator.NormalizeProcessName(rawTarget);
            if (normalizedTarget.Length <= 4 || normalizedTarget == ".exe")
            {
                error = "进程名格式不对，请填类似 steam.exe 这样的程序名。";
                return false;
            }
        }

        if (_existingTargets.Contains(normalizedTarget))
        {
            error = _isSite ? "这个域名已经有规则了，直接编辑原来那条吧。" : "这个应用已经有规则了，直接编辑原来那条吧。";
            return false;
        }

        if (!int.TryParse(LimitBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit)
            || limit < 0 || limit > 1440)
        {
            error = "每日限额需要是 0–1440 的整数（0 表示不限时长）。";
            return false;
        }

        if (!ParseWindows(WindowsBox.Text, windows, out error)) return false;
        return true;
    }

    private static bool ParseWindows(string raw, List<TimeWindow> result, out string? error)
    {
        error = null;
        var tokens = raw.Split(new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var tokenRaw in tokens)
        {
            var token = tokenRaw.Trim();
            if (token.Length == 0) continue;
            var parts = Regex.Split(token, @"\s*(?:-|–|—|~|～|至|到)\s*");
            if (parts.Length != 2 || !RuleEvaluator.TryParseClock(parts[0], out var start) || !RuleEvaluator.TryParseClock(parts[1], out var end))
            {
                error = $"禁用时段「{token}」看不懂，请用 22:00-08:00 这样的 24 小时制写法。";
                return false;
            }
            if (start == end)
            {
                error = $"禁用时段「{token}」的开始和结束不能相同。";
                return false;
            }
            var startText = start.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            var endText = end.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            if (result.Any(w => w.Start == startText && w.End == endText)) continue;
            result.Add(new TimeWindow { Start = startText, End = endText });
            if (result.Count > 4)
            {
                error = "禁用时段最多设置 4 段。";
                return false;
            }
        }
        return true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }
}
