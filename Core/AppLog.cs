using System.Text;

namespace RouteMapper.Core;

public static class AppLog
{
    private static readonly object Sync = new();
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RouteMapper", "Logs");
    public static void Info(string message) => Write("INFO", message, null);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                string file = Path.Combine(LogDirectory, "RouteMapper.log");
                if (File.Exists(file) && new FileInfo(file).Length >= 2 * 1024 * 1024)
                    File.Move(file, file + ".old", true);
                File.AppendAllText(file,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} [{level}] {message}{(ex is null ? "" : Environment.NewLine + ex)}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
        }
        catch { /* Logging must never crash the tool. */ }
    }
}
