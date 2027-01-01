using System.Windows;
using System.Threading;
using System.Runtime.InteropServices;
using Anchor.Core;
using Drawing = System.Drawing;
using WF = System.Windows.Forms;

namespace Anchor;

public partial class App : Application
{
    private WF.NotifyIcon? _tray;
    private MainWindow? _main;
    private OverlayWindow? _overlay;
    private ForegroundGuard? _guard;
    private LocalApiServer? _server;
    private string? _tourDir;
    private Mutex? _instanceMutex;
    private const string ShowEventName = @"Local\Anchor.Desktop.Show";
    private EventWaitHandle? _showEvent;
    private Thread? _showListener;
    private volatile bool _stopShowListener;
    private ReminderToastWindow? _reminderToast;
    private readonly Queue<(string Title, string Message)> _reminderQueue = new();

    public AnchorService Service { get; private set; } = null!;
    public bool IsExiting { get; private set; }
    public bool ServerRunning => _tourDir is not null || _server?.IsRunning == true;
    public string? ServerError => _tourDir is not null ? null : _server?.LastError;
    public string? ExtensionDir { get; private set; }
    public bool StartMinimized { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write("unhandled: " + args.Exception);
            MessageBox.Show("锚点遇到一个错误：\n\n" + args.Exception.Message + "\n\n详情已写入本地日志。", "锚点",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        // One tracker per desktop session; a second copy would only fight over the same files and port.
        // The offscreen UI tour is the exception: it never starts protection or the API, and uses its own
        // isolated data directory, so it can run for documentation even while the real app is open.
        var tourRequested = e.Args.Any(a => a.Equals("--ui-tour", StringComparison.OrdinalIgnoreCase));
        _instanceMutex = new Mutex(true, tourRequested ? @"Local\Anchor.Desktop.Singleton.Tour" : @"Local\Anchor.Desktop.Singleton", out var createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            var signaled = !tourRequested && SignalExistingInstance();
            if (!signaled)
            {
                MessageBox.Show("锚点已经在运行了。\n\n请在系统托盘（右下角）找到船锚图标，双击打开。", "锚点",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown(0);
            return;
        }

        try
        {
            // Optional portable/dev mode: Anchor.exe --data-dir <folder>
            for (var i = 0; i + 1 < e.Args.Length; i++)
            {
                if (e.Args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Args[i + 1]))
                {
                    Environment.SetEnvironmentVariable("ANCHOR_DATA_DIR", Path.GetFullPath(e.Args[i + 1]));
                    break;
                }
            }
            foreach (var arg in e.Args)
                if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) StartMinimized = true;
            for (var i = 0; i + 1 < e.Args.Length; i++)
            {
                if (e.Args[i].Equals("--ui-tour", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Args[i + 1]))
                {
                    _tourDir = Path.GetFullPath(e.Args[i + 1]);
                    break;
                }
            }

            Service = AnchorService.CreateDefault();
            AppLog.Configure(Service.RootDir);
            AppLog.Write("---- Anchor 0.10.0 starting ----");
            AppLog.Write("data dir: " + Service.RootDir);

            if (Service.Config.AutoStart)
            {
                try { AutoStartManager.Apply(true); }
                catch (Exception ex) { AppLog.Write("auto start refresh failed: " + ex.Message); }
            }

            ExtensionDir = FindExtensionDir();
            AppLog.Write("extension dir: " + (ExtensionDir ?? "(not found)"));

            _server = new LocalApiServer(Service);
            if (_tourDir is null)
            {
                _server.Start();
                if (!_server.IsRunning) AppLog.Write("api server unavailable: " + _server.LastError);
            }

            _overlay = new OverlayWindow(Service);
            _main = new MainWindow(Service, this);
            MainWindow = _main;
            if (StartMinimized && _tourDir is null) _main.Opacity = 0;
            _main.Show();
            if (_tourDir is not null)
            {
                AppLog.Write("ui tour mode -> " + _tourDir);
                var tourDir = _tourDir;
                Dispatcher.BeginInvoke(new Action(async () => await UiTour.RunAsync(this, _main, _overlay, tourDir)));
                return;
            }
            SetupTray();
            _guard = new ForegroundGuard(Service, _overlay, this);
            _guard.Start();
            StartShowListener();
        }
        catch (Exception ex)
        {
            AppLog.Write("startup failed: " + ex);
            MessageBox.Show("锚点启动失败：\n\n" + ex.Message, "锚点", MessageBoxButton.OK, MessageBoxImage.Error);
            IsExiting = true;
            Shutdown(1);
        }
    }

    private void SetupTray()
    {
        Drawing.Icon icon;
        try { icon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "") ?? Drawing.SystemIcons.Application; }
        catch { icon = Drawing.SystemIcons.Application; }

        var menu = new WF.ContextMenuStrip
        {
            BackColor = Drawing.Color.FromArgb(18, 26, 34),
            ForeColor = Drawing.Color.FromArgb(234, 242, 248),
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Padding = new WF.Padding(4),
        };
        var openItem = MenuItem("打开锚点");
        openItem.Font = new Drawing.Font(openItem.Font, Drawing.FontStyle.Bold);
        openItem.Click += (_, _) => ShowSection("overview");
        var statsItem = MenuItem("今日总览");
        statsItem.Click += (_, _) => ShowSection("overview");
        var rulesItem = MenuItem("规则设置");
        rulesItem.Click += (_, _) => ShowSection("apps");
        var nightItem = MenuItem("统一夜间");
        nightItem.Click += (_, _) => ShowSection("night");
        var exitItem = MenuItem("退出锚点");
        exitItem.ForeColor = Drawing.Color.FromArgb(251, 113, 133);
        exitItem.Click += (_, _) => ExitFromTray();
        menu.Items.AddRange(new WF.ToolStripItem[]
        {
            openItem, statsItem, rulesItem, nightItem, new WF.ToolStripSeparator(), exitItem,
        });

        _tray = new WF.NotifyIcon
        {
            Icon = icon,
            Text = "锚点 Anchor · 正在守护",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowSection("overview");
    }

    private static WF.ToolStripMenuItem MenuItem(string text) => new(text)
    {
        BackColor = Drawing.Color.FromArgb(18, 26, 34),
        ForeColor = Drawing.Color.FromArgb(234, 242, 248),
        Padding = new WF.Padding(4, 6, 4, 6),
    };

    public void ShowSection(string section)
    {
        if (_main is null) return;
        // Opening the dashboard from the tray (or via a second launch) should not stay buried under the
        // topmost boundary wall. Re-entering the blocked app raises the wall again on the next guard tick.
        if (_overlay is { IsVisible: true }) _overlay.HideOverlay();
        _main.ShowSection(section);
    }

    public void NotifyTray(string title, string message)
    {
        try
        {
            AppLog.Write($"reminder: {title} | {message}");
            if (Service?.Config.ReminderSound == true)
            {
                try { MessageBeep(0x00000040); } catch { /* a missing beep is harmless */ }
            }
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => EnqueueReminder(title, message)));
                return;
            }
            EnqueueReminder(title, message);
        }
        catch (Exception ex)
        {
            AppLog.Write("tray notification failed: " + ex.Message);
        }
    }

    private void EnqueueReminder(string title, string message)
    {
        if (IsExiting) return;
        _reminderQueue.Enqueue((title, message));
        ShowNextReminder();
    }

    private void ShowNextReminder()
    {
        if (IsExiting) return;
        if (_reminderToast is { IsVisible: true }) return;
        if (_reminderQueue.Count == 0) return;
        var next = _reminderQueue.Dequeue();
        try
        {
            if (_reminderToast is null)
            {
                _reminderToast = new ReminderToastWindow();
                _reminderToast.Dismissed += ShowNextReminder;
            }
            _reminderToast.ShowReminder(next.Title, next.Message);
        }
        catch (Exception ex)
        {
            AppLog.Write("reminder toast failed: " + ex.Message);
            try
            {
                if (_tray is { Visible: true }) _tray.ShowBalloonTip(6000, next.Title, next.Message, WF.ToolTipIcon.Info);
            }
            catch { /* a missing balloon is harmless */ }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint uType);

    internal void FinishTour()
    {
        if (IsExiting) return;
        IsExiting = true;
        try { _server?.Dispose(); } catch { /* ignore */ }
        try { _tray?.Dispose(); } catch { /* ignore */ }
        Shutdown(0);
    }

    private void ExitFromTray()
    {
        if (IsExiting) return;
        var answer = WF.MessageBox.Show(
            "退出后，应用与网站规则都会暂停，直到下次启动锚点。\n\n今天已经记录的时长和解锁记录会保留。\n\n确定退出吗？",
            "退出锚点", WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Warning, WF.MessageBoxDefaultButton.Button2);
        if (answer != WF.DialogResult.Yes) return;
        IsExiting = true;
        _guard?.Dispose();
        try { _server?.Dispose(); } catch { /* ignore */ }
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        Shutdown(0);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsExiting = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        _guard?.Dispose();
        try { _reminderToast?.Close(); } catch { /* ignore */ }
        _reminderToast = null;
        _reminderQueue.Clear();
        try { _server?.Dispose(); } catch { /* ignore */ }
        try { _tray?.Dispose(); } catch { /* ignore */ }
        _stopShowListener = true;
        try { _showEvent?.Set(); } catch { /* ignore */ }
        try { _showListener?.Join(300); } catch { /* ignore */ }
        try { _showEvent?.Dispose(); } catch { /* ignore */ }
        _showEvent = null;
        _showListener = null;
        try
        {
            if (_instanceMutex is not null)
            {
                _instanceMutex.ReleaseMutex();
                _instanceMutex.Dispose();
                _instanceMutex = null;
            }
        }
        catch { /* the process is exiting anyway */ }
        base.OnExit(e);
    }

    /// <summary>
    /// A second launch (desktop shortcut / Start menu) wakes the already-running instance instead of only
    /// showing an "already running" box. The hidden window is shown and activated on its UI thread.
    /// </summary>
    private static bool SignalExistingInstance()
    {
        for (var i = 0; i < 25; i++)
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(120);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private void StartShowListener()
    {
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _stopShowListener = false;
            _showListener = new Thread(() =>
            {
                while (!_stopShowListener)
                {
                    try
                    {
                        if (!_showEvent!.WaitOne(250)) continue;
                        if (_stopShowListener) break;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!IsExiting) ShowSection("overview");
                        }));
                    }
                    catch
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "Anchor show listener",
            };
            _showListener.Start();
        }
        catch (Exception ex)
        {
            AppLog.Write("show listener init failed: " + ex.Message);
        }
    }

    private static string? FindExtensionDir()
    {
        var candidates = new List<string>();
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 9 && dir is not null; i++, dir = dir.Parent)
                candidates.Add(Path.Combine(dir.FullName, "extension"));
        }
        catch { /* ignore */ }
        try { candidates.Add(Path.Combine(Environment.CurrentDirectory, "extension")); } catch { /* ignore */ }
        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(Path.Combine(candidate, "manifest.json"))) return Path.GetFullPath(candidate);
            }
            catch { /* ignore invalid paths */ }
        }
        return null;
    }
}
