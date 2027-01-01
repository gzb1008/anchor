using System.Diagnostics;
using Microsoft.Win32;

namespace Anchor;

public static class AutoStartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Anchor";

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? throw new InvalidOperationException("无法打开当前用户的开机启动注册表项。");
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(exe)) throw new InvalidOperationException("找不到当前程序路径。");
                // Start straight into the tray at login instead of popping the dashboard in the user's face.
                key.SetValue(ValueName, BuildStartupCommand(exe, Environment.GetEnvironmentVariable("ANCHOR_DATA_DIR")));
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "Windows 拒绝了写入开机启动项。常见原因：Anchor 位于带“低完整性”标记的受限目录（例如某些工作区/沙盒），" +
                "或安全软件拦截了未签名程序写注册表。\n\n请把整个 Anchor 文件夹复制或解压到普通用户目录（例如桌面，或 " +
                @"C:\Users\你的用户名\AppData\Local\Programs\Anchor），退出旧程序后从新位置启动，再打开这个开关。" +
                "\n\n原始错误：" + ex.Message, ex);
        }
    }

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Autostart must re-open the same data directory the user explicitly chose. Without carrying
    /// --data-dir forward, a portable/custom-data installation would silently switch to the default folder.
    /// </summary>
    public static string BuildStartupCommand(string exe, string? dataDir)
    {
        var command = $"\"{exe}\" --minimized";
        if (string.IsNullOrWhiteSpace(dataDir)) return command;
        var full = Path.GetFullPath(dataDir.Trim()).Replace("\"", "");
        if (full.EndsWith("\\", StringComparison.Ordinal)) full += "\\";
        return command + $" --data-dir \"{full}\"";
    }
}
