using CommunityToolkit.Mvvm.ComponentModel;
using DownloadDude.Core.Models;
using DownloadDude.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DownloadDude.App.ViewModels;

public sealed partial class DownloadItemViewModel : ObservableObject
{
    private static readonly SolidColorBrush BrushDownloading = new(Color.FromArgb(255, 14, 165, 233));
    private static readonly SolidColorBrush BrushMerging = new(Color.FromArgb(255, 168, 85, 247));
    private static readonly SolidColorBrush BrushCompleted = new(Color.FromArgb(255, 34, 197, 94));
    private static readonly SolidColorBrush BrushPaused = new(Color.FromArgb(255, 245, 158, 11));
    private static readonly SolidColorBrush BrushFailed = new(Color.FromArgb(255, 239, 68, 68));
    private static readonly SolidColorBrush BrushQueued = new(Color.FromArgb(255, 100, 116, 139));

    public string Id { get; }
    public DownloadItem Model { get; private set; }

    [ObservableProperty] public partial string FileName { get; set; } = string.Empty;
    [ObservableProperty] public partial string Url { get; set; } = string.Empty;
    [ObservableProperty] public partial string SaveDirectory { get; set; } = string.Empty;
    [ObservableProperty] public partial string Category { get; set; } = "General";
    [ObservableProperty] public partial DownloadKind Kind { get; set; }
    [ObservableProperty] public partial DownloadStatus Status { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }
    [ObservableProperty] public partial bool IsIndeterminate { get; set; }
    [ObservableProperty] public partial string SizeText { get; set; } = string.Empty;
    [ObservableProperty] public partial string SpeedText { get; set; } = "—";
    [ObservableProperty] public partial string EtaText { get; set; } = "—";
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusDetail { get; set; } = string.Empty;
    [ObservableProperty] public partial string ErrorMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string KindGlyph { get; set; } = "\uE896";
    [ObservableProperty] public partial string PrimaryActionGlyph { get; set; } = "\uE769";
    [ObservableProperty] public partial string PrimaryActionTooltip { get; set; } = "Pause";
    [ObservableProperty] public partial Visibility PrimaryActionVisibility { get; set; } = Visibility.Visible;
    [ObservableProperty] public partial Visibility OpenFileVisibility { get; set; } = Visibility.Collapsed;
    [ObservableProperty] public partial SolidColorBrush StatusBadgeBrush { get; set; } = BrushQueued;

    public List<DownloadSegment> Segments { get; private set; } = [];
    public long? TotalBytes { get; private set; }
    public long DownloadedBytes { get; private set; }
    public double SpeedBytesPerSec { get; private set; }

    public DownloadItemViewModel(DownloadItem item)
    {
        Id = item.Id;
        Model = item;
        UpdateFrom(item);
    }

    public void UpdateFrom(DownloadItem item)
    {
        Model = item;
        TotalBytes = item.TotalBytes;
        DownloadedBytes = item.DownloadedBytes;
        SpeedBytesPerSec = item.SpeedBytesPerSec;

        FileName = item.FileName;
        Url = item.Url;
        SaveDirectory = item.SaveDirectory;
        Category = item.Category;
        Kind = item.Kind;
        Status = item.Status;
        ProgressPercent = item.ProgressPercent;
        IsIndeterminate = item.Status is DownloadStatus.Probing or DownloadStatus.Merging
            || (item.Status == DownloadStatus.Downloading && item.TotalBytes is null or <= 0);

        SizeText = item.TotalBytes is > 0
            ? $"{FormatHelper.FormatBytes(item.DownloadedBytes)} / {FormatHelper.FormatBytes(item.TotalBytes)}"
            : (item.DownloadedBytes > 0 ? FormatHelper.FormatBytes(item.DownloadedBytes) : "—");

        SpeedText = item.Status == DownloadStatus.Downloading
            ? FormatHelper.FormatSpeed(item.SpeedBytesPerSec)
            : "—";

        EtaText = item.Status == DownloadStatus.Downloading
            ? FormatHelper.FormatEta(item.EtaSeconds)
            : "—";

        var pctText = item.ProgressPercent is > 0 and < 1.0
            ? $"{item.ProgressPercent:0.00}%"
            : $"{item.ProgressPercent:0.0}%";

        StatusText = item.Status switch
        {
            DownloadStatus.Queued => "Queued",
            DownloadStatus.Probing => "Connecting",
            DownloadStatus.Downloading => pctText,
            DownloadStatus.Merging => "Merging",
            DownloadStatus.Paused => $"Paused ({pctText})",
            DownloadStatus.Completed => "Completed",
            DownloadStatus.Failed => "Failed",
            DownloadStatus.Cancelled => "Cancelled",
            _ => item.Status.ToString()
        };

        StatusDetail = !string.IsNullOrWhiteSpace(item.ErrorMessage)
            ? item.ErrorMessage
            : (item.StatusDetail ?? item.Category);

        ErrorMessage = item.ErrorMessage ?? string.Empty;
        Segments = item.Segments.Select(s => s.Clone()).ToList();

        KindGlyph = item.Kind == DownloadKind.MediaYtDlp
            ? "\uE714"
            : item.Category switch
            {
                "Compressed" => "\uF012",
                "Music" => "\uE8D6",
                "Video" => "\uE714",
                "Programs" => "\uE74C",
                "Documents" => "\uE8A5",
                _ => "\uE896"
            };

        var isRunning = item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued or DownloadStatus.Merging;
        PrimaryActionVisibility = item.Status == DownloadStatus.Completed ? Visibility.Collapsed : Visibility.Visible;
        PrimaryActionGlyph = isRunning ? "\uE769" : "\uE768";
        PrimaryActionTooltip = isRunning ? "Pause" : "Resume";
        OpenFileVisibility = item.Status == DownloadStatus.Completed ? Visibility.Visible : Visibility.Collapsed;

        StatusBadgeBrush = item.Status switch
        {
            DownloadStatus.Downloading => BrushDownloading,
            DownloadStatus.Merging => BrushMerging,
            DownloadStatus.Completed => BrushCompleted,
            DownloadStatus.Paused => BrushPaused,
            DownloadStatus.Failed => BrushFailed,
            _ => BrushQueued
        };
    }
}
