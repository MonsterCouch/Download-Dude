using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DownloadDude.Core.Models;
using DownloadDude.Core.Utilities;

namespace DownloadDude.App.ViewModels;

public sealed partial class SniffedMediaViewModel : ObservableObject
{
    public SniffedMediaItem Model { get; }
    public string Title => string.IsNullOrWhiteSpace(Model.PageTitle) ? "Detected Media Stream" : Model.PageTitle!;
    public string Url => Model.Url;
    public string MimeBadge => string.IsNullOrWhiteSpace(Model.MimeType) ? "STREAM" : Model.MimeType!;
    public string DetectedTimeText => Model.DetectedAtUtc.ToLocalTime().ToString("h:mm:ss tt");

    public SniffedMediaViewModel(SniffedMediaItem model) => Model = model;
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly List<DownloadItemViewModel> _allItems = [];
    private readonly Dictionary<string, DownloadItemViewModel> _byId = new();

    public ObservableCollection<DownloadItemViewModel> FilteredItems { get; } = [];
    public ObservableCollection<SniffedMediaViewModel> SniffedStreams { get; } = [];
    public ObservableCollection<BatchPreviewItemViewModel> BatchPreviewItems { get; } = [];
    public ObservableCollection<GrabbedFileViewModel> GrabbedFiles { get; } = [];
    public ObservableCollection<QueueItemViewModel> Queues { get; } = [];
    public GrabberColumnWidths GrabberColumns { get; } = new();

    [ObservableProperty] public partial string SelectedNavTag { get; set; } = "All";
    [ObservableProperty] public partial string? SelectedQueueFilterId { get; set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = string.Empty;
    [ObservableProperty] public partial DownloadItemViewModel? SelectedItem { get; set; }
    [ObservableProperty] public partial string TotalSpeedText { get; set; } = "Idle";
    [ObservableProperty] public partial string SummaryStatusText { get; set; } = "Ready";
    [ObservableProperty] public partial int ActiveCount { get; set; }
    [ObservableProperty] public partial int SniffedCount { get; set; }

    public void LoadInitial(IEnumerable<DownloadItem> items)
    {
        _allItems.Clear();
        _byId.Clear();
        foreach (var item in items)
        {
            var vm = new DownloadItemViewModel(item);
            _allItems.Add(vm);
            _byId[item.Id] = vm;
        }
        RefreshFilter();
        RecalculateStats();
    }

    public DownloadItemViewModel AddOrUpdate(DownloadItem item)
    {
        if (_byId.TryGetValue(item.Id, out var existing))
        {
            var oldStatus = existing.Status;
            existing.UpdateFrom(item);
            if (oldStatus != item.Status)
                RefreshFilter();
            RecalculateStats();
            return existing;
        }

        var vm = new DownloadItemViewModel(item);
        _allItems.Insert(0, vm);
        _byId[item.Id] = vm;
        RefreshFilter();
        RecalculateStats();
        return vm;
    }

    public void Remove(string id)
    {
        if (!_byId.Remove(id, out var vm)) return;
        _allItems.Remove(vm);
        FilteredItems.Remove(vm);
        if (SelectedItem?.Id == id)
            SelectedItem = null;
        RecalculateStats();
    }

    public void AddSniffedStream(SniffedMediaItem item)
    {
        if (SniffedStreams.Any(s => string.Equals(s.Url, item.Url, StringComparison.OrdinalIgnoreCase)))
            return;

        SniffedStreams.Insert(0, new SniffedMediaViewModel(item));
        while (SniffedStreams.Count > 100)
            SniffedStreams.RemoveAt(SniffedStreams.Count - 1);
        SniffedCount = SniffedStreams.Count;
    }

    public void ClearSniffedStreams()
    {
        SniffedStreams.Clear();
        SniffedCount = 0;
    }

    partial void OnSelectedNavTagChanged(string value)
    {
        if (value != "QueueFilter")
            SelectedQueueFilterId = null;
        RefreshFilter();
    }

    partial void OnSelectedQueueFilterIdChanged(string? value) => RefreshFilter();
    partial void OnSearchQueryChanged(string value) => RefreshFilter();

    public void RefreshQueues(IEnumerable<DownloadQueue> queues)
    {
        Queues.Clear();
        foreach (var q in queues)
        {
            int waiting = _allItems.Count(i => i.Model.QueueId == q.Id && i.Status is DownloadStatus.Queued or DownloadStatus.Paused);
            int active = _allItems.Count(i => i.Model.QueueId == q.Id && i.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging);
            int completed = _allItems.Count(i => i.Model.QueueId == q.Id && i.Status == DownloadStatus.Completed);
            Queues.Add(new QueueItemViewModel(q, waiting, active, completed));
        }
    }

    public void RefreshFilter()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;
        var matches = _allItems.Where(vm => MatchesNav(vm, SelectedNavTag, SelectedQueueFilterId) && MatchesSearch(vm, query)).ToList();

        for (int i = FilteredItems.Count - 1; i >= 0; i--)
        {
            if (!matches.Contains(FilteredItems[i]))
                FilteredItems.RemoveAt(i);
        }

        for (int i = 0; i < matches.Count; i++)
        {
            var item = matches[i];
            var currentIndex = FilteredItems.IndexOf(item);
            if (currentIndex < 0)
                FilteredItems.Insert(i, item);
            else if (currentIndex != i)
                FilteredItems.Move(currentIndex, i);
        }
    }

    private static bool MatchesNav(DownloadItemViewModel vm, string tag, string? queueFilterId)
    {
        if (!string.IsNullOrWhiteSpace(queueFilterId))
            return string.Equals(vm.Model.QueueId, queueFilterId, StringComparison.OrdinalIgnoreCase);

        return tag switch
        {
            "All" => true,
            "Active" => vm.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued or DownloadStatus.Merging or DownloadStatus.Paused,
            "Completed" => vm.Status == DownloadStatus.Completed,
            "Video" or "Music" or "Compressed" or "Programs" or "Documents" or "General" =>
                vm.Category.Equals(tag, StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private static bool MatchesSearch(DownloadItemViewModel vm, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        return vm.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || vm.Url.Contains(query, StringComparison.OrdinalIgnoreCase)
            || vm.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RecalculateStats()
    {
        double speed = 0;
        int active = 0;
        int completed = 0;
        foreach (var vm in _allItems)
        {
            if (vm.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging)
            {
                active++;
                speed += vm.SpeedBytesPerSec;
            }
            else if (vm.Status == DownloadStatus.Completed)
            {
                completed++;
            }
        }

        ActiveCount = active;
        TotalSpeedText = speed > 0 ? FormatHelper.FormatSpeed(speed) : "Idle";
        SummaryStatusText = $"{_allItems.Count} total  •  {active} active  •  {completed} completed";
    }
}
