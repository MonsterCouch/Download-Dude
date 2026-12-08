namespace DownloadDude.Core.Models;

public sealed class IpcRequest
{
    public string Action { get; set; } = "ping"; // ping | add_download | add_media | sniffed_media | batch_links | focus
    public string? Url { get; set; }
    public string? FileName { get; set; }
    public string? Referrer { get; set; }
    public string? UserAgent { get; set; }
    public string? PageTitle { get; set; }
    public string? MimeType { get; set; }
    public string? CookiesNetscape { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public List<string>? BatchUrls { get; set; }
}

public sealed class IpcResponse
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
    public string? DownloadId { get; set; }
}

public sealed class SniffedMediaItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = string.Empty;
    public string? PageTitle { get; set; }
    public string? Referrer { get; set; }
    public string? MimeType { get; set; }
    public string? CookiesNetscape { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset DetectedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
