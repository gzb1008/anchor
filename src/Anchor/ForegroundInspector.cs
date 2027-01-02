using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Anchor;

public sealed class ForegroundInfo
{
    public IntPtr Hwnd { get; init; }
    public int Pid { get; init; }
    public string ProcessName { get; init; } = "";
    public string Title { get; init; } = "";
}

/// <summary>Read-only Win32 helpers: which window is in front, how long since the last input.</summary>
public static class ForegroundInspector
{
    private const int SwMinimize = 6;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int command);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint TickCount;
    }

    public static ForegroundInfo? Capture()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;
        string processName;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            processName = process.ProcessName + ".exe";
        }
        catch
        {
            return null;
        }
        var title = new StringBuilder(256);
        GetWindowText(hwnd, title, title.Capacity);
        return new ForegroundInfo { Hwnd = hwnd, Pid = (int)pid, ProcessName = processName, Title = title.ToString() };
    }

    public static int GetIdleSeconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return 0;
        var diff = unchecked((uint)Environment.TickCount - info.TickCount);
        return (int)Math.Min(diff / 1000, int.MaxValue);
    }

    public static void Minimize(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) ShowWindowAsync(hwnd, SwMinimize);
    }
}
