namespace DownloadDude.Core.Models;

public sealed class DownloadRequest
{
    public required string Url { get; init; }
    public string? FileName { get; init; }
    public string? SaveDirectory { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? CookiesNetscape { get; init; }
    public int? MaxConnections { get; init; }
    public DownloadKind Kind { get; init; } = DownloadKind.DirectHttp;
    public string? YtDlpFormatId { get; init; }
    public string? Referrer { get; init; }
    public string? UserAgent { get; init; }
    public string? QueueId { get; init; }
    public bool StartImmediately { get; init; } = true;
}

public sealed class DownloadItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string QueueId { get; set; } = "main";
    public string Url { get; set; } = string.Empty;
    public string? FinalUrl { get; set; }
    public string FileName { get; set; } = "download";
    public string SaveDirectory { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public DownloadKind Kind { get; set; } = DownloadKind.DirectHttp;
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;

    public long? TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public double? EtaSeconds { get; set; }

    public bool SupportsRange { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public int MaxConnections { get; set; } = 8;
    public string? YtDlpFormatId { get; set; }
    public string? CookiesNetscape { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DownloadSegment> Segments { get; set; } = [];

    public string? ErrorMessage { get; set; }
    public string? StatusDetail { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAtUtc { get; set; }

    public string FullPath => Path.Combine(SaveDirectory, FileName);

    public DownloadItem CloneSnapshot() => new()
    {
        Id = Id,
        QueueId = QueueId,
        Url = Url,
        FinalUrl = FinalUrl,
        FileName = FileName,
        SaveDirectory = SaveDirectory,
        Category = Category,
        Kind = Kind,
        Status = Status,
        TotalBytes = TotalBytes,
        DownloadedBytes = DownloadedBytes,
        SpeedBytesPerSec = SpeedBytesPerSec,
        EtaSeconds = EtaSeconds,
        SupportsRange = SupportsRange,
        ETag = ETag,
        LastModified = LastModified,
        MaxConnections = MaxConnections,
        YtDlpFormatId = YtDlpFormatId,
        CookiesNetscape = CookiesNetscape,
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase),
        Segments = Segments.Select(s => s.Clone()).ToList(),
        ErrorMessage = ErrorMessage,
        StatusDetail = StatusDetail,
        CreatedAtUtc = CreatedAtUtc,
        CompletedAtUtc = CompletedAtUtc
    };

    public double ProgressPercent
    {
        get
        {
            if (Status == DownloadStatus.Completed) return 100.0;
            if (TotalBytes is > 0)
            {
                return Math.Clamp((double)DownloadedBytes / TotalBytes.Value * 100.0, 0.0, 100.0);
            }
            return 0.0;
        }
    }
}
