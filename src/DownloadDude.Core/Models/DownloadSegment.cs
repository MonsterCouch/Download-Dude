namespace DownloadDude.Core.Models;

public enum DownloadStatus
{
    Queued,
    Probing,
    Downloading,
    Merging,
    Paused,
    Completed,
    Failed,
    Cancelled
}

public enum DownloadKind
{
    DirectHttp,
    MediaYtDlp
}

public enum SegmentState
{
    Pending,
    Active,
    Completed,
    Failed
}

public sealed class DownloadSegment
{
    public int Index { get; set; }
    public long StartOffset { get; set; }
    /// <summary>
    /// Inclusive end offset, or -1 if total length is unknown.
    /// </summary>
    public long EndOffset { get; set; }
    public long DownloadedBytes { get; set; }
    public SegmentState State { get; set; } = SegmentState.Pending;

    public long CurrentOffset => StartOffset + DownloadedBytes;

    public long TotalLength => EndOffset < 0 ? -1 : Math.Max(0, EndOffset - StartOffset + 1);

    public long RemainingBytes => EndOffset < 0 ? -1 : Math.Max(0, EndOffset - CurrentOffset + 1);

    public DownloadSegment Clone() => new()
    {
        Index = Index,
        StartOffset = StartOffset,
        EndOffset = EndOffset,
        DownloadedBytes = DownloadedBytes,
        State = State
    };
}
