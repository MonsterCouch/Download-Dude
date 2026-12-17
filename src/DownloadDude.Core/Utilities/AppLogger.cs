using System.Text;

namespace DownloadDude.Core.Utilities;

/// <summary>
/// Lightweight, thread-safe, daily-rotating file logger shared by DownloadDude.App and DownloadDude.NativeHost.
/// Writes to %LocalAppData%\DownloadDude\logs\ and never throws on I/O contention.
/// </summary>
public static class AppLogger
{
    private const long MaxFileSizeBytes = 10L * 1024 * 1024; // 10 MB per daily file
    private const int RetentionDays = 14;

    private static readonly object LockObj = new();
    private static string _logsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DownloadDude",
        "logs");
    private static string _filePrefix = "downloaddude";
    private static bool _pruned;

    public static string LogsDirectory => _logsDir;

    public static string CurrentLogPath =>
        Path.Combine(_logsDir, $"{_filePrefix}-{DateTime.Now:yyyy-MM-dd}.log");

    public static void Configure(string filePrefix = "downloaddude", string? customLogsDirectory = null)
    {
        lock (LockObj)
        {
            _filePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "downloaddude" : filePrefix.Trim();
            if (!string.IsNullOrWhiteSpace(customLogsDirectory))
                _logsDir = customLogsDirectory;
            _pruned = false;
            try { Directory.CreateDirectory(_logsDir); } catch { }
        }
    }

    public static void Info(string component, string message) => Write("INFO", component, message);
    public static void Warn(string component, string message) => Write("WARN", component, message);
    public static void Error(string component, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", component, full);
    }

    private static void Write(string level, string component, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level,-5}] [{component}] {SanitizeLine(message)}{Environment.NewLine}";
        lock (LockObj)
        {
            try
            {
                Directory.CreateDirectory(_logsDir);
                if (!_pruned)
                {
                    _pruned = true;
                    PruneOldLogs();
                }

                var path = CurrentLogPath;
                if (File.Exists(path) && new FileInfo(path).Length >= MaxFileSizeBytes)
                {
                    var rotated = Path.Combine(_logsDir, $"{_filePrefix}-{DateTime.Now:yyyy-MM-dd_HHmmss}.log");
                    try { File.Move(path, rotated, overwrite: true); } catch { }
                }

                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var sw = new StreamWriter(fs, new UTF8Encoding(false));
                sw.Write(line);
            }
            catch
            {
                // Logging must never crash the downloader or UI
            }
        }
    }

    public static string ReadRecentLines(int maxLines = 150)
    {
        try
        {
            if (!Directory.Exists(_logsDir))
                return "No logs recorded yet.";

            var latest = new DirectoryInfo(_logsDir)
                .GetFiles($"{_filePrefix}-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latest is null || !latest.Exists)
                return "No logs recorded yet.";

            var lines = new List<string>();
            using var fs = new FileStream(latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            while (sr.ReadLine() is { } l)
                lines.Add(l);

            if (lines.Count == 0)
                return "Log file is empty.";

            var tail = lines.Skip(Math.Max(0, lines.Count - maxLines));
            return string.Join(Environment.NewLine, tail);
        }
        catch (Exception ex)
        {
            return $"Unable to read log file: {ex.Message}";
        }
    }

    private static void PruneOldLogs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
            foreach (var f in new DirectoryInfo(_logsDir).GetFiles($"{_filePrefix}-*.log"))
            {
                if (f.LastWriteTimeUtc < cutoff)
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    private static string SanitizeLine(string raw)
        => raw.Replace("\r", " ").Replace("\n", " | ");
}
