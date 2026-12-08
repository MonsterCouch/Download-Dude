namespace DownloadDude.Core.Models;

public enum QueueCompletionAction
{
    None,
    OpenFolder,
    ShutdownPc
}

public sealed class DownloadQueue
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Main Queue";
    public int MaxConcurrentDownloads { get; set; } = 3;
    public bool IsRunning { get; set; } = true;
    public bool ScheduleEnabled { get; set; } = false;
    /// <summary>
    /// Local time-of-day (HH:mm) to automatically start the queue.
    /// </summary>
    public string StartTimeLocal { get; set; } = "01:00";
    /// <summary>
    /// Optional local time-of-day (HH:mm) to automatically pause the queue.
    /// </summary>
    public string? StopTimeLocal { get; set; }
    public QueueCompletionAction OnComplete { get; set; } = QueueCompletionAction.None;
    public bool IsDefault { get; set; } = false;
}
