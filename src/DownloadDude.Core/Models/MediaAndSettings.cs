namespace DownloadDude.Core.Models;

public sealed class MediaFormat
{
    public string FormatId { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string Resolution { get; set; } = string.Empty;
    public int? Height { get; set; }
    public double? Fps { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public long? FileSizeBytes { get; set; }
    public string? Note { get; set; }
    public bool IsPreset { get; set; }
    public string DisplayLabel { get; set; } = string.Empty;
}

public sealed class MediaInfo
{
    public string Title { get; set; } = string.Empty;
    public string? Uploader { get; set; }
    public double? DurationSeconds { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string WebpageUrl { get; set; } = string.Empty;
    public string? Extractor { get; set; }
    public List<MediaFormat> Formats { get; set; } = [];
}

public sealed class AppSettings
{
    public string DefaultDownloadDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "DownloadDude");
    public int MaxConnectionsPerDownload { get; set; } = 8;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public long GlobalSpeedLimitBytesPerSec { get; set; } = 0; // 0 = unlimited
    public bool AutoCategorizeFolders { get; set; } = true;
    public bool MonitorClipboard { get; set; } = false;
    public string? CustomToolsDirectory { get; set; }
}
