namespace MonitorControl;

/// <summary>Minimal file logger (%APPDATA%\MonitorControl\log.txt, truncated at 1 MB).</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(AppSettings.Directory, "log.txt");

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}";
        System.Diagnostics.Debug.WriteLine(line);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.Directory);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > 1_000_000) file.Delete();
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch
            {
                // logging must never crash the app
            }
        }
    }
}
