using CommunityToolkit.Mvvm.ComponentModel;
using DownloadDude.Core.Engine;
using DownloadDude.Core.Models;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DownloadDude.App.ViewModels;

public sealed partial class GrabberColumnWidths : ObservableObject
{
    [ObservableProperty] public partial double TypeWidth { get; set; } = 62;
    [ObservableProperty] public partial double FileNameWidth { get; set; } = 280;
    [ObservableProperty] public partial double PathWidth { get; set; } = 190;

    public void AdjustType(double delta) => TypeWidth = Math.Clamp(TypeWidth + delta, 46, 160);
    public void AdjustFileName(double delta) => FileNameWidth = Math.Clamp(FileNameWidth + delta, 100, 900);
    public void AdjustPath(double delta) => PathWidth = Math.Clamp(PathWidth + delta, 80, 600);
}

public sealed partial class BatchPreviewItemViewModel : ObservableObject
{
    public string Url { get; }
    public string FileName { get; }
    public string? Referrer { get; }
    public Dictionary<string, string>? Headers { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; } = true;

    public BatchPreviewItemViewModel(string url, string? suggestedFileName = null, string? referrer = null, Dictionary<string, string>? headers = null)
    {
        Url = url;
        Referrer = referrer;
        Headers = headers;
        FileName = !string.IsNullOrWhiteSpace(suggestedFileName)
            ? CategoryResolver.SanitizeFileName(suggestedFileName)
            : CategoryResolver.ExtractFileNameFromUrl(url);
    }
}

public sealed partial class GrabbedFileViewModel : ObservableObject
{
    public GrabbedFileItem Model { get; }
    public GrabberColumnWidths Columns { get; }
    public string Url => Model.Url;
    public string FileName => Model.FileName;
    public string ExtensionBadge => string.IsNullOrWhiteSpace(Model.Extension) ? "FILE" : Model.Extension.TrimStart('.').ToUpperInvariant();
    public string Category => Model.Category;
    public string RelativePath => Model.RelativeSubdirectory;
    public string DepthText => $"L{Model.Depth}";

    [ObservableProperty] public partial bool IsSelected { get; set; } = true;

    public GrabbedFileViewModel(GrabbedFileItem model, GrabberColumnWidths columns)
    {
        Model = model;
        Columns = columns;
    }
}

public sealed partial class QueueItemViewModel : ObservableObject
{
    private static readonly SolidColorBrush RunningBrush = new(Color.FromArgb(255, 34, 197, 94));
    private static readonly SolidColorBrush StoppedBrush = new(Color.FromArgb(255, 100, 116, 139));

    public DownloadQueue Model { get; }
    public string Id => Model.Id;
    public bool CanDelete => !Model.IsDefault;

    [ObservableProperty] public partial string Name { get; set; } = string.Empty;
    [ObservableProperty] public partial int MaxConcurrent { get; set; } = 2;
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool ScheduleEnabled { get; set; }
    [ObservableProperty] public partial string StartTimeLocal { get; set; } = "01:00";
    [ObservableProperty] public partial string StopTimeLocal { get; set; } = string.Empty;
    [ObservableProperty] public partial int OnCompleteIndex { get; set; }
    [ObservableProperty] public partial string StatsText { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusLabel { get; set; } = "Stopped";
    [ObservableProperty] public partial SolidColorBrush StatusBrush { get; set; } = StoppedBrush;

    public QueueItemViewModel(DownloadQueue model, int waitingCount, int activeCount, int completedCount)
    {
        Model = model;
        Refresh(waitingCount, activeCount, completedCount);
    }

    public void Refresh(int waitingCount, int activeCount, int completedCount)
    {
        Name = Model.Name;
        MaxConcurrent = Model.MaxConcurrentDownloads;
        IsRunning = Model.IsRunning;
        ScheduleEnabled = Model.ScheduleEnabled;
        StartTimeLocal = Model.StartTimeLocal;
        StopTimeLocal = Model.StopTimeLocal ?? string.Empty;
        OnCompleteIndex = (int)Model.OnComplete;
        StatusLabel = Model.IsRunning ? "Running" : "Stopped";
        StatusBrush = Model.IsRunning ? RunningBrush : StoppedBrush;
        StatsText = $"{waitingCount} queued/paused  •  {activeCount} active  •  {completedCount} completed";
    }
}
