using System.Windows;
using System.Threading;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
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
    private const string ExitEventName = @"Local\Anchor.Desktop.Exit";
    private const string InstanceRegistryDirName = "instances";
    private string _showEventName = ShowEventName;
    private string _exitEventName = ExitEventName;
    private string? _instanceMutexName;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _exitEvent;
    private WF.ToolStripMenuItem? _cancelExitMenuItem;
    private DateTime? _exitScheduledAtUtc;
    private string? _maintenanceToken;
    private DateTime _maintenanceTokenExpiresUtc = DateTime.MinValue;
    private string? _instanceFile;
    private Thread? _showListener;
    private volatile bool _stopShowListener;
    private ReminderToastWindow? _reminderToast;
    private readonly Queue<(string Title, string Message)> _reminderQueue = new();

    public AnchorService Service { get; private set; } = null!;
    public bool IsExiting { get; private set; }
    public bool ServerRunning => _tourDir is not null || _server?.IsRunning == true;
    public LocalApiServer? Server => _server;
    public string? ServerError => _tourDir is not null ? null : _server?.LastError;
    public bool IsTourMode => _tourDir is not null;
    public DateTime? ExtensionLastSeenUtc => _tourDir is not null ? null : _server?.LastExtensionSeenUtc;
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

        var tourRequested = e.Args.Any(a => a.Equals("--ui-tour", StringComparison.OrdinalIgnoreCase));
        string? dataDirArg = null;
        string? tourDirArg = null;
        string? maintenanceTokenArg = null;
        string? exitEventArg = null;
        var allowDemoData = false;
        for (var i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length && !string.IsNullOrWhiteSpace(e.Args[i + 1]))
            {
                try { dataDirArg = Path.GetFullPath(e.Args[i + 1]); } catch { dataDirArg = null; }
            }
            else if (e.Args[i].Equals("--ui-tour", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length && !string.IsNullOrWhiteSpace(e.Args[i + 1]))
            {
                try { tourDirArg = Path.GetFullPath(e.Args[i + 1]); } catch { tourDirArg = null; }
            }
            else if (e.Args[i].Equals("--allow-demo-data", StringComparison.OrdinalIgnoreCase))
            {
                allowDemoData = true;
            }
            else if (e.Args[i].Equals("--maintenance-token", StringComparison.OrdinalIgnoreCase)
                     && i + 1 < e.Args.Length)
            {
                maintenanceTokenArg = e.Args[i + 1];
            }
            else if (e.Args[i].Equals("--exit-event", StringComparison.OrdinalIgnoreCase)
                     && i + 1 < e.Args.Length)
            {
                var candidate = e.Args[i + 1];
                if (candidate.StartsWith(ExitEventName + ".", StringComparison.Ordinal)
                    && candidate.IndexOfAny(new[] { '\0', '\r', '\n', '"' }) < 0)
                    exitEventArg = candidate;
            }
        }
        var requestExit = e.Args.Any(arg => arg.Equals("--request-exit", StringComparison.OrdinalIgnoreCase));

        // The offscreen UI tour seeds synthetic config/usage and has no protection guard. It must never
        // run against real data or an accidentally omitted output directory.
        if (tourRequested)
        {
            var problems = new List<string>();
            if (dataDirArg is null) problems.Add("缺少 --data-dir <空的临时数据目录>");
            if (tourDirArg is null) problems.Add("缺少 --ui-tour <截图输出目录>");
            if (!allowDemoData) problems.Add("缺少 --allow-demo-data（确认写入合成演示数据）");
            if (dataDirArg is not null)
            {
                if (SamePath(dataDirArg, AnchorPaths.LocalAppDataRoot) || SamePath(dataDirArg, AnchorPaths.PortableRoot))
                    problems.Add("--data-dir 不能指向默认数据目录或真实的便携数据目录");
                try
                {
                    if (Directory.Exists(dataDirArg) && Directory.EnumerateFileSystemEntries(dataDirArg).Any())
                        problems.Add("--data-dir 必须是空目录或尚不存在的目录");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add("无法检查 --data-dir：" + ex.Message);
                }
            }
            if (problems.Count > 0)
            {
                MessageBox.Show(
                    "UI 巡检会写入合成演示数据，只能在隔离的数据目录中运行：\n\n- " + string.Join("\n- ", problems) +
                    "\n\n示例：Anchor.exe --data-dir D:\\temp\\anchor-demo --allow-demo-data --ui-tour D:\\temp\\anchor-shots",
                    "锚点 · UI 巡检已阻止", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
        }

        // One tracker per desktop session; a second copy would only fight over the same files and port.
        // The tour uses its own mutex and isolated validated data directory, so it can run for documentation
        // even while the real app is open.
        // An explicit --data-dir binds the single-instance mutex to that exact directory. Two
        // instances (even with different ANCHOR_INSTANCE_SUFFIX values) can no longer race over the
        // same config/usage files, while a test instance with its own directory can still run beside
        // the installed app.
        var instanceSuffix = "";
        var mutexDataDir = dataDirArg;
        if (string.IsNullOrWhiteSpace(mutexDataDir))
        {
            var envDataDir = Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(envDataDir))
            {
                try { mutexDataDir = Path.GetFullPath(envDataDir); }
                catch { mutexDataDir = null; }
            }
        }
        if (mutexDataDir is not null && !tourRequested)
        {
            var normalized = Path.GetFullPath(mutexDataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
            instanceSuffix = ".data-" + hash;
        }
        if (instanceSuffix.Length > 0)
        {
            _showEventName += instanceSuffix;
            _exitEventName += instanceSuffix;
        }
        if (requestExit)
        {
            // The helper writes a short-lived request file and then signals the matching instance.
            // A valid maintenance token (only present after the user confirmed an update) exits
            // immediately; otherwise the running app must confirm with the user.
            string? exitDir = dataDirArg;
            if (string.IsNullOrWhiteSpace(exitDir))
            {
                var envDir = Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR");
                if (!string.IsNullOrWhiteSpace(envDir))
                {
                    try { exitDir = Path.GetFullPath(envDir); }
                    catch { exitDir = null; }
                }
            }
            var explicitExitDir = exitDir;
            if (string.IsNullOrWhiteSpace(exitDir))
            {
                var local = AnchorPaths.LocalAppDataRoot;
                var portable = AnchorPaths.PortableRoot;
                exitDir = File.Exists(Path.Combine(local, "config.json"))
                    ? local
                    : File.Exists(Path.Combine(portable, "config.json")) ? portable : local;
            }
            var requestPath = Path.Combine(exitDir, "maintenance-request.json");
            if (exitEventArg is not null && explicitExitDir is not null && !Directory.Exists(explicitExitDir))
            {
                // A stale registration points at a data directory that no longer exists. Do not
                // recreate it just to leave a request behind.
                Shutdown(0);
                return;
            }
            var wroteRequest = false;
            try
            {
                Directory.CreateDirectory(exitDir);
                File.WriteAllText(requestPath, System.Text.Json.JsonSerializer.Serialize(new
                {
                    token = maintenanceTokenArg ?? "",
                    atUtc = DateTime.UtcNow,
                }));
                wroteRequest = true;
                // Registered custom-data instances publish their exact exit event. The helper still
                // needs the instance's own data directory for the request file, so ignore an event
                // name that arrived without one.
                var targetEvent = exitEventArg is not null && explicitExitDir is not null
                    ? exitEventArg
                    : _exitEventName;
                using var exit = EventWaitHandle.OpenExisting(targetEvent);
                exit.Set();
            }
            catch
            {
                // No matching instance (or the request file could not be written): remove the
                // request so a later start cannot mistake it for a fresh maintenance request.
                if (wroteRequest) { try { File.Delete(requestPath); } catch { /* best effort */ } }
            }
            Shutdown(0);
            return;
        }
        var mutexName = tourRequested
            ? @"Local\Anchor.Desktop.Singleton.Tour"
            : @"Local\Anchor.Desktop.Singleton" + instanceSuffix;
        _instanceMutex = new Mutex(true, mutexName, out var createdNew);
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
        _instanceMutexName = mutexName;

        try
        {
            // Optional portable/dev mode: Anchor.exe --data-dir <folder>
            if (dataDirArg is not null) Environment.SetEnvironmentVariable("ANCHOR_DATA_DIR", dataDirArg);
            foreach (var arg in e.Args)
                if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) StartMinimized = true;
            _tourDir = tourRequested ? tourDirArg : null;

            // The offscreen UI tour is synthetic and must not show a real 15-minute cooldown
            // banner or queue tour setup changes.
            Service = AnchorService.CreateDefault(relaxationCooldown: tourRequested ? TimeSpan.Zero : null);
            AppLog.Configure(Service.RootDir);
            AppLog.Write("---- Anchor 0.14.1 starting ----");
            AppLog.Write("data dir: " + Service.RootDir);
            try
            {
                var staleRequest = Path.Combine(Service.RootDir, "maintenance-request.json");
                if (File.Exists(staleRequest)) File.Delete(staleRequest);
            }
            catch { /* a stale maintenance request must not prevent startup */ }
            if (_tourDir is null && instanceSuffix.Length > 0) RegisterInstance();

            if (Service.Config.AutoStart)
            {
                try { AutoStartManager.Apply(true); }
                catch (Exception ex) { AppLog.Write("auto start refresh failed: " + ex.Message); }
            }

            ExtensionDir = FindExtensionDir();
            AppLog.Write("extension dir: " + (ExtensionDir ?? "(not found)"));

            var apiPort = LocalApiServer.DefaultPort;
            // Development/E2E isolation only: an explicit --data-dir plus ANCHOR_API_PORT lets a
            // second instance run beside the installed app on a different loopback port.
            if (dataDirArg is not null && int.TryParse(Environment.GetEnvironmentVariable("ANCHOR_API_PORT"), out var testPort)
                && testPort is >= 1024 and <= 65535)
                apiPort = testPort;
            _server = new LocalApiServer(Service, apiPort);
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
            if (_tourDir is null && _server is not null && !_server.IsRunning)
            {
                var apiError = _server.LastError ?? "未知原因";
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsExiting) return;
                    MessageBox.Show(_main,
                        "锚点无法启动本机接口，浏览器扩展将无法与锚点通信，网站规则当前不会生效。\n\n原因：" + apiError +
                        "\n\n请关闭占用 127.0.0.1:18731 的程序后重启锚点；在修复前，应用规则仍可正常工作。",
                        "锚点 · 浏览器扩展连接失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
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

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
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
        _cancelExitMenuItem = MenuItem("取消退出倒计时");
        _cancelExitMenuItem.Visible = false;
        _cancelExitMenuItem.Click += (_, _) => CancelScheduledExit();
        menu.Items.AddRange(new WF.ToolStripItem[]
        {
            openItem, statsItem, rulesItem, nightItem, _cancelExitMenuItem, new WF.ToolStripSeparator(), exitItem,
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
        if (_exitScheduledAtUtc is { } scheduled)
        {
            var remaining = Math.Max(1, (int)Math.Ceiling((scheduled - DateTime.UtcNow).TotalMinutes));
            WF.MessageBox.Show($"退出已经安排在约 {remaining} 分钟后；在这之前保护仍然有效。\n\n要改变主意，请在托盘菜单点「取消退出倒计时」，或打开主窗口点顶部提示条的「取消退出」。",
                "退出锚点 · 已安排", WF.MessageBoxButtons.OK, WF.MessageBoxIcon.Information);
            return;
        }
        if (Service?.HasActiveProtection == true)
        {
            var answer = WF.MessageBox.Show(
                "当前还有启用的规则/夜间禁用/分类限额。立即退出会让全部应用和网站保护暂停，直到下次启动锚点。\n\n" +
                "是否安排 15 分钟后退出？安排后保护仍会继续运行，期间可在主窗口顶部或托盘菜单取消。",
                "退出锚点 · 需要缓冲", WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Warning, WF.MessageBoxDefaultButton.Button2);
            if (answer != WF.DialogResult.Yes) return;
            _exitScheduledAtUtc = DateTime.UtcNow.AddMinutes(15);
            RefreshExitMenu();
            try
            {
                if (_tray?.Visible == true)
                    _tray.ShowBalloonTip(6000, "退出已安排", "锚点将在约 15 分钟后退出；在此之前保护仍然有效。可在托盘菜单或主窗口取消。", WF.ToolTipIcon.Warning);
            }
            catch { /* balloon is optional */ }
            AppLog.Write("tray exit scheduled in 15 minutes");
            return;
        }
        var confirm = WF.MessageBox.Show(
            "退出后，应用与网站规则都会暂停，直到下次启动锚点。\n\n今天已经记录的时长和解锁记录会保留。\n\n确定退出吗？",
            "退出锚点", WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Warning, WF.MessageBoxDefaultButton.Button2);
        if (confirm != WF.DialogResult.Yes) return;
        ExitImmediately();
    }

    public int? ScheduledExitSecondsRemaining
    {
        get
        {
            if (_exitScheduledAtUtc is not { } at) return null;
            return Math.Max(0, (int)Math.Ceiling((at - DateTime.UtcNow).TotalSeconds));
        }
    }

    public void CancelScheduledExit()
    {
        if (_exitScheduledAtUtc is null) return;
        _exitScheduledAtUtc = null;
        RefreshExitMenu();
        AppLog.Write("scheduled exit cancelled");
    }

    private void RefreshExitMenu()
    {
        if (_cancelExitMenuItem is null) return;
        _cancelExitMenuItem.Visible = _exitScheduledAtUtc is not null;
        if (_cancelExitMenuItem.Visible)
            _cancelExitMenuItem.Text = "取消退出倒计时（约 " + Math.Max(1, (int)Math.Ceiling(ScheduledExitSecondsRemaining.GetValueOrDefault() / 60.0)) + " 分钟后退出）";
        else
            _cancelExitMenuItem.Text = "取消退出倒计时";
    }

    /// <summary>Called from the guard tick; exits once the user's delayed exit is due.</summary>
    public void ProcessPendingExit()
    {
        if (IsExiting || _exitScheduledAtUtc is not { } at) return;
        if (DateTime.UtcNow < at) return;
        _exitScheduledAtUtc = null;
        RefreshExitMenu();
        AppLog.Write("scheduled exit due");
        ExitImmediately();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsExiting = true;
        try { Service?.FlushUsage(); } catch (Exception ex) { AppLog.Write("flush usage on session end failed: " + ex); }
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
        try { Service?.FlushUsage(); } catch (Exception ex) { AppLog.Write("final usage flush failed: " + ex); }
        try { _tray?.Dispose(); } catch { /* ignore */ }
        _stopShowListener = true;
        try { _showEvent?.Set(); } catch { /* ignore */ }
        try { _exitEvent?.Set(); } catch { /* ignore */ }
        try { _showListener?.Join(300); } catch { /* ignore */ }
        try { _showEvent?.Dispose(); } catch { /* ignore */ }
        try { _exitEvent?.Dispose(); } catch { /* ignore */ }
        try { if (_instanceFile is not null) File.Delete(_instanceFile); } catch { /* best effort */ }
        _instanceFile = null;
        _showEvent = null;
        _exitEvent = null;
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
    /// Registers a custom --data-dir / ANCHOR_DATA_DIR instance in a fixed per-user folder so the
    /// installer/uninstaller can find and ask it to exit. Default instances are discovered through
    /// their well-known mutex and are not registered. The file contains only process-local identifiers
    /// (event, mutex, data directory, executable and pid); no pairing or AI secrets are written.
    /// </summary>
    private void RegisterInstance()
    {
        if (_instanceMutexName is null || Service is null) return;
        try
        {
            var directory = Path.Combine(AnchorPaths.LocalAppDataRoot, InstanceRegistryDirName);
            Directory.CreateDirectory(directory);
            var processPath = Environment.ProcessPath
                              ?? Path.Combine(AppContext.BaseDirectory, "Anchor.exe");
            var lines = new[]
            {
                "version=1",
                "pid=" + Environment.ProcessId,
                "event=" + _exitEventName,
                "mutex=" + _instanceMutexName,
                "dataDir=" + Service.RootDir,
                "exe=" + processPath,
            };
            if (lines.Any(line => line.IndexOfAny(new[] { '\r', '\n' }) >= 0))
                throw new InvalidOperationException("instance registry value contains a line break");
            var path = Path.Combine(directory, "pid-" + Environment.ProcessId + ".txt");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, string.Join("\n", lines) + "\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.Move(temp, path, overwrite: true);
            _instanceFile = path;
            PruneStaleInstanceFiles(directory, path);
        }
        catch (Exception ex)
        {
            AppLog.Write("instance registry write failed: " + ex.Message);
        }
    }

    private static void PruneStaleInstanceFiles(string directory, string currentFile)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "pid-*.txt"))
            {
                if (string.Equals(file, currentFile, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (!name.StartsWith("pid-", StringComparison.OrdinalIgnoreCase)
                        || !int.TryParse(name.AsSpan(4), out var pid)
                        || pid == Environment.ProcessId)
                        continue;
                    var alive = true;
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        alive = !process.HasExited;
                    }
                    catch (ArgumentException) { alive = false; }
                    catch (InvalidOperationException) { alive = false; }
                    catch { /* cannot prove it is stale; keep the registration */ }
                    if (!alive) File.Delete(file);
                }
                catch { /* a later start or the installer will skip stale entries */ }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("instance registry cleanup failed: " + ex.Message);
        }
    }

    /// <summary>
    /// A second launch (desktop shortcut / Start menu) wakes the already-running instance instead of only
    /// showing an "already running" box. The hidden window is shown and activated on its UI thread.
    /// </summary>
    private bool SignalExistingInstance()
    {
        for (var i = 0; i < 25; i++)
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(_showEventName);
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
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _showEventName);
            _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _exitEventName);
            _stopShowListener = false;
            _showListener = new Thread(() =>
            {
                while (!_stopShowListener)
                {
                    try
                    {
                        var signaled = WaitHandle.WaitAny(new WaitHandle[] { _showEvent!, _exitEvent! }, 250);
                        if (signaled == WaitHandle.WaitTimeout) continue;
                        if (_stopShowListener) break;
                        if (signaled == 1)
                        {
                            Dispatcher.BeginInvoke(new Action(HandleMaintenanceExitRequest));
                            // Keep listening after the request: the user may decline (or an invalid
                            // token request may be shown), and the installer/uninstaller can ask again.
                        }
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

    internal string CreateMaintenanceToken()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _maintenanceToken = token;
        _maintenanceTokenExpiresUtc = DateTime.UtcNow.AddMinutes(10);
        return token;
    }

    private void HandleMaintenanceExitRequest()
    {
        if (IsExiting) return;
        var root = Service?.RootDir ?? AnchorPaths.LocalAppDataRoot;
        var requestPath = Path.Combine(root, "maintenance-request.json");
        var provided = "";
        var requestTime = DateTime.MinValue;
        var hasRequest = false;
        try
        {
            if (File.Exists(requestPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(requestPath));
                hasRequest = true;
                provided = doc.RootElement.TryGetProperty("token", out var tokenEl) && tokenEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? tokenEl.GetString() ?? "" : "";
                if (doc.RootElement.TryGetProperty("atUtc", out var atEl) && atEl.ValueKind == System.Text.Json.JsonValueKind.String
                    && DateTime.TryParse(atEl.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                    requestTime = parsed.ToUniversalTime();
                File.Delete(requestPath);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("maintenance request read failed: " + ex.Message);
        }

        var now = DateTime.UtcNow;
        var validToken = hasRequest
                         && provided.Length > 0
                         && _maintenanceToken is not null
                         && now <= _maintenanceTokenExpiresUtc
                         && (now - requestTime).Duration() <= TimeSpan.FromMinutes(1)
                         && provided.Length == _maintenanceToken.Length
                         && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(_maintenanceToken));
        if (validToken)
        {
            AppLog.Write("graceful exit requested by installer (valid maintenance token)");
            ExitImmediately();
            return;
        }

        // No token (e.g. a manual uninstall request) or an invalid/expired token must never cause a
        // silent exit. Ask the user, so a random local script cannot stop protection without notice.
        var message = hasRequest && provided.Length > 0
            ? "收到一个退出锚点的维护请求，但凭据无效或已过期。\n\n退出会暂停全部应用和网站保护与计时。确定要退出吗？"
            : "有程序（例如安装或卸载程序）请求退出锚点。\n\n退出会暂停全部应用和网站保护与计时。确定要退出吗？";
        var answer = WF.MessageBox.Show(message, "锚点 · 请确认退出", WF.MessageBoxButtons.YesNo,
            WF.MessageBoxIcon.Warning, WF.MessageBoxDefaultButton.Button2);
        AppLog.Write(answer == WF.DialogResult.Yes ? "external exit request confirmed by user" : "external exit request declined");
        if (answer == WF.DialogResult.Yes) ExitImmediately();
    }

    private void ExitImmediately()
    {
        if (IsExiting) return;
        IsExiting = true;
        // OnExit disposes the guard/server/tray and flushes usage synchronously before the
        // single-instance mutex is released, so the installer can safely replace files.
        Shutdown(0);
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
