using System.Collections.Concurrent;
using System.Diagnostics;
using DownloadDude.Core.Engine;
using DownloadDude.Core.Media;
using DownloadDude.Core.Models;
using DownloadDude.Core.Storage;
using DownloadDude.Core.Utilities;

namespace DownloadDude.Core.Orchestration;

public sealed class DownloadManagerService : IDisposable
{
    private readonly DownloadRepository _repository;
    private readonly TokenBucketRateLimiter _rateLimiter;
    private readonly SegmentedHttpDownloader _httpDownloader;
    private readonly YtDlpService _ytDlpService;

    private sealed record ActiveJob(CancellationTokenSource Cts, TaskCompletionSource Done);

    private readonly ConcurrentDictionary<string, DownloadItem> _items = new();
    private readonly ConcurrentDictionary<string, DownloadQueue> _queues = new();
    private readonly ConcurrentDictionary<string, ActiveJob> _activeJobs = new();
    private readonly ConcurrentQueue<string> _pendingQueue = new();
    private readonly SemaphoreSlim _slotSignal = new(0);
    private readonly CancellationTokenSource _serviceCts = new();
    private readonly object _activeCountLock = new();

    private readonly Dictionary<string, int> _activePerQueue = new(StringComparer.OrdinalIgnoreCase);
    private int _activeCount;
    private Task? _schedulerTask;
    private Task? _clockTask;
    private bool _disposed;

    public AppSettings Settings { get; private set; } = new();
    public YtDlpService MediaService => _ytDlpService;

    public event Action<DownloadItem>? ItemAdded;
    public event Action<DownloadItem>? ItemUpdated;
    public event Action<string>? ItemRemoved;
    public event Action? QueuesChanged;
    public event Action<DownloadQueue>? QueueCompleted;

    public DownloadManagerService(string dbPath, HttpClient? httpClient = null)
    {
        _repository = new DownloadRepository(dbPath);
        _rateLimiter = new TokenBucketRateLimiter(0);
        _httpDownloader = new SegmentedHttpDownloader(_rateLimiter, httpClient);
        _ytDlpService = new YtDlpService(() => Settings.CustomToolsDirectory);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        Settings = await _repository.LoadSettingsAsync(ct).ConfigureAwait(false);
        _rateLimiter.BytesPerSecond = Settings.GlobalSpeedLimitBytesPerSec;

        var loadedQueues = await _repository.LoadQueuesAsync(ct).ConfigureAwait(false);
        foreach (var q in loadedQueues)
            _queues[q.Id] = q;

        var saved = await _repository.LoadAllDownloadsAsync(ct).ConfigureAwait(false);
        foreach (var item in saved)
        {
            if (string.IsNullOrWhiteSpace(item.QueueId) || !_queues.ContainsKey(item.QueueId))
                item.QueueId = "main";
            _items[item.Id] = item;
        }

        _schedulerTask = Task.Run(() => SchedulerLoopAsync(_serviceCts.Token));
        _clockTask = Task.Run(() => QueueClockLoopAsync(_serviceCts.Token));
    }

    public IReadOnlyList<DownloadItem> GetAllDownloads()
        => _items.Values.OrderByDescending(i => i.CreatedAtUtc).ToList();

    public DownloadItem? GetDownload(string id)
        => _items.TryGetValue(id, out var item) ? item : null;

    public IReadOnlyList<DownloadQueue> GetAllQueues()
        => _queues.Values.OrderByDescending(q => q.IsDefault).ThenBy(q => q.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public DownloadQueue? GetQueue(string id)
        => _queues.TryGetValue(id, out var q) ? q : null;

    public async Task<DownloadQueue> CreateQueueAsync(string name, int maxConcurrent = 2, CancellationToken ct = default)
    {
        var q = new DownloadQueue
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = string.IsNullOrWhiteSpace(name) ? "Custom Queue" : name.Trim(),
            MaxConcurrentDownloads = Math.Clamp(maxConcurrent, 1, 10),
            IsRunning = false,
            IsDefault = false
        };
        _queues[q.Id] = q;
        await _repository.SaveQueuesAsync(_queues.Values, ct).ConfigureAwait(false);
        QueuesChanged?.Invoke();
        return q;
    }

    public async Task UpdateQueueAsync(DownloadQueue queue, CancellationToken ct = default)
    {
        queue.MaxConcurrentDownloads = Math.Clamp(queue.MaxConcurrentDownloads, 1, 10);
        _queues[queue.Id] = queue;
        await _repository.SaveQueuesAsync(_queues.Values, ct).ConfigureAwait(false);
        QueuesChanged?.Invoke();
        TryPumpQueue();
    }

    public async Task DeleteQueueAsync(string queueId, CancellationToken ct = default)
    {
        if (!_queues.TryGetValue(queueId, out var q) || q.IsDefault)
            return;

        await StopQueueAsync(queueId).ConfigureAwait(false);
        foreach (var item in _items.Values.Where(i => i.QueueId == queueId))
        {
            item.QueueId = "main";
            await _repository.UpsertDownloadAsync(item, ct).ConfigureAwait(false);
            ItemUpdated?.Invoke(item);
        }

        _queues.TryRemove(queueId, out _);
        await _repository.SaveQueuesAsync(_queues.Values, ct).ConfigureAwait(false);
        QueuesChanged?.Invoke();
    }

    public async Task StartQueueAsync(string queueId)
    {
        if (!_queues.TryGetValue(queueId, out var q))
            return;

        q.IsRunning = true;
        await _repository.SaveQueuesAsync(_queues.Values).ConfigureAwait(false);
        QueuesChanged?.Invoke();

        foreach (var item in _items.Values
            .Where(i => i.QueueId == queueId && i.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Queued)
            .OrderBy(i => i.CreatedAtUtc))
        {
            if (item.Status != DownloadStatus.Queued)
            {
                item.Status = DownloadStatus.Queued;
                item.ErrorMessage = null;
                item.StatusDetail = $"Queued ({q.Name})";
                await _repository.UpsertDownloadAsync(item).ConfigureAwait(false);
                ItemUpdated?.Invoke(item);
            }
            _pendingQueue.Enqueue(item.Id);
        }

        TryPumpQueue();
    }

    public async Task StopQueueAsync(string queueId)
    {
        if (!_queues.TryGetValue(queueId, out var q))
            return;

        q.IsRunning = false;
        await _repository.SaveQueuesAsync(_queues.Values).ConfigureAwait(false);
        QueuesChanged?.Invoke();

        foreach (var item in _items.Values.Where(i => i.QueueId == queueId &&
            i.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued or DownloadStatus.Merging))
        {
            await PauseAsync(item.Id).ConfigureAwait(false);
        }
    }

    public async Task MoveToQueueAsync(string downloadId, string queueId)
    {
        if (!_items.TryGetValue(downloadId, out var item) || !_queues.ContainsKey(queueId))
            return;
        item.QueueId = queueId;
        await _repository.UpsertDownloadAsync(item).ConfigureAwait(false);
        ItemUpdated?.Invoke(item);
        TryPumpQueue();
    }

    public async Task UpdateSettingsAsync(AppSettings newSettings, CancellationToken ct = default)
    {
        Settings = newSettings;
        _rateLimiter.BytesPerSecond = Settings.GlobalSpeedLimitBytesPerSec;
        await _repository.SaveSettingsAsync(newSettings, ct).ConfigureAwait(false);
        TryPumpQueue();
    }

    public async Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
    {
        var headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(request.Referrer) && !headers.ContainsKey("Referer"))
            headers["Referer"] = request.Referrer;
        if (!string.IsNullOrWhiteSpace(request.UserAgent) && !headers.ContainsKey("User-Agent"))
            headers["User-Agent"] = request.UserAgent;

        var rawName = !string.IsNullOrWhiteSpace(request.FileName)
            ? CategoryResolver.SanitizeFileName(request.FileName)
            : CategoryResolver.ExtractFileNameFromUrl(request.Url);

        var category = CategoryResolver.ResolveCategory(rawName, request.Kind == DownloadKind.MediaYtDlp);

        var baseDir = !string.IsNullOrWhiteSpace(request.SaveDirectory)
            ? request.SaveDirectory
            : Settings.DefaultDownloadDirectory;

        var targetDir = Settings.AutoCategorizeFolders && string.IsNullOrWhiteSpace(request.SaveDirectory)
            ? Path.Combine(baseDir, category)
            : baseDir;

        var uniqueName = request.Kind == DownloadKind.DirectHttp
            ? CategoryResolver.EnsureUniqueFileName(targetDir, rawName)
            : rawName;

        var queueId = !string.IsNullOrWhiteSpace(request.QueueId) && _queues.ContainsKey(request.QueueId)
            ? request.QueueId
            : "main";

        var queue = _queues.GetValueOrDefault(queueId);
        bool shouldQueue = request.StartImmediately || (queue?.IsRunning == true && request.StartImmediately);

        var item = new DownloadItem
        {
            QueueId = queueId,
            Url = request.Url.Trim(),
            FileName = uniqueName,
            SaveDirectory = targetDir,
            Category = category,
            Kind = request.Kind,
            Status = shouldQueue ? DownloadStatus.Queued : DownloadStatus.Paused,
            StatusDetail = shouldQueue ? "Queued" : $"Waiting in {queue?.Name ?? "Queue"}",
            MaxConnections = Math.Clamp(request.MaxConnections ?? Settings.MaxConnectionsPerDownload, 1, 32),
            YtDlpFormatId = request.YtDlpFormatId,
            CookiesNetscape = request.CookiesNetscape,
            Headers = headers,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        _items[item.Id] = item;
        var addedSnap = item.CloneSnapshot();
        await _repository.UpsertDownloadAsync(addedSnap, ct).ConfigureAwait(false);
        AppLogger.Info("Manager", $"Enqueued [{item.Kind}] '{item.FileName}' -> queue={item.QueueId} start={shouldQueue} url={item.Url}");
        ItemAdded?.Invoke(addedSnap);

        if (shouldQueue)
        {
            if (queue is not null && !queue.IsRunning)
            {
                queue.IsRunning = true;
                await _repository.SaveQueuesAsync(_queues.Values, ct).ConfigureAwait(false);
                QueuesChanged?.Invoke();
            }
            _pendingQueue.Enqueue(item.Id);
            TryPumpQueue();
        }

        return item;
    }

    public async Task<List<DownloadItem>> EnqueueBatchAsync(
        IEnumerable<DownloadRequest> requests,
        CancellationToken ct = default)
    {
        var created = new List<DownloadItem>();
        foreach (var req in requests)
        {
            ct.ThrowIfCancellationRequested();
            created.Add(await EnqueueAsync(req, ct).ConfigureAwait(false));
        }
        return created;
    }

    public async Task PauseAsync(string id)
    {
        if (!_items.TryGetValue(id, out var item))
            return;

        if (_activeJobs.TryGetValue(id, out var job))
        {
            try { await job.Cts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
            // Wait briefly for the worker to flush RAM buffer and close its file handle cleanly
            try { await job.Done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        }

        if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued or DownloadStatus.Merging)
        {
            item.Status = DownloadStatus.Paused;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = null;
            item.StatusDetail = "Paused";
            await _repository.UpsertDownloadAsync(item.CloneSnapshot()).ConfigureAwait(false);
            ItemUpdated?.Invoke(item.CloneSnapshot());
        }
    }

    public async Task ResumeAsync(string id)
    {
        if (!_items.TryGetValue(id, out var item))
            return;

        if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued or DownloadStatus.Completed)
            return;

        if (_queues.TryGetValue(item.QueueId, out var q) && !q.IsRunning)
        {
            q.IsRunning = true;
            await _repository.SaveQueuesAsync(_queues.Values).ConfigureAwait(false);
            QueuesChanged?.Invoke();
        }

        item.Status = DownloadStatus.Queued;
        item.ErrorMessage = null;
        item.StatusDetail = "Queued";
        var resumedSnap = item.CloneSnapshot();
        await _repository.UpsertDownloadAsync(resumedSnap).ConfigureAwait(false);
        ItemUpdated?.Invoke(resumedSnap);

        _pendingQueue.Enqueue(id);
        TryPumpQueue();
    }

    public async Task RefreshAddressAndResumeAsync(string id, string newUrl, IDictionary<string, string>? newHeaders = null)
    {
        if (!_items.TryGetValue(id, out var item))
            return;

        await PauseAsync(id).ConfigureAwait(false);
        item.Url = newUrl.Trim();
        item.FinalUrl = null;
        if (newHeaders is not null)
        {
            foreach (var (k, v) in newHeaders)
                item.Headers[k] = v;
        }
        await _repository.UpsertDownloadAsync(item).ConfigureAwait(false);
        await ResumeAsync(id).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string id, bool deleteFileOnDisk = false)
    {
        await PauseAsync(id).ConfigureAwait(false);
        if (_items.TryRemove(id, out var item))
        {
            await _repository.DeleteDownloadAsync(id).ConfigureAwait(false);
            if (deleteFileOnDisk)
            {
                TryDeleteFile(item.FullPath);
                TryDeleteFile(SegmentedHttpDownloader.GetWorkingPath(item));
            }
            ItemRemoved?.Invoke(id);
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); } catch { }
    }

    public async Task PauseAllAsync()
    {
        foreach (var item in _items.Values)
        {
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued)
                await PauseAsync(item.Id).ConfigureAwait(false);
        }
    }

    public async Task ResumeAllAsync()
    {
        foreach (var item in _items.Values)
        {
            if (item.Status is DownloadStatus.Paused or DownloadStatus.Failed)
                await ResumeAsync(item.Id).ConfigureAwait(false);
        }
    }

    public async Task ClearCompletedAsync()
    {
        var completed = _items.Values.Where(i => i.Status == DownloadStatus.Completed).ToList();
        foreach (var item in completed)
        {
            await RemoveAsync(item.Id, deleteFileOnDisk: false).ConfigureAwait(false);
        }
    }

    private void TryPumpQueue()
    {
        try { _slotSignal.Release(); } catch (ObjectDisposedException) { }
    }

    private async Task SchedulerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _slotSignal.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var deferred = new List<string>();

            while (!ct.IsCancellationRequested)
            {
                lock (_activeCountLock)
                {
                    if (_activeCount >= Math.Max(1, Settings.MaxConcurrentDownloads))
                        break;
                }

                if (!_pendingQueue.TryDequeue(out var nextId))
                    break;

                if (!_items.TryGetValue(nextId, out var item) || item.Status != DownloadStatus.Queued)
                    continue;

                if (_activeJobs.ContainsKey(nextId))
                    continue;

                var q = _queues.GetValueOrDefault(item.QueueId);
                if (q is not null && !q.IsRunning)
                    continue;

                bool canStartInQueue;
                lock (_activeCountLock)
                {
                    int qActive = _activePerQueue.GetValueOrDefault(item.QueueId);
                    int qMax = q?.MaxConcurrentDownloads ?? Settings.MaxConcurrentDownloads;
                    canStartInQueue = qActive < Math.Max(1, qMax);
                    if (canStartInQueue)
                    {
                        _activeCount++;
                        _activePerQueue[item.QueueId] = qActive + 1;
                    }
                }

                if (!canStartInQueue)
                {
                    deferred.Add(nextId);
                    continue;
                }

                _ = Task.Run(() => RunDownloadJobAsync(item), CancellationToken.None);
            }

            foreach (var d in deferred)
                _pendingQueue.Enqueue(d);
        }
    }

    private async Task QueueClockLoopAsync(CancellationToken ct)
    {
        string lastMinuteKey = string.Empty;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                var now = DateTime.Now;
                var minuteKey = now.ToString("HH:mm");
                if (minuteKey == lastMinuteKey)
                    continue;
                lastMinuteKey = minuteKey;

                foreach (var q in _queues.Values.Where(q => q.ScheduleEnabled))
                {
                    if (string.Equals(q.StartTimeLocal?.Trim(), minuteKey, StringComparison.Ordinal) && !q.IsRunning)
                    {
                        await StartQueueAsync(q.Id).ConfigureAwait(false);
                    }
                    else if (!string.IsNullOrWhiteSpace(q.StopTimeLocal) &&
                             string.Equals(q.StopTimeLocal.Trim(), minuteKey, StringComparison.Ordinal) && q.IsRunning)
                    {
                        await StopQueueAsync(q.Id).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore transient clock errors
            }
        }
    }

    private async Task RunDownloadJobAsync(DownloadItem item)
    {
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_serviceCts.Token);
        var doneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeJob = new ActiveJob(jobCts, doneTcs);

        if (!_activeJobs.TryAdd(item.Id, activeJob))
        {
            DecrementActive(item.QueueId);
            return;
        }

        long lastPersistTs = Stopwatch.GetTimestamp();
        int checkpointInFlight = 0;

        try
        {
            item.Status = DownloadStatus.Probing;
            item.ErrorMessage = null;
            item.StatusDetail = item.Kind == DownloadKind.MediaYtDlp ? "Starting yt-dlp..." : "Connecting...";
            var probeSnap = item.CloneSnapshot();
            await _repository.UpsertDownloadAsync(probeSnap).ConfigureAwait(false);
            ItemUpdated?.Invoke(probeSnap);

            void HandleProgress(DownloadProgressSnapshot snap)
            {
                if (item.Status is DownloadStatus.Probing)
                    item.Status = DownloadStatus.Downloading;

                item.DownloadedBytes = snap.DownloadedBytes;
                item.TotalBytes = snap.TotalBytes;
                item.SpeedBytesPerSec = snap.SpeedBytesPerSec;
                item.EtaSeconds = snap.EtaSeconds;
                item.Segments = snap.Segments;
                item.StatusDetail = snap.StatusDetail;

                var uiSnap = item.CloneSnapshot();
                ItemUpdated?.Invoke(uiSnap);

                // Non-overlapping SQLite checkpoint every 2.5 seconds using an immutable snapshot
                if (Stopwatch.GetElapsedTime(lastPersistTs).TotalSeconds >= 2.5 &&
                    Interlocked.CompareExchange(ref checkpointInFlight, 1, 0) == 0)
                {
                    lastPersistTs = Stopwatch.GetTimestamp();
                    _ = Task.Run(async () =>
                    {
                        try { await _repository.UpsertDownloadAsync(uiSnap).ConfigureAwait(false); }
                        catch { /* best-effort checkpoint */ }
                        finally { Volatile.Write(ref checkpointInFlight, 0); }
                    });
                }
            }

            if (item.Kind == DownloadKind.MediaYtDlp)
            {
                await _ytDlpService.DownloadAsync(
                    item,
                    HandleProgress,
                    status =>
                    {
                        item.Status = status;
                        ItemUpdated?.Invoke(item.CloneSnapshot());
                    },
                    jobCts.Token).ConfigureAwait(false);
            }
            else
            {
                await _httpDownloader.DownloadAsync(item, HandleProgress, jobCts.Token).ConfigureAwait(false);
            }

            item.Status = DownloadStatus.Completed;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = 0;
            item.CompletedAtUtc = DateTimeOffset.UtcNow;
            item.StatusDetail = "Completed";
            var doneSnap = item.CloneSnapshot();
            await _repository.UpsertDownloadAsync(doneSnap).ConfigureAwait(false);
            AppLogger.Info("Manager", $"Completed '{item.FileName}' ({FormatHelper.FormatBytes(item.TotalBytes)}) -> {item.FullPath}");
            ItemUpdated?.Invoke(doneSnap);

            CheckQueueCompletion(item.QueueId);
        }
        catch (OperationCanceledException)
        {
            if (item.Status != DownloadStatus.Cancelled)
            {
                item.Status = DownloadStatus.Paused;
                item.StatusDetail = "Paused";
            }
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = null;
            var pausedSnap = item.CloneSnapshot();
            await _repository.UpsertDownloadAsync(pausedSnap).ConfigureAwait(false);
            AppLogger.Info("Manager", $"Paused '{item.FileName}' at {FormatHelper.FormatBytes(item.DownloadedBytes)}/{FormatHelper.FormatBytes(item.TotalBytes)}");
            ItemUpdated?.Invoke(pausedSnap);
        }
        catch (Exception ex)
        {
            item.Status = DownloadStatus.Failed;
            item.SpeedBytesPerSec = 0;
            item.EtaSeconds = null;
            item.ErrorMessage = ex.Message;
            item.StatusDetail = $"Error: {ex.Message}";
            var errSnap = item.CloneSnapshot();
            await _repository.UpsertDownloadAsync(errSnap).ConfigureAwait(false);
            AppLogger.Error("Manager", $"Failed '{item.FileName}' ({item.Url})", ex);
            ItemUpdated?.Invoke(errSnap);
        }
        finally
        {
            _activeJobs.TryRemove(item.Id, out _);
            DecrementActive(item.QueueId);
            doneTcs.TrySetResult();
            TryPumpQueue();
        }
    }

    private void CheckQueueCompletion(string queueId)
    {
        if (!_queues.TryGetValue(queueId, out var q))
            return;

        bool anyRemaining = _items.Values.Any(i => i.QueueId == queueId &&
            i.Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading or DownloadStatus.Merging);

        if (!anyRemaining)
        {
            QueueCompleted?.Invoke(q);
            if (q.OnComplete == QueueCompletionAction.ShutdownPc && !q.IsDefault)
            {
                try
                {
                    Process.Start(new ProcessStartInfo("shutdown", "/s /t 30 /c \"DownloadDude queue completed\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }
                catch { /* ignore */ }
            }
        }
    }

    private void DecrementActive(string queueId)
    {
        lock (_activeCountLock)
        {
            _activeCount = Math.Max(0, _activeCount - 1);
            var cur = _activePerQueue.GetValueOrDefault(queueId);
            _activePerQueue[queueId] = Math.Max(0, cur - 1);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _serviceCts.Cancel();
        foreach (var kv in _activeJobs)
        {
            try { kv.Value.Cts.Cancel(); } catch { }
        }
        _activeJobs.Clear();
        _httpDownloader.Dispose();
        _repository.Dispose();
        _slotSignal.Dispose();
        _serviceCts.Dispose();
    }
}
