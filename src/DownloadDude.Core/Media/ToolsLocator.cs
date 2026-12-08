namespace DownloadDude.Core.Media;

public static class ToolsLocator
{
    public static string? FindTool(string executableName, string? customToolsDir = null)
    {
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(customToolsDir))
            candidates.Add(Path.Combine(customToolsDir, executableName));

        // Check app base directory and walk up up to 6 parent directories (handles bin/x64/Debug/... in dev)
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "tools", executableName));
            candidates.Add(Path.Combine(dir.FullName, executableName));
            dir = dir.Parent;
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        // Fall back to system PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(segment.Trim(), executableName);
            if (File.Exists(full))
                return full;
        }

        return null;
    }

    public static string? FindYtDlp(string? customToolsDir = null) => FindTool("yt-dlp.exe", customToolsDir);
    public static string? FindFfmpeg(string? customToolsDir = null) => FindTool("ffmpeg.exe", customToolsDir);
}
