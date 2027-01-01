namespace Anchor;

/// <summary>
/// Tiny local log with one rotated generation (2 MB cap). It may contain rule target names and reminder
/// text (including a few minutes of quota), but never API keys, window titles, page content or unlock reasons.
/// </summary>
public static class AppLog
{
    private static readonly object Sync = new();
    private const long MaxLogBytes = 2 * 1024 * 1024;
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
                try
                {
                    var info = new FileInfo(_filePath);
                    if (info.Exists && info.Length > MaxLogBytes)
                        File.Move(_filePath, _filePath + ".1", overwrite: true);
                }
                catch { /* rotation is best-effort; logging must still work */ }
                File.AppendAllText(_filePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
