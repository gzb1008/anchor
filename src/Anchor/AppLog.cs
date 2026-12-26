namespace Anchor;

/// <summary>Tiny append-only local log. Never leaves the machine and never contains usage content.</summary>
public static class AppLog
{
    private static readonly object Sync = new();
    private static string _filePath = Path.Combine(Path.GetTempPath(), "anchor.log");

    public static void Configure(string rootDir) => _filePath = Path.Combine(rootDir, "anchor.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(_filePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
