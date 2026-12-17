using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using DownloadDude.App.ViewModels;
using DownloadDude.Core.Engine;
using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;
using DownloadDude.Core.Utilities;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace DownloadDude.App;

public sealed partial class MainWindow : Window
{
    private readonly DownloadManagerService _manager;
    private readonly SiteGrabberEngine _grabberEngine = new();
    private NamedPipeIpcServer? _ipcServer;
    private AppWindow? _appWindow;
    private CancellationTokenSource? _grabberCts;
    private readonly List<GrabbedFileViewModel> _allGrabbedFiles = [];
    private readonly DispatcherQueueTimer _hoverTooltipTimer;
    private readonly DispatcherQueueTimer _uiFlushTimer;
    private readonly ConcurrentDictionary<string, DownloadItem> _pendingItemUpdates = new();
    private readonly ConcurrentQueue<GrabbedFileItem> _pendingGrabberFiles = new();
    private volatile SiteGrabberProgress? _latestGrabberProgress;
    private volatile bool _queuesUiDirty;
    private FrameworkElement? _hoveredRowElement;
    private object? _hoveredRowItem;
    private ToolTip? _activeHoverToolTip;
    private int _lastGrabberCheckIndex = -1;
    private int _lastBatchCheckIndex = -1;

    public MainViewModel ViewModel { get; } = new();

    public MainWindow(DownloadManagerService manager)
    {
        _manager = manager;
        InitializeComponent();

        ConfigureWindowChrome();
        LoadBrandingIcons();
        WireGrabberColumnResizers();

        _hoverTooltipTimer = DispatcherQueue.CreateTimer();
        _hoverTooltipTimer.Interval = TimeSpan.FromSeconds(1);
        _hoverTooltipTimer.IsRepeating = false;
        _hoverTooltipTimer.Tick += HoverTooltipTimer_Tick;

        // Single coalesced UI flush timer prevents DispatcherQueue starvation during
        // high-frequency progress updates or 2,000-file Site Grabber crawls.
        _uiFlushTimer = DispatcherQueue.CreateTimer();
        _uiFlushTimer.Interval = TimeSpan.FromMilliseconds(150);
        _uiFlushTimer.IsRepeating = true;
        _uiFlushTimer.Tick += UiFlushTimer_Tick;
        _uiFlushTimer.Start();

        _manager.ItemAdded += OnManagerItemAdded;
        _manager.ItemUpdated += OnManagerItemUpdated;
        _manager.ItemRemoved += OnManagerItemRemoved;
        _manager.QueuesChanged += OnQueuesChanged;
        _manager.QueueCompleted += OnQueueCompleted;

        Closed += OnWindowClosed;
        _ = InitializeAppAsync();
    }

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Resize(new SizeInt32(1240, 780));

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "downloaddude.ico");
        if (File.Exists(icoPath))
            _appWindow.SetIcon(icoPath);
    }

    private void LoadBrandingIcons()
    {
        var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "downloaddude-icon.png");
        if (File.Exists(pngPath))
        {
            var bmp = new BitmapImage(new Uri(pngPath));
            TitleBarIcon.Source = bmp;
            EmptyStateIcon.Source = bmp;
        }
    }

    private async Task InitializeAppAsync()
    {
        await _manager.InitializeAsync();
        DispatcherQueue.TryEnqueue(() =>
        {
            ViewModel.LoadInitial(_manager.GetAllDownloads());
            RefreshQueueSelectors();
            UpdateEmptyState();
            PopulateSettingsUi();
        });

        _ipcServer = new NamedPipeIpcServer(HandleIpcRequestAsync);
        _ipcServer.Start();
    }

    private async Task<IpcResponse> HandleIpcRequestAsync(IpcRequest req)
    {
        if (req.Action is not ("ping" or "sniffed_media"))
            AppLogger.Info("IPC", $"Received action={req.Action} url={req.Url} batchCount={req.BatchUrls?.Count ?? 0}");

        switch (req.Action.ToLowerInvariant())
        {
            case "ping":
                return new IpcResponse { Ok = true, Message = "DownloadDude is alive!" };

            case "focus":
                DispatcherQueue.TryEnqueue(BringWindowToFront);
                return new IpcResponse { Ok = true, Message = "Focused" };

            case "add_download":
                if (string.IsNullOrWhiteSpace(req.Url))
                    return new IpcResponse { Ok = false, Message = "Missing URL" };

                var added = await _manager.EnqueueAsync(new DownloadRequest
                {
                    Url = req.Url,
                    FileName = req.FileName,
                    Referrer = req.Referrer,
                    UserAgent = req.UserAgent,
                    CookiesNetscape = req.CookiesNetscape,
                    Headers = req.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Kind = DownloadKind.DirectHttp,
                    StartImmediately = true
                });

                DispatcherQueue.TryEnqueue(() =>
                {
                    ShowBanner("Download captured from Chrome", added.FileName, InfoBarSeverity.Success);
                });
                return new IpcResponse { Ok = true, DownloadId = added.Id, Message = "Queued" };

            case "add_media":
                if (string.IsNullOrWhiteSpace(req.Url))
                    return new IpcResponse { Ok = false, Message = "Missing URL" };

                DispatcherQueue.TryEnqueue(async () =>
                {
                    BringWindowToFront();
                    await ShowGrabMediaDialogAsync(req.Url, req.Headers, req.CookiesNetscape);
                });
                return new IpcResponse { Ok = true, Message = "Opened media picker" };

            case "batch_links":
                if (req.BatchUrls is null || req.BatchUrls.Count == 0)
                    return new IpcResponse { Ok = false, Message = "No links provided" };

                DispatcherQueue.TryEnqueue(() =>
                {
                    BringWindowToFront();
                    NavView.SelectedItem = NavBatchItem;
                    ViewModel.BatchPreviewItems.Clear();
                    foreach (var link in req.BatchUrls.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        ViewModel.BatchPreviewItems.Add(new BatchPreviewItemViewModel(
                            link,
                            referrer: req.Referrer,
                            headers: req.Headers));
                    }
                    UpdateBatchSummary();
                    ShowBanner("Page links imported from Chrome", $"Loaded {ViewModel.BatchPreviewItems.Count} links into Batch Jobs.", InfoBarSeverity.Success);
                });
                return new IpcResponse { Ok = true, Message = $"Loaded {req.BatchUrls.Count} links" };

            case "sniffed_media":
                if (string.IsNullOrWhiteSpace(req.Url))
                    return new IpcResponse { Ok = false, Message = "Missing URL" };

                var sniffed = new SniffedMediaItem
                {
                    Url = req.Url,
                    PageTitle = req.PageTitle,
                    Referrer = req.Referrer,
                    MimeType = req.MimeType,
                    CookiesNetscape = req.CookiesNetscape,
                    Headers = req.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };

                DispatcherQueue.TryEnqueue(() =>
                {
                    ViewModel.AddSniffedStream(sniffed);
                    SniffedNavItem.InfoBadge = new InfoBadge { Value = ViewModel.SniffedCount };
                });
                return new IpcResponse { Ok = true, Message = "Stream captured" };

            default:
                return new IpcResponse { Ok = false, Message = $"Unknown action: {req.Action}" };
        }
    }

    private void BringWindowToFront()
    {
        try
        {
            _appWindow?.Show();
            Activate();
        }
        catch { }
    }

    private void OnManagerItemAdded(DownloadItem item)
    {
        _pendingItemUpdates[item.Id] = item;
        _queuesUiDirty = true;
    }

    private void OnManagerItemUpdated(DownloadItem item)
    {
        _pendingItemUpdates[item.Id] = item;
        if (item.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Paused)
            _queuesUiDirty = true;
    }

    private void UiFlushTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        bool anyItemChanged = false;
        foreach (var key in _pendingItemUpdates.Keys.ToArray())
        {
            if (_pendingItemUpdates.TryRemove(key, out var snap))
            {
                var vm = ViewModel.AddOrUpdate(snap);
                if (ViewModel.SelectedItem?.Id == vm.Id)
                    RefreshInspector(vm);
                anyItemChanged = true;
            }
        }

        if (anyItemChanged)
            UpdateEmptyState();

        if (_queuesUiDirty)
        {
            _queuesUiDirty = false;
            RefreshQueueSelectors();
        }

        // Batch-drain Site Grabber discoveries so huge crawls stay 60fps
        int addedGrabber = 0;
        var filterQuery = GrabberFilterBox.Text;
        while (addedGrabber < 200 && _pendingGrabberFiles.TryDequeue(out var file))
        {
            var vm = new GrabbedFileViewModel(file, ViewModel.GrabberColumns);
            _allGrabbedFiles.Add(vm);
            if (MatchesGrabberFilter(vm, filterQuery))
                ViewModel.GrabbedFiles.Add(vm);
            addedGrabber++;
        }

        if (addedGrabber > 0)
            GrabberFoundSummary.Text = $"{_allGrabbedFiles.Count} file{(_allGrabbedFiles.Count == 1 ? "" : "s")} discovered";

        var prog = _latestGrabberProgress;
        if (prog is not null)
        {
            _latestGrabberProgress = null;
            GrabberStatusText.Text = $"Crawled {prog.PagesCrawled} pages ({prog.PagesQueued} queued)  •  {prog.FilesFound} files  •  {prog.CurrentPageUrl}";
        }
    }

    private void OnManagerItemRemoved(string id)
    {
        _pendingItemUpdates.TryRemove(id, out _);
        DispatcherQueue.TryEnqueue(() =>
        {
            ViewModel.Remove(id);
            _queuesUiDirty = true;
            if (ViewModel.SelectedItem is null)
                InspectorPanel.Visibility = Visibility.Collapsed;
            UpdateEmptyState();
        });
    }

    private void OnQueuesChanged() => _queuesUiDirty = true;

    private void OnQueueCompleted(DownloadQueue queue)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ShowBanner($"Queue Completed: {queue.Name}", "All queued downloads have finished.", InfoBarSeverity.Success);
            if (queue.OnComplete == QueueCompletionAction.OpenFolder && Directory.Exists(_manager.Settings.DefaultDownloadDirectory))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", _manager.Settings.DefaultDownloadDirectory) { UseShellExecute = true });
            }
        });
    }

    private void RefreshQueueSelectors()
    {
        var queues = _manager.GetAllQueues();
        ViewModel.RefreshQueues(queues);

        var prevBatchId = (BatchQueueCombo.SelectedItem as DownloadQueue)?.Id;
        BatchQueueCombo.ItemsSource = queues;
        BatchQueueCombo.SelectedItem = queues.FirstOrDefault(q => q.Id == prevBatchId)
            ?? queues.FirstOrDefault(q => q.Id == "batch")
            ?? queues.FirstOrDefault();

        var prevGrabberId = (GrabberQueueCombo.SelectedItem as DownloadQueue)?.Id;
        GrabberQueueCombo.ItemsSource = queues;
        GrabberQueueCombo.SelectedItem = queues.FirstOrDefault(q => q.Id == prevGrabberId)
            ?? queues.FirstOrDefault(q => q.Id == "batch")
            ?? queues.FirstOrDefault();
    }

    private void UpdateEmptyState()
    {
        EmptyStatePanel.Visibility = ViewModel.FilteredItems.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void HideAllPanels()
    {
        DismissHoverTooltip();
        DownloadsPanel.Visibility = Visibility.Collapsed;
        BatchPanel.Visibility = Visibility.Collapsed;
        GrabberPanel.Visibility = Visibility.Collapsed;
        QueuesPanel.Visibility = Visibility.Collapsed;
        CapturedPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        HideAllPanels();

        if (args.IsSettingsSelected)
        {
            SettingsPanel.Visibility = Visibility.Visible;
            PopulateSettingsUi();
            return;
        }

        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            switch (tag)
            {
                case "Batch":
                    BatchPanel.Visibility = Visibility.Visible;
                    RefreshQueueSelectors();
                    return;
                case "Grabber":
                    GrabberPanel.Visibility = Visibility.Visible;
                    RefreshQueueSelectors();
                    return;
                case "Queues":
                    QueuesPanel.Visibility = Visibility.Visible;
                    RefreshQueueSelectors();
                    return;
                case "Captured":
                    CapturedPanel.Visibility = Visibility.Visible;
                    return;
                default:
                    DownloadsPanel.Visibility = Visibility.Visible;
                    ViewModel.SelectedNavTag = tag;
                    UpdateEmptyState();
                    return;
            }
        }
    }

    private void OpenBatchNav_Click(object sender, RoutedEventArgs e) => NavView.SelectedItem = NavBatchItem;
    private void OpenGrabberNav_Click(object sender, RoutedEventArgs e) => NavView.SelectedItem = NavGrabberItem;

    private void DownloadsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selectedItems = DownloadsList.SelectedItems.OfType<DownloadItemViewModel>().ToList();

        if (selectedItems.Count > 0)
        {
            DownloadsSelectionBar.Visibility = Visibility.Visible;
            DownloadsSelectionCountText.Text = $"{selectedItems.Count} selected";
        }
        else
        {
            DownloadsSelectionBar.Visibility = Visibility.Collapsed;
        }

        if (selectedItems.Count == 1)
        {
            var vm = selectedItems[0];
            ViewModel.SelectedItem = vm;
            RefreshInspector(vm);
            InspectorPanel.Visibility = Visibility.Visible;
        }
        else if (selectedItems.Count > 1)
        {
            var primary = selectedItems[^1];
            ViewModel.SelectedItem = primary;
            RefreshInspector(primary);
            InspectorPanel.Visibility = Visibility.Visible;
        }
        else
        {
            ViewModel.SelectedItem = null;
            InspectorPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void DownloadsList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.A && IsCtrlPressed())
        {
            DownloadsList.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete && DownloadsList.SelectedItems.Count > 0)
        {
            e.Handled = true;
            await DeleteSelectedDownloadsAsync();
        }
    }

    private async void SelectedResume_Click(object sender, RoutedEventArgs e)
    {
        var items = DownloadsList.SelectedItems.OfType<DownloadItemViewModel>().ToList();
        foreach (var vm in items)
            await _manager.ResumeAsync(vm.Id);
    }

    private async void SelectedPause_Click(object sender, RoutedEventArgs e)
    {
        var items = DownloadsList.SelectedItems.OfType<DownloadItemViewModel>().ToList();
        foreach (var vm in items)
            await _manager.PauseAsync(vm.Id);
    }

    private void MoveToQueueFlyout_Opening(object sender, object e)
    {
        MoveToQueueFlyout.Items.Clear();
        foreach (var queue in _manager.GetAllQueues())
        {
            var mi = new MenuFlyoutItem { Text = queue.Name, Tag = queue.Id };
            mi.Click += async (s, _) =>
            {
                if (s is not MenuFlyoutItem { Tag: string qId }) return;
                var selected = DownloadsList.SelectedItems.OfType<DownloadItemViewModel>().ToList();
                foreach (var vm in selected)
                    await _manager.MoveToQueueAsync(vm.Id, qId);
                ShowBanner("Moved to Queue", $"Moved {selected.Count} download(s) to '{queue.Name}'.", InfoBarSeverity.Success);
            };
            MoveToQueueFlyout.Items.Add(mi);
        }
    }

    private async void SelectedDelete_Click(object sender, RoutedEventArgs e) => await DeleteSelectedDownloadsAsync();

    private void SelectedClear_Click(object sender, RoutedEventArgs e) => DownloadsList.SelectedItems.Clear();

    private async Task DeleteSelectedDownloadsAsync()
    {
        var selected = DownloadsList.SelectedItems.OfType<DownloadItemViewModel>().ToList();
        if (selected.Count == 0) return;

        var deleteFileCheck = new CheckBox { Content = "Also delete downloaded files from disk", IsChecked = false };
        var summary = selected.Count == 1
            ? selected[0].FileName
            : $"{selected.Count} selected downloads";

        var dialog = new ContentDialog
        {
            Title = $"Remove {selected.Count} Download{(selected.Count == 1 ? "" : "s")}?",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = summary, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    deleteFileCheck
                }
            },
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            bool deleteDisk = deleteFileCheck.IsChecked == true;
            foreach (var vm in selected)
                await _manager.RemoveAsync(vm.Id, deleteFileOnDisk: deleteDisk);
        }
    }

    private void RefreshInspector(DownloadItemViewModel vm)
    {
        InspectorTitle.Text = vm.FileName;
        var segCount = vm.Segments.Count;
        var activeSegs = vm.Segments.Count(s => s.State == SegmentState.Active);
        var qName = _manager.GetQueue(vm.Model.QueueId)?.Name ?? "Main Queue";
        InspectorSegSummary.Text = vm.Kind == DownloadKind.MediaYtDlp
            ? $"yt-dlp + FFmpeg  •  {qName}  •  {vm.SizeText}"
            : $"{segCount} segment{(segCount == 1 ? "" : "s")} ({activeSegs} active)  •  {qName}  •  Range: {(vm.Model.SupportsRange ? "Yes" : "No")}";
        InspectorUrlText.Text = $"URL: {vm.Url}";
        InspectorPathText.Text = $"Saved to: {vm.Model.FullPath}";
        InspectorSegmentBar.UpdateSegments(vm.Segments, vm.TotalBytes, vm.Status);
    }

    // === TOP TOOLBAR ACTIONS ===

    private async void AddUrl_Click(object sender, RoutedEventArgs e)
    {
        var clipUrl = await TryGetClipboardUrlAsync();
        var queues = _manager.GetAllQueues();

        var urlBox = new TextBox { Header = "Direct File URL", PlaceholderText = "https://example.com/file.zip", Text = clipUrl ?? string.Empty };
        var nameBox = new TextBox { Header = "File Name (optional — auto-detected if blank)", PlaceholderText = "Leave blank to auto-detect" };
        var dirBox = new TextBox { Header = "Save Folder (optional)", PlaceholderText = _manager.Settings.DefaultDownloadDirectory };
        var queueBox = new ComboBox { Header = "Queue", ItemsSource = queues, DisplayMemberPath = "Name", SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var connBox = new NumberBox { Header = "Parallel Connections", Value = _manager.Settings.MaxConnectionsPerDownload, Minimum = 1, Maximum = 32, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };

        var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
        panel.Children.Add(urlBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(dirBox);
        panel.Children.Add(queueBox);
        panel.Children.Add(connBox);

        var dialog = new ContentDialog
        {
            Title = "Add Direct Download",
            Content = panel,
            PrimaryButtonText = "Download Now",
            SecondaryButtonText = "Add Paused",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
            return;

        var url = urlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            ShowBanner("Invalid URL", "Please enter a valid http:// or https:// URL.", InfoBarSeverity.Error);
            return;
        }

        await _manager.EnqueueAsync(new DownloadRequest
        {
            Url = url,
            FileName = string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim(),
            SaveDirectory = string.IsNullOrWhiteSpace(dirBox.Text) ? null : dirBox.Text.Trim(),
            QueueId = (queueBox.SelectedItem as DownloadQueue)?.Id,
            MaxConnections = (int)Math.Clamp(connBox.Value, 1, 32),
            Kind = DownloadKind.DirectHttp,
            StartImmediately = result == ContentDialogResult.Primary
        });
    }

    private async void GrabMedia_Click(object sender, RoutedEventArgs e)
    {
        var clipUrl = await TryGetClipboardUrlAsync();
        await ShowGrabMediaDialogAsync(clipUrl);
    }

    private async Task ShowGrabMediaDialogAsync(
        string? initialUrl = null,
        Dictionary<string, string>? headers = null,
        string? cookiesNetscape = null)
    {
        var urlBox = new TextBox
        {
            Header = "Video / Media Page URL (YouTube, Vimeo, HLS, DASH, etc.)",
            PlaceholderText = "https://www.youtube.com/watch?v=...",
            Text = initialUrl ?? string.Empty
        };

        var probeBtn = new Button { Content = "Fetch Formats", Margin = new Thickness(0, 4, 0, 0) };
        var statusText = new TextBlock
        {
            Text = "Enter a URL and click 'Fetch Formats' to inspect qualities, or click 'Download' directly for Best Quality.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        var formatCombo = new ComboBox
        {
            Header = "Quality / Format",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(MediaFormat.DisplayLabel)
        };
        formatCombo.ItemsSource = new List<MediaFormat>
        {
            new() { FormatId = "bestvideo+bestaudio/best", DisplayLabel = "★ Best Quality (Auto Video + Audio → MP4)" },
            new() { FormatId = "bestvideo[height<=1080]+bestaudio/best[height<=1080]/best", DisplayLabel = "★ 1080p MP4 (Best ≤1080p)" },
            new() { FormatId = "bestvideo[height<=720]+bestaudio/best[height<=720]/best", DisplayLabel = "★ 720p MP4 (Best ≤720p)" },
            new() { FormatId = "audio_mp3", DisplayLabel = "♪ Audio Only (MP3 Best Quality)" },
            new() { FormatId = "audio_m4a", DisplayLabel = "♪ Audio Only (M4A Native)" }
        };
        formatCombo.SelectedIndex = 0;

        string? probedTitle = null;

        async Task RunProbeAsync()
        {
            var u = urlBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(u)) return;
            probeBtn.IsEnabled = false;
            statusText.Text = "Probing with yt-dlp...";
            try
            {
                var info = await _manager.MediaService.ProbeAsync(u, headers, cookiesNetscape);
                probedTitle = info.Title;
                var dur = info.DurationSeconds.HasValue
                    ? TimeSpan.FromSeconds(info.DurationSeconds.Value).ToString(@"hh\:mm\:ss")
                    : "Unknown duration";
                statusText.Text = $"{info.Title}  •  {info.Uploader ?? info.Extractor ?? "Media"}  ({dur})";
                formatCombo.ItemsSource = info.Formats;
                formatCombo.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                statusText.Text = $"Probe error: {ex.Message}";
            }
            finally
            {
                probeBtn.IsEnabled = true;
            }
        }

        probeBtn.Click += async (_, _) => await RunProbeAsync();

        var panel = new StackPanel { Spacing = 10, MinWidth = 480 };
        panel.Children.Add(urlBox);
        panel.Children.Add(probeBtn);
        panel.Children.Add(statusText);
        panel.Children.Add(formatCombo);

        var dialog = new ContentDialog
        {
            Title = "Grab Video / Audio (yt-dlp + FFmpeg)",
            Content = panel,
            PrimaryButtonText = "Download",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        if (!string.IsNullOrWhiteSpace(initialUrl) && headers is not null)
            dialog.Opened += async (_, _) => await RunProbeAsync();

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return;

        var finalUrl = urlBox.Text.Trim();
        if (!Uri.TryCreate(finalUrl, UriKind.Absolute, out _))
        {
            ShowBanner("Invalid URL", "Please enter a valid video/media URL.", InfoBarSeverity.Error);
            return;
        }

        var selectedFmt = formatCombo.SelectedItem as MediaFormat;
        var ext = selectedFmt?.Extension is { Length: > 0 } e ? e : "mp4";
        var fileName = !string.IsNullOrWhiteSpace(probedTitle)
            ? $"{probedTitle}.{ext}"
            : $"media_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}";

        await _manager.EnqueueAsync(new DownloadRequest
        {
            Url = finalUrl,
            FileName = fileName,
            Kind = DownloadKind.MediaYtDlp,
            YtDlpFormatId = selectedFmt?.FormatId ?? "bestvideo+bestaudio/best",
            Headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            CookiesNetscape = cookiesNetscape,
            StartImmediately = true
        });
    }

    private void ExportEf2_Click(object sender, RoutedEventArgs e)
    {
        var items = ViewModel.FilteredItems.Select(vm => vm.Model).ToList();
        if (items.Count == 0)
        {
            ShowBanner("Nothing to export", "There are no downloads in the current view.", InfoBarSeverity.Informational);
            return;
        }
        var ef2 = BatchUrlExpander.ExportToEf2(items);
        var pkg = new DataPackage();
        pkg.SetText(ef2);
        Clipboard.SetContent(pkg);
        ShowBanner("Exported IDM .EF2", $"Copied {items.Count} download entries (.ef2 format) to clipboard.", InfoBarSeverity.Success);
    }

    private async void PauseAll_Click(object sender, RoutedEventArgs e) => await _manager.PauseAllAsync();
    private async void ResumeAll_Click(object sender, RoutedEventArgs e) => await _manager.ResumeAllAsync();
    private async void ClearCompleted_Click(object sender, RoutedEventArgs e) => await _manager.ClearCompletedAsync();

    private async void SpeedLimitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedLimitCombo.SelectedItem is ComboBoxItem cbi && long.TryParse(cbi.Tag?.ToString(), out var limit))
        {
            if (_manager.Settings.GlobalSpeedLimitBytesPerSec != limit)
            {
                _manager.Settings.GlobalSpeedLimitBytesPerSec = limit;
                await _manager.UpdateSettingsAsync(_manager.Settings);
            }
        }
    }

    // === BATCH JOBS VIEW ACTIONS ===

    private void BatchModeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool isWildcard = ReferenceEquals(sender, BatchModeWildcardBtn);
        BatchModeWildcardBtn.IsChecked = isWildcard;
        BatchModeListBtn.IsChecked = !isWildcard;
        BatchWildcardControls.Visibility = isWildcard ? Visibility.Visible : Visibility.Collapsed;
        BatchListControls.Visibility = isWildcard ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BatchWildcardKind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (BatchNumberInputs is null || BatchLetterInputs is null) return;
        bool isNumbers = BatchWildcardKindCombo.SelectedIndex == 0;
        BatchNumberInputs.Visibility = isNumbers ? Visibility.Visible : Visibility.Collapsed;
        BatchLetterInputs.Visibility = isNumbers ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BatchGeneratePreview_Click(object sender, RoutedEventArgs e)
    {
        var pattern = BatchPatternBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            ShowBanner("Missing Pattern", "Enter a URL pattern with * or [001-050].", InfoBarSeverity.Warning);
            return;
        }

        var options = new BatchPatternOptions
        {
            PatternUrl = pattern,
            Mode = BatchWildcardKindCombo.SelectedIndex == 0 ? BatchWildcardMode.Numbers : BatchWildcardMode.Letters,
            NumberFrom = double.IsNaN(BatchNumFromBox.Value) ? 1 : (int)BatchNumFromBox.Value,
            NumberTo = double.IsNaN(BatchNumToBox.Value) ? 10 : (int)BatchNumToBox.Value,
            NumberStep = double.IsNaN(BatchNumStepBox.Value) ? 1 : Math.Max(1, (int)BatchNumStepBox.Value),
            ZeroPadWidth = double.IsNaN(BatchNumPadBox.Value) ? 1 : (int)BatchNumPadBox.Value,
            LetterFrom = string.IsNullOrEmpty(BatchCharFromBox.Text) ? 'a' : BatchCharFromBox.Text[0],
            LetterTo = string.IsNullOrEmpty(BatchCharToBox.Text) ? 'z' : BatchCharToBox.Text[0]
        };

        var expanded = BatchUrlExpander.ExpandPattern(options);
        ViewModel.BatchPreviewItems.Clear();
        foreach (var url in expanded)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out _))
                ViewModel.BatchPreviewItems.Add(new BatchPreviewItemViewModel(url));
        }

        UpdateBatchSummary();
    }

    private void BatchParseList_Click(object sender, RoutedEventArgs e)
    {
        var entries = BatchUrlExpander.ParseUrlListOrEf2(BatchListTextBox.Text);
        ViewModel.BatchPreviewItems.Clear();
        foreach (var entry in entries)
        {
            ViewModel.BatchPreviewItems.Add(new BatchPreviewItemViewModel(
                entry.Url, entry.SuggestedFileName, entry.Referrer, entry.Headers));
        }
        UpdateBatchSummary();
    }

    private async void BatchPasteClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(StandardDataFormats.Text))
            {
                BatchListTextBox.Text = await view.GetTextAsync();
                BatchParseList_Click(sender, e);
            }
        }
        catch { }
    }

    private async void BatchLoadFile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".txt");
        picker.FileTypeFilter.Add(".ef2");
        picker.FileTypeFilter.Add("*");

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        BatchListTextBox.Text = await File.ReadAllTextAsync(file.Path);
        BatchParseList_Click(sender, e);
    }

    private void BatchSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in ViewModel.BatchPreviewItems) item.IsSelected = true;
        UpdateBatchSummary();
    }

    private void BatchDeselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in ViewModel.BatchPreviewItems) item.IsSelected = false;
        UpdateBatchSummary();
    }

    private void BatchClearPreview_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.BatchPreviewItems.Clear();
        _lastBatchCheckIndex = -1;
        UpdateBatchSummary();
    }

    private void BatchPreviewList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int count = BatchPreviewList.SelectedItems.Count;
        var vis = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchCheckHighlightedBtn.Visibility = vis;
        BatchUncheckHighlightedBtn.Visibility = vis;
        if (count > 0)
        {
            BatchCheckHighlightedBtn.Content = $"Check ({count})";
            BatchUncheckHighlightedBtn.Content = $"Uncheck ({count})";
        }
    }

    private void BatchPreviewList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.A && IsCtrlPressed())
        {
            BatchPreviewList.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Space && BatchPreviewList.SelectedItems.Count > 0)
        {
            var items = BatchPreviewList.SelectedItems.OfType<BatchPreviewItemViewModel>().ToList();
            bool targetState = items.Any(i => !i.IsSelected);
            foreach (var item in items) item.IsSelected = targetState;
            UpdateBatchSummary();
            e.Handled = true;
        }
    }

    private void BatchCheckHighlighted_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in BatchPreviewList.SelectedItems.OfType<BatchPreviewItemViewModel>())
            item.IsSelected = true;
        UpdateBatchSummary();
    }

    private void BatchUncheckHighlighted_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in BatchPreviewList.SelectedItems.OfType<BatchPreviewItemViewModel>())
            item.IsSelected = false;
        UpdateBatchSummary();
    }

    private void BatchItemCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: BatchPreviewItemViewModel vm }) return;
        int idx = ViewModel.BatchPreviewItems.IndexOf(vm);
        if (idx < 0) return;

        if (IsShiftPressed() && _lastBatchCheckIndex >= 0 && _lastBatchCheckIndex < ViewModel.BatchPreviewItems.Count)
        {
            bool target = vm.IsSelected;
            int start = Math.Min(_lastBatchCheckIndex, idx);
            int end = Math.Max(_lastBatchCheckIndex, idx);
            for (int i = start; i <= end; i++)
                ViewModel.BatchPreviewItems[i].IsSelected = target;
        }

        _lastBatchCheckIndex = idx;
        UpdateBatchSummary();
    }

    private void UpdateBatchSummary()
    {
        int total = ViewModel.BatchPreviewItems.Count;
        int selected = ViewModel.BatchPreviewItems.Count(i => i.IsSelected);
        BatchPreviewSummary.Text = $"{selected} of {total} URL{(total == 1 ? "" : "s")} ready for batch download";
    }

    private async void BatchAddPaused_Click(object sender, RoutedEventArgs e) => await CommitBatchAsync(startNow: false);
    private async void BatchStartNow_Click(object sender, RoutedEventArgs e) => await CommitBatchAsync(startNow: true);

    private async Task CommitBatchAsync(bool startNow)
    {
        var selected = ViewModel.BatchPreviewItems.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            ShowBanner("No URLs selected", "Generate or parse URLs first and check the ones you want.", InfoBarSeverity.Warning);
            return;
        }

        var saveDir = string.IsNullOrWhiteSpace(BatchSaveDirBox.Text) ? null : BatchSaveDirBox.Text.Trim();
        var queueId = (BatchQueueCombo.SelectedItem as DownloadQueue)?.Id ?? "batch";
        var authHeader = BuildBasicAuthHeader(BatchAuthUserBox.Text, BatchAuthPassBox.Password);

        var requests = selected.Select(s =>
        {
            var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (s.Headers is not null)
            {
                foreach (var (k, v) in s.Headers) hdrs[k] = v;
            }
            if (authHeader is not null) hdrs["Authorization"] = authHeader;

            return new DownloadRequest
            {
                Url = s.Url,
                FileName = s.FileName,
                SaveDirectory = saveDir,
                Referrer = s.Referrer,
                Headers = hdrs,
                QueueId = queueId,
                Kind = DownloadKind.DirectHttp,
                StartImmediately = startNow
            };
        });

        var added = await _manager.EnqueueBatchAsync(requests);
        ShowBanner(
            startNow ? "Batch Started" : "Batch Queued",
            $"Added {added.Count} files to {(BatchQueueCombo.SelectedItem as DownloadQueue)?.Name ?? "Queue"}.",
            InfoBarSeverity.Success);
        NavView.SelectedItem = NavAllItem;
    }

    // === SITE GRABBER VIEW ACTIONS ===

    private void WireGrabberColumnResizers()
    {
        GrabberTypeGrip.ResizeDelta += delta => ViewModel.GrabberColumns.AdjustType(delta);
        GrabberTypeGrip.AutoFitRequested += () =>
        {
            int maxChars = _allGrabbedFiles.Count > 0 ? _allGrabbedFiles.Max(f => f.ExtensionBadge.Length) : 4;
            ViewModel.GrabberColumns.TypeWidth = Math.Clamp(maxChars * 9 + 24, 54, 140);
        };

        GrabberFileNameGrip.ResizeDelta += delta => ViewModel.GrabberColumns.AdjustFileName(delta);
        GrabberFileNameGrip.AutoFitRequested += () =>
        {
            int maxChars = _allGrabbedFiles.Count > 0 ? _allGrabbedFiles.Max(f => f.FileName.Length) : 28;
            ViewModel.GrabberColumns.FileNameWidth = Math.Clamp(maxChars * 7.6 + 24, 160, 820);
        };

        GrabberPathGrip.ResizeDelta += delta => ViewModel.GrabberColumns.AdjustPath(delta);
        GrabberPathGrip.AutoFitRequested += () =>
        {
            int maxChars = _allGrabbedFiles.Count > 0 ? _allGrabbedFiles.Max(f => f.RelativePath.Length) : 20;
            ViewModel.GrabberColumns.PathWidth = Math.Clamp(maxChars * 6.8 + 20, 120, 560);
        };
    }

    private void FileRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        DismissHoverTooltip();
        if (sender is FrameworkElement fe && fe.Tag is not null)
        {
            _hoveredRowElement = fe;
            _hoveredRowItem = fe.Tag;
            _hoverTooltipTimer.Start();
        }
    }

    private void FileRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        DismissHoverTooltip();
    }

    private void HoverTooltipTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_hoveredRowElement is null || _hoveredRowItem is null || !_hoveredRowElement.IsLoaded)
            return;

        string title;
        string? subtitle;
        string url;

        switch (_hoveredRowItem)
        {
            case GrabbedFileViewModel g:
                title = g.FileName;
                subtitle = $"Folder: {g.RelativePath}";
                url = g.Url;
                break;
            case BatchPreviewItemViewModel b:
                title = b.FileName;
                subtitle = null;
                url = b.Url;
                break;
            case DownloadItemViewModel d:
                title = d.FileName;
                subtitle = $"Saved to: {d.Model.FullPath}";
                url = d.Url;
                break;
            default:
                return;
        }

        var content = new StackPanel { Spacing = 4, MaxWidth = 540 };
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            content.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11,
                Opacity = 0.8,
                TextWrapping = TextWrapping.Wrap
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = url,
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });

        _activeHoverToolTip = new ToolTip
        {
            Content = content,
            Placement = PlacementMode.Mouse,
            PlacementTarget = _hoveredRowElement
        };
        ToolTipService.SetToolTip(_hoveredRowElement, _activeHoverToolTip);
        _activeHoverToolTip.IsOpen = true;
    }

    private void DismissHoverTooltip()
    {
        _hoverTooltipTimer.Stop();
        if (_activeHoverToolTip is not null)
        {
            _activeHoverToolTip.IsOpen = false;
            _activeHoverToolTip = null;
        }
        if (_hoveredRowElement is not null)
        {
            ToolTipService.SetToolTip(_hoveredRowElement, null);
            _hoveredRowElement = null;
        }
        _hoveredRowItem = null;
    }

    private void GrabberList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int count = GrabberList.SelectedItems.Count;
        var vis = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        GrabberCheckHighlightedBtn.Visibility = vis;
        GrabberUncheckHighlightedBtn.Visibility = vis;
        if (count > 0)
        {
            GrabberCheckHighlightedBtn.Content = $"Check ({count})";
            GrabberUncheckHighlightedBtn.Content = $"Uncheck ({count})";
        }
    }

    private void GrabberList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.A && IsCtrlPressed())
        {
            GrabberList.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Space && GrabberList.SelectedItems.Count > 0)
        {
            var items = GrabberList.SelectedItems.OfType<GrabbedFileViewModel>().ToList();
            bool targetState = items.Any(i => !i.IsSelected);
            foreach (var item in items) item.IsSelected = targetState;
            e.Handled = true;
        }
    }

    private void GrabberCheckHighlighted_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in GrabberList.SelectedItems.OfType<GrabbedFileViewModel>())
            item.IsSelected = true;
    }

    private void GrabberUncheckHighlighted_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in GrabberList.SelectedItems.OfType<GrabbedFileViewModel>())
            item.IsSelected = false;
    }

    private void GrabberItemCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: GrabbedFileViewModel vm }) return;
        int idx = ViewModel.GrabbedFiles.IndexOf(vm);
        if (idx < 0) return;

        if (IsShiftPressed() && _lastGrabberCheckIndex >= 0 && _lastGrabberCheckIndex < ViewModel.GrabbedFiles.Count)
        {
            bool target = vm.IsSelected;
            int start = Math.Min(_lastGrabberCheckIndex, idx);
            int end = Math.Max(_lastGrabberCheckIndex, idx);
            for (int i = start; i <= end; i++)
                ViewModel.GrabbedFiles[i].IsSelected = target;
        }

        _lastGrabberCheckIndex = idx;
    }

    private static bool IsShiftPressed() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

    private static bool IsCtrlPressed() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

    private void GrabberTemplate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (GrabberCustomExtBox is null) return;
        var tag = (GrabberTemplateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        GrabberCustomExtBox.IsEnabled = tag == "Custom";
    }

    private async void GrabberStart_Click(object sender, RoutedEventArgs e)
    {
        var startUrl = GrabberUrlBox.Text.Trim();
        if (!Uri.TryCreate(startUrl, UriKind.Absolute, out _))
        {
            ShowBanner("Invalid Start URL", "Enter a valid http:// or https:// webpage URL to crawl.", InfoBarSeverity.Error);
            return;
        }

        _grabberCts?.Cancel();
        _grabberCts = new CancellationTokenSource();

        _allGrabbedFiles.Clear();
        ViewModel.GrabbedFiles.Clear();
        _lastGrabberCheckIndex = -1;
        GrabberFoundSummary.Text = "0 files discovered";
        GrabberStartBtn.IsEnabled = false;
        GrabberStopBtn.IsEnabled = true;
        GrabberProgressBar.IsIndeterminate = true;
        GrabberStatusText.Text = $"Crawling {startUrl}...";

        var templateTag = (GrabberTemplateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "AllFiles";
        var template = Enum.TryParse<GrabberTemplate>(templateTag, out var parsed) ? parsed : GrabberTemplate.AllFiles;

        var options = new SiteGrabberOptions
        {
            StartUrl = startUrl,
            Template = template,
            CustomExtensions = GrabberCustomExtBox.Text ?? string.Empty,
            MaxDepth = double.IsNaN(GrabberDepthBox.Value) ? 1 : (int)GrabberDepthBox.Value,
            MaxPagesToCrawl = double.IsNaN(GrabberMaxPagesBox.Value) ? 50 : (int)GrabberMaxPagesBox.Value,
            SameDomainOnly = GrabberSameDomainCheck.IsChecked == true,
            IncludeExternalAssets = GrabberExternalAssetsCheck.IsChecked == true,
            PreserveFolderStructure = GrabberPreserveStructureCheck.IsChecked == true,
            IncludeUrlContains = GrabberIncludeBox.Text ?? string.Empty,
            ExcludeUrlContains = GrabberExcludeBox.Text ?? string.Empty
        };

        try
        {
            while (_pendingGrabberFiles.TryDequeue(out _)) { }
            _latestGrabberProgress = null;

            await _grabberEngine.CrawlAsync(
                options,
                onFileFound: file => _pendingGrabberFiles.Enqueue(file),
                onProgress: prog => _latestGrabberProgress = prog,
                _grabberCts.Token);

            // Flush any remaining queued items immediately on completion
            UiFlushTimer_Tick(_uiFlushTimer, new object());
            GrabberStatusText.Text = $"Crawl finished: {_allGrabbedFiles.Count} files discovered.";
        }
        catch (OperationCanceledException)
        {
            GrabberStatusText.Text = $"Crawl stopped: {_allGrabbedFiles.Count} files discovered so far.";
        }
        catch (Exception ex)
        {
            GrabberStatusText.Text = $"Crawl error: {ex.Message}";
            ShowBanner("Site Grabber Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            GrabberStartBtn.IsEnabled = true;
            GrabberStopBtn.IsEnabled = false;
            GrabberProgressBar.IsIndeterminate = false;
            GrabberProgressBar.Value = 100;
        }
    }

    private void GrabberStop_Click(object sender, RoutedEventArgs e)
    {
        _grabberCts?.Cancel();
    }

    private void GrabberFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _lastGrabberCheckIndex = -1;
        var query = GrabberFilterBox.Text;
        ViewModel.GrabbedFiles.Clear();
        foreach (var f in _allGrabbedFiles.Where(f => MatchesGrabberFilter(f, query)))
            ViewModel.GrabbedFiles.Add(f);
    }

    private static bool MatchesGrabberFilter(GrabbedFileViewModel vm, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var q = query.Trim();
        return vm.FileName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || vm.Url.Contains(q, StringComparison.OrdinalIgnoreCase)
            || vm.ExtensionBadge.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void GrabberSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in ViewModel.GrabbedFiles) f.IsSelected = true;
    }

    private void GrabberDeselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in ViewModel.GrabbedFiles) f.IsSelected = false;
    }

    private async void GrabberAddPaused_Click(object sender, RoutedEventArgs e) => await CommitGrabberAsync(startNow: false);
    private async void GrabberDownloadNow_Click(object sender, RoutedEventArgs e) => await CommitGrabberAsync(startNow: true);

    private async Task CommitGrabberAsync(bool startNow)
    {
        var selected = ViewModel.GrabbedFiles.Where(f => f.IsSelected).ToList();
        if (selected.Count == 0)
        {
            ShowBanner("No files selected", "Crawl a website and check the files you want to download.", InfoBarSeverity.Warning);
            return;
        }

        var rootDir = string.IsNullOrWhiteSpace(GrabberSaveDirBox.Text)
            ? Path.Combine(_manager.Settings.DefaultDownloadDirectory, "SiteGrabber")
            : GrabberSaveDirBox.Text.Trim();

        bool mirrorStructure = GrabberPreserveStructureCheck.IsChecked == true;
        var queueId = (GrabberQueueCombo.SelectedItem as DownloadQueue)?.Id ?? "batch";

        var requests = selected.Select(f =>
        {
            var destDir = mirrorStructure
                ? Path.Combine(rootDir, f.Model.RelativeSubdirectory)
                : rootDir;

            return new DownloadRequest
            {
                Url = f.Url,
                FileName = f.FileName,
                SaveDirectory = destDir,
                Referrer = f.Model.SourcePageUrl,
                QueueId = queueId,
                Kind = f.Model.Extension is ".m3u8" or ".mpd" ? DownloadKind.MediaYtDlp : DownloadKind.DirectHttp,
                StartImmediately = startNow
            };
        });

        var added = await _manager.EnqueueBatchAsync(requests);
        ShowBanner(
            startNow ? "Site Grabber Downloading" : "Site Grabber Queued",
            $"Sent {added.Count} discovered files to {(GrabberQueueCombo.SelectedItem as DownloadQueue)?.Name ?? "Queue"}.",
            InfoBarSeverity.Success);
        NavView.SelectedItem = NavAllItem;
    }

    // === QUEUES & SCHEDULER VIEW ACTIONS ===

    private async void CreateQueue_Click(object sender, RoutedEventArgs e)
    {
        var name = NewQueueNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowBanner("Queue Name Required", "Enter a name for your new download queue.", InfoBarSeverity.Warning);
            return;
        }
        await _manager.CreateQueueAsync(name, maxConcurrent: 2);
        NewQueueNameBox.Text = string.Empty;
        ShowBanner("Queue Created", $"Created '{name}'.", InfoBarSeverity.Success);
    }

    private async void QueueStart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await _manager.StartQueueAsync(id);
    }

    private async void QueueStop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await _manager.StopQueueAsync(id);
    }

    private void QueueViewItems_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        HideAllPanels();
        DownloadsPanel.Visibility = Visibility.Visible;
        ViewModel.SelectedQueueFilterId = id;
        ViewModel.SelectedNavTag = "QueueFilter";
        UpdateEmptyState();
    }

    private async void QueueSave_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var vm = ViewModel.Queues.FirstOrDefault(q => q.Id == id);
        if (vm is null) return;

        vm.Model.MaxConcurrentDownloads = Math.Clamp(vm.MaxConcurrent, 1, 10);
        vm.Model.ScheduleEnabled = vm.ScheduleEnabled;
        vm.Model.StartTimeLocal = string.IsNullOrWhiteSpace(vm.StartTimeLocal) ? "01:00" : vm.StartTimeLocal.Trim();
        vm.Model.StopTimeLocal = string.IsNullOrWhiteSpace(vm.StopTimeLocal) ? null : vm.StopTimeLocal.Trim();
        vm.Model.OnComplete = (QueueCompletionAction)Math.Clamp(vm.OnCompleteIndex, 0, 2);

        await _manager.UpdateQueueAsync(vm.Model);
        ShowBanner("Queue Saved", $"Updated schedule and settings for '{vm.Name}'.", InfoBarSeverity.Success);
    }

    private async void QueueDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await _manager.DeleteQueueAsync(id);
    }

    // === ROW INLINE ACTIONS ===

    private async void RowTogglePause_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var item = _manager.GetDownload(id);
        if (item is null) return;

        if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued or DownloadStatus.Merging)
            await _manager.PauseAsync(id);
        else
            await _manager.ResumeAsync(id);
    }

    private void RowOpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var item = _manager.GetDownload(id);
        if (item is not null && File.Exists(item.FullPath))
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
    }

    private void RowOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        OpenItemFolder(_manager.GetDownload(id));
    }

    private async void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var item = _manager.GetDownload(id);
        if (item is null) return;

        var deleteFileCheck = new CheckBox { Content = "Also delete downloaded file from disk", IsChecked = false };
        var dialog = new ContentDialog
        {
            Title = "Remove Download?",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = item.FileName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                    deleteFileCheck
                }
            },
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await _manager.RemoveAsync(id, deleteFileOnDisk: deleteFileCheck.IsChecked == true);
    }

    // === INSPECTOR ACTIONS ===

    private async void InspectorRefreshLink_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.SelectedItem;
        if (selected is null) return;

        var urlBox = new TextBox { Header = "New Download URL (resumes at saved byte offsets)", Text = selected.Url };
        var dialog = new ContentDialog
        {
            Title = "Refresh Expired Download Link",
            Content = urlBox,
            PrimaryButtonText = "Update & Resume",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(urlBox.Text))
            await _manager.RefreshAddressAndResumeAsync(selected.Id, urlBox.Text.Trim());
    }

    private void InspectorCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is not { } selected) return;
        var pkg = new DataPackage();
        pkg.SetText(selected.Url);
        Clipboard.SetContent(pkg);
        ShowBanner("Copied", "Download URL copied to clipboard.", InfoBarSeverity.Informational);
    }

    private void InspectorOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is { } selected)
            OpenItemFolder(selected.Model);
    }

    // === CAPTURED STREAMS ACTIONS ===

    private void ClearSniffed_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearSniffedStreams();
        SniffedNavItem.InfoBadge = null;
    }

    private async void SniffedDownloadYtDlp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url }) return;
        var vm = ViewModel.SniffedStreams.FirstOrDefault(s => s.Url == url);
        await ShowGrabMediaDialogAsync(url, vm?.Model.Headers, vm?.Model.CookiesNetscape);
    }

    private async void SniffedDownloadDirect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url }) return;
        var vm = ViewModel.SniffedStreams.FirstOrDefault(s => s.Url == url);
        await _manager.EnqueueAsync(new DownloadRequest
        {
            Url = url,
            Referrer = vm?.Model.Referrer,
            Headers = vm?.Model.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            CookiesNetscape = vm?.Model.CookiesNetscape,
            Kind = DownloadKind.DirectHttp,
            StartImmediately = true
        });
        ShowBanner("Queued", "Captured stream added to downloads.", InfoBarSeverity.Success);
    }

    // === SETTINGS ACTIONS ===

    private void PopulateSettingsUi()
    {
        var s = _manager.Settings;
        SetDefaultDirBox.Text = s.DefaultDownloadDirectory;
        SetAutoCatToggle.IsOn = s.AutoCategorizeFolders;
        SetMaxConnBox.Value = s.MaxConnectionsPerDownload;
        SetMaxConcurrentBox.Value = s.MaxConcurrentDownloads;
        SetSpeedLimitKbBox.Value = s.GlobalSpeedLimitBytesPerSec / 1024.0;

        var (ytDlp, ffmpeg) = _manager.MediaService.GetToolPaths();
        ToolsStatusText.Text =
            $"yt-dlp.exe: {(ytDlp ?? "NOT FOUND (run scripts\\fetch-tools.ps1)")}\n" +
            $"ffmpeg.exe: {(ffmpeg ?? "NOT FOUND (run scripts\\fetch-tools.ps1)")}";

        LogPathText.Text = $"Log folder: {AppLogger.LogsDirectory}\nDaily rotating logs (downloaddude-*.log & nativehost-*.log, 14-day retention).";
        RecentLogsBox.Text = AppLogger.ReadRecentLines(120);
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var updated = new AppSettings
        {
            DefaultDownloadDirectory = string.IsNullOrWhiteSpace(SetDefaultDirBox.Text)
                ? _manager.Settings.DefaultDownloadDirectory
                : SetDefaultDirBox.Text.Trim(),
            AutoCategorizeFolders = SetAutoCatToggle.IsOn,
            MaxConnectionsPerDownload = (int)Math.Clamp(SetMaxConnBox.Value, 1, 32),
            MaxConcurrentDownloads = (int)Math.Clamp(SetMaxConcurrentBox.Value, 1, 10),
            GlobalSpeedLimitBytesPerSec = (long)Math.Max(0, SetSpeedLimitKbBox.Value) * 1024L,
            CustomToolsDirectory = _manager.Settings.CustomToolsDirectory
        };

        await _manager.UpdateSettingsAsync(updated);
        ShowBanner("Settings Saved", "DownloadDude settings updated.", InfoBarSeverity.Success);
    }

    private async void UpdateYtDlp_Click(object sender, RoutedEventArgs e)
    {
        UpdateYtDlpBtn.IsEnabled = false;
        UpdateYtDlpOutput.Visibility = Visibility.Visible;
        UpdateYtDlpOutput.Text = "Checking for yt-dlp updates...";
        try
        {
            var output = await _manager.MediaService.UpdateYtDlpAsync();
            UpdateYtDlpOutput.Text = string.IsNullOrWhiteSpace(output) ? "yt-dlp is up to date." : output;
        }
        catch (Exception ex)
        {
            UpdateYtDlpOutput.Text = $"Update failed: {ex.Message}";
        }
        finally
        {
            UpdateYtDlpBtn.IsEnabled = true;
        }
    }

    private void OpenToolsFolder_Click(object sender, RoutedEventArgs e)
    {
        var (ytDlp, _) = _manager.MediaService.GetToolPaths();
        var dir = ytDlp is not null ? Path.GetDirectoryName(ytDlp)! : FindWorkspaceSubfolder("tools");
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void OpenExtensionFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = FindWorkspaceSubfolder("extension");
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppLogger.LogsDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe", AppLogger.LogsDirectory) { UseShellExecute = true });
    }

    private void RefreshLogs_Click(object sender, RoutedEventArgs e)
    {
        RecentLogsBox.Text = AppLogger.ReadRecentLines(150);
    }

    // === HELPERS ===

    private static string? BuildBasicAuthHeader(string? user, string? pass)
    {
        if (string.IsNullOrWhiteSpace(user)) return null;
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user.Trim()}:{pass ?? ""}"));
        return $"Basic {token}";
    }

    private static string FindWorkspaceSubfolder(string folderName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, folderName);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private static void OpenItemFolder(DownloadItem? item)
    {
        if (item is null) return;
        if (File.Exists(item.FullPath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
        else if (Directory.Exists(item.SaveDirectory))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.SaveDirectory}\"") { UseShellExecute = true });
    }

    private static async Task<string?> TryGetClipboardUrlAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(StandardDataFormats.Text))
            {
                var text = (await view.GetTextAsync())?.Trim();
                if (!string.IsNullOrWhiteSpace(text) &&
                    (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    return text;
                }
            }
        }
        catch { }
        return null;
    }

    private void ShowBanner(string title, string message, InfoBarSeverity severity)
    {
        StatusBanner.Title = title;
        StatusBanner.Message = message;
        StatusBanner.Severity = severity;
        StatusBanner.IsOpen = true;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _uiFlushTimer.Stop();
        DismissHoverTooltip();
        _grabberCts?.Cancel();
        _grabberCts?.Dispose();
        _grabberEngine.Dispose();
        _ipcServer?.Dispose();
        _manager.Dispose();
    }
}
