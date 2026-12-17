using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using DownloadDude.Core.Models;
using DownloadDude.Core.Utilities;
using Microsoft.Win32.SafeHandles;

namespace DownloadDude.Core.Engine;

public sealed record HttpProbeResult(
    string FinalUrl,
    long? TotalBytes,
    bool SupportsRange,
    string? ETag,
    DateTimeOffset? LastModified,
    string? SuggestedFileName);

public sealed record DownloadProgressSnapshot(
    long DownloadedBytes,
    long? TotalBytes,
    double SpeedBytesPerSec,
    double? EtaSeconds,
    List<DownloadSegment> Segments,
    string? StatusDetail = null);

public sealed class SegmentedHttpDownloader : IDisposable
{
    public const string PartFileSuffix = ".ddpart";

    private const long MinDynamicSplitBytes = 512 * 1024; // 512 KB minimum remaining to split
    private const long MinInitialSegmentBytes = 256 * 1024; // 256 KB minimum per initial segment
    private const int ReadBufferSize = 64 * 1024; // 64 KB network read buffer
    private const int WriteCoalesceSize = 512 * 1024; // 512 KB coalesced disk write buffer per worker
    private const int MaxRetriesPerSegment = 5;

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly TokenBucketRateLimiter _rateLimiter;

    public SegmentedHttpDownloader(TokenBucketRateLimiter rateLimiter, HttpClient? httpClient = null)
    {
        _rateLimiter = rateLimiter;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None, // preserve exact byte offsets
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                MaxConnectionsPerServer = 64,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(20)
            };
            _http = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttpClient = true;
        }
    }

    public static string GetWorkingPath(DownloadItem item) => item.FullPath + PartFileSuffix;

    public async Task<HttpProbeResult> ProbeAsync(
        string url,
        IDictionary<string, string>? headers,
        CancellationToken ct)
    {
        // Try HEAD first
        using var headReq = CreateRequest(HttpMethod.Head, url, headers);
        try
        {
            using var headResp = await _http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (headResp.IsSuccessStatusCode)
            {
                var finalUrl = headResp.RequestMessage?.RequestUri?.ToString() ?? url;
                var totalBytes = headResp.Content.Headers.ContentLength;
                var acceptRanges = headResp.Headers.AcceptRanges.Any(r =>
                    r.Equals("bytes", StringComparison.OrdinalIgnoreCase));
                var etag = headResp.Headers.ETag?.Tag;
                var lastMod = headResp.Content.Headers.LastModified;
                var suggestedName = CategoryResolver.ExtractFileNameFromUrl(finalUrl, headResp.Content.Headers.ContentDisposition);

                if (totalBytes is > 0 && acceptRanges)
                {
                    return new HttpProbeResult(finalUrl, totalBytes, true, etag, lastMod, suggestedName);
                }

                // Verify range capability with a 1-byte Range GET
                var rangeProbe = await ProbeWithRangeGetAsync(finalUrl, headers, ct).ConfigureAwait(false);
                if (rangeProbe is not null)
                {
                    return rangeProbe with
                    {
                        SuggestedFileName = !string.IsNullOrWhiteSpace(rangeProbe.SuggestedFileName)
                            ? rangeProbe.SuggestedFileName
                            : suggestedName
                    };
                }

                return new HttpProbeResult(finalUrl, totalBytes, acceptRanges, etag, lastMod, suggestedName);
            }
        }
        catch (HttpRequestException)
        {
            // Fall through to Range GET probe
        }

        var fallbackProbe = await ProbeWithRangeGetAsync(url, headers, ct).ConfigureAwait(false);
        if (fallbackProbe is not null)
            return fallbackProbe;

        // Last resort: normal GET headers read
        using var getReq = CreateRequest(HttpMethod.Get, url, headers);
        using var getResp = await _http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        getResp.EnsureSuccessStatusCode();
        var getFinalUrl = getResp.RequestMessage?.RequestUri?.ToString() ?? url;
        return new HttpProbeResult(
            getFinalUrl,
            getResp.Content.Headers.ContentLength,
            getResp.Headers.AcceptRanges.Any(r => r.Equals("bytes", StringComparison.OrdinalIgnoreCase)),
            getResp.Headers.ETag?.Tag,
            getResp.Content.Headers.LastModified,
            CategoryResolver.ExtractFileNameFromUrl(getFinalUrl, getResp.Content.Headers.ContentDisposition));
    }

    private async Task<HttpProbeResult?> ProbeWithRangeGetAsync(
        string url,
        IDictionary<string, string>? headers,
        CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Get, url, headers);
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            var suggested = CategoryResolver.ExtractFileNameFromUrl(finalUrl, resp.Content.Headers.ContentDisposition);
            var etag = resp.Headers.ETag?.Tag;
            var lastMod = resp.Content.Headers.LastModified;

            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                var total = resp.Content.Headers.ContentRange?.Length;
                return new HttpProbeResult(finalUrl, total, true, etag, lastMod, suggested);
            }

            if (resp.IsSuccessStatusCode)
            {
                return new HttpProbeResult(
                    finalUrl,
                    resp.Content.Headers.ContentLength,
                    false,
                    etag,
                    lastMod,
                    suggested);
            }
        }
        catch (HttpRequestException)
        {
            return null;
        }

        return null;
    }

    public async Task DownloadAsync(
        DownloadItem item,
        Action<DownloadProgressSnapshot> onProgress,
        CancellationToken ct)
    {
        // Always probe original URL first if FinalUrl is absent or expired (e.g., signed CDN links like HuggingFace/S3)
        HttpProbeResult probe;
        if (!string.IsNullOrWhiteSpace(item.FinalUrl) && !string.Equals(item.FinalUrl, item.Url, StringComparison.Ordinal))
        {
            try
            {
                probe = await ProbeAsync(item.FinalUrl, item.Headers, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                probe = await ProbeAsync(item.Url, item.Headers, ct).ConfigureAwait(false);
            }
        }
        else
        {
            probe = await ProbeAsync(item.Url, item.Headers, ct).ConfigureAwait(false);
        }

        item.FinalUrl = probe.FinalUrl;

        Directory.CreateDirectory(item.SaveDirectory);
        var workingPath = GetWorkingPath(item);

        // Determine if an existing paused .ddpart file can safely resume
        bool canResume = item.Segments.Count > 0
            && File.Exists(workingPath)
            && probe.SupportsRange
            && probe.TotalBytes.HasValue
            && item.TotalBytes == probe.TotalBytes
            && IsValidatorCompatible(item.ETag, probe.ETag, item.LastModified, probe.LastModified);

        if (!canResume)
        {
            if (probe.TotalBytes is > 0)
            {
                SparseFileHelper.EnsureSufficientDiskSpace(item.SaveDirectory, probe.TotalBytes.Value);
            }

            item.TotalBytes = probe.TotalBytes;
            item.SupportsRange = probe.SupportsRange;
            item.ETag = probe.ETag;
            item.LastModified = probe.LastModified;
            item.DownloadedBytes = 0;
            item.Segments = BuildInitialSegments(probe.TotalBytes, probe.SupportsRange, item.MaxConnections);
        }
        else
        {
            foreach (var seg in item.Segments)
            {
                if (seg.EndOffset >= 0 && seg.RemainingBytes <= 0)
                    seg.State = SegmentState.Completed;
                else
                    seg.State = SegmentState.Pending;
            }
            item.DownloadedBytes = item.Segments.Sum(s => s.DownloadedBytes);
        }

        // Open .ddpart working file so Windows Explorer / shell extensions / search indexers
        // never lock or scan an incomplete target file while segments are actively writing.
        bool isSparse = false;
        using (SafeFileHandle fileHandle = File.OpenHandle(
            workingPath,
            canResume ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            FileOptions.Asynchronous))
        {
            // CRITICAL: Mark file as sparse BEFORE SetLength so writing at high byte offsets
            // (e.g., offset 21 GB of a 25 GB file) completes instantly without triggering
            // multi-GB synchronous NTFS kernel zero-fills that freeze Explorer & Task Manager!
            if (item.SupportsRange && item.TotalBytes is > 0)
            {
                isSparse = SparseFileHelper.TrySetSparse(fileHandle, enable: true);
                AppLogger.Info("HttpEngine", $"Starting '{item.FileName}' ({FormatHelper.FormatBytes(item.TotalBytes)}, range=True, sparse={isSparse}, resume={canResume}, segs={item.Segments.Count})");

                if (isSparse)
                {
                    if (!canResume)
                    {
                        RandomAccess.SetLength(fileHandle, item.TotalBytes.Value);
                    }
                }
                else if (item.TotalBytes.Value > 16L * 1024 * 1024)
                {
                    AppLogger.Warn("HttpEngine", $"Sparse file unsupported on target drive for large file '{item.FileName}'; falling back to single stream.");
                    item.SupportsRange = false;
                    item.DownloadedBytes = 0;
                    item.Segments = BuildInitialSegments(item.TotalBytes, supportsRange: false, maxConnections: 1);
                }
                else if (!canResume)
                {
                    RandomAccess.SetLength(fileHandle, item.TotalBytes.Value);
                }
            }
            else
            {
                AppLogger.Info("HttpEngine", $"Starting '{item.FileName}' ({FormatHelper.FormatBytes(item.TotalBytes)}, single-stream)");
            }

            if (!item.SupportsRange || item.TotalBytes is null or <= 0)
            {
                await DownloadSingleStreamAsync(item, fileHandle, onProgress, ct).ConfigureAwait(false);
            }
            else
            {
                await DownloadSegmentedAsync(item, fileHandle, onProgress, ct).ConfigureAwait(false);
            }

            // All bytes 0..TotalBytes-1 are now written; clear the sparse flag so the finished
            // file has standard NTFS attributes before renaming.
            if (isSparse)
            {
                SparseFileHelper.TrySetSparse(fileHandle, enable: false);
            }
        }

        // Atomically move completed .ddpart file into final destination path
        File.Move(workingPath, item.FullPath, overwrite: true);
    }

    private async Task DownloadSingleStreamAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        Action<DownloadProgressSnapshot> onProgress,
        CancellationToken ct)
    {
        var seg = item.Segments.FirstOrDefault() ?? new DownloadSegment
        {
            Index = 0,
            StartOffset = 0,
            EndOffset = item.TotalBytes.HasValue ? item.TotalBytes.Value - 1 : -1
        };
        if (item.Segments.Count == 0)
            item.Segments.Add(seg);

        seg.StartOffset = 0;
        seg.DownloadedBytes = 0;
        seg.State = SegmentState.Active;

        using var req = CreateRequest(HttpMethod.Get, item.FinalUrl ?? item.Url, item.Headers);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (!item.TotalBytes.HasValue && resp.Content.Headers.ContentLength is > 0)
        {
            item.TotalBytes = resp.Content.Headers.ContentLength.Value;
            seg.EndOffset = item.TotalBytes.Value - 1;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var writeBuf = new byte[WriteCoalesceSize];
        int buffered = 0;
        long committedOffset = 0;
        var speedTracker = new SpeedTracker();
        var lastReport = Stopwatch.GetTimestamp();

        async Task FlushBufferAsync()
        {
            if (buffered <= 0) return;
            await RandomAccess.WriteAsync(fileHandle, writeBuf.AsMemory(0, buffered), committedOffset, CancellationToken.None)
                .ConfigureAwait(false);
            committedOffset += buffered;
            seg.DownloadedBytes = committedOffset;
            buffered = 0;
        }

        try
        {
            while (true)
            {
                var maxRead = Math.Min(ReadBufferSize, writeBuf.Length - buffered);
                var read = await stream.ReadAsync(writeBuf.AsMemory(buffered, maxRead), ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                await _rateLimiter.ThrottleAsync(read, ct).ConfigureAwait(false);
                buffered += read;
                speedTracker.AddBytes(read);

                if (buffered >= WriteCoalesceSize)
                {
                    await FlushBufferAsync().ConfigureAwait(false);
                }

                long liveBytes = committedOffset + buffered;
                item.DownloadedBytes = liveBytes;

                if (Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 150)
                {
                    lastReport = Stopwatch.GetTimestamp();
                    var speed = speedTracker.GetSpeedBytesPerSec();
                    double? eta = item.TotalBytes.HasValue && speed > 1
                        ? Math.Max(0, (item.TotalBytes.Value - liveBytes) / speed)
                        : null;
                    var segSnap = seg.Clone();
                    segSnap.DownloadedBytes = liveBytes;
                    onProgress(new DownloadProgressSnapshot(
                        liveBytes,
                        item.TotalBytes,
                        speed,
                        eta,
                        [segSnap],
                        "Single stream"));
                }
            }

            await FlushBufferAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await FlushBufferAsync().ConfigureAwait(false);
            throw;
        }

        seg.State = SegmentState.Completed;
        if (!item.TotalBytes.HasValue)
        {
            item.TotalBytes = committedOffset;
            seg.EndOffset = committedOffset > 0 ? committedOffset - 1 : 0;
        }

        item.DownloadedBytes = committedOffset;
        onProgress(new DownloadProgressSnapshot(committedOffset, item.TotalBytes, 0, 0, [seg.Clone()], "Completed"));
    }

    private async Task DownloadSegmentedAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        Action<DownloadProgressSnapshot> onProgress,
        CancellationToken ct)
    {
        var segLock = new object();
        // Own a private live segment list so external progress callbacks can NEVER swap it out mid-flight!
        var activeSegments = item.Segments.Select(s => s.Clone()).ToList();
        var maxWorkers = Math.Clamp(item.MaxConnections, 1, 32);
        var speedTracker = new SpeedTracker();
        var liveBuffered = new Dictionary<int, long>();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        using var reporterCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
        var reporterTask = Task.Run(async () =>
        {
            try
            {
                while (!reporterCts.IsCancellationRequested)
                {
                    await Task.Delay(150, reporterCts.Token).ConfigureAwait(false);
                    EmitSnapshot(item.TotalBytes, activeSegments, segLock, liveBuffered, speedTracker, onProgress);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on completion/cancel
            }
        }, CancellationToken.None);

        var workers = Enumerable.Range(0, maxWorkers)
            .Select(_ => Task.Run(async () =>
            {
                try
                {
                    await WorkerLoopAsync(item, activeSegments, fileHandle, segLock, liveBuffered, speedTracker, linkedCts)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Immediately signal sibling workers to stop on fatal error
                    try { await linkedCts.CancelAsync().ConfigureAwait(false); } catch { }
                    throw;
                }
            }, CancellationToken.None))
            .ToArray();

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            await reporterCts.CancelAsync().ConfigureAwait(false);
            await reporterTask.ConfigureAwait(false);

            // Sync committed segment progress back onto item cleanly after all workers have exited
            lock (segLock)
            {
                item.Segments = activeSegments.Select(s => s.Clone()).ToList();
                item.DownloadedBytes = activeSegments.Sum(s => s.DownloadedBytes);
            }

            EmitSnapshot(item.TotalBytes, activeSegments, segLock, liveBuffered, speedTracker, onProgress);
        }

        // Verify all bytes accounted for
        lock (segLock)
        {
            if (item.TotalBytes.HasValue && item.DownloadedBytes < item.TotalBytes.Value)
            {
                throw new IOException($"Download ended incomplete ({item.DownloadedBytes}/{item.TotalBytes.Value} bytes).");
            }
        }
    }

    private async Task WorkerLoopAsync(
        DownloadItem item,
        List<DownloadSegment> activeSegments,
        SafeFileHandle fileHandle,
        object segLock,
        Dictionary<int, long> liveBuffered,
        SpeedTracker speedTracker,
        CancellationTokenSource linkedCts)
    {
        var ct = linkedCts.Token;

        while (!ct.IsCancellationRequested)
        {
            var segment = AcquireOrSplitSegment(activeSegments, segLock);
            if (segment is null)
                return;

            await ExecuteSegmentWithRetriesAsync(item, segment, fileHandle, segLock, liveBuffered, speedTracker, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Claims a Pending segment, or dynamically splits the largest remaining Active segment in half (IDM-style).
    /// </summary>
    private static DownloadSegment? AcquireOrSplitSegment(List<DownloadSegment> activeSegments, object segLock)
    {
        lock (segLock)
        {
            var pending = activeSegments.FirstOrDefault(s => s.State == SegmentState.Pending && s.RemainingBytes > 0);
            if (pending is not null)
            {
                pending.State = SegmentState.Active;
                return pending;
            }

            DownloadSegment? largest = null;
            long largestRemaining = 0;

            foreach (var seg in activeSegments)
            {
                if (seg.State == SegmentState.Active && seg.EndOffset >= 0)
                {
                    var rem = seg.RemainingBytes;
                    if (rem >= MinDynamicSplitBytes && rem > largestRemaining)
                    {
                        largest = seg;
                        largestRemaining = rem;
                    }
                }
            }

            if (largest is null)
                return null;

            var splitOffset = largest.CurrentOffset + (largestRemaining / 2);
            if (splitOffset <= largest.CurrentOffset || splitOffset > largest.EndOffset)
                return null;

            var oldEnd = largest.EndOffset;
            largest.EndOffset = splitOffset - 1;

            var newSeg = new DownloadSegment
            {
                Index = activeSegments.Count,
                StartOffset = splitOffset,
                EndOffset = oldEnd,
                DownloadedBytes = 0,
                State = SegmentState.Active
            };
            activeSegments.Add(newSeg);
            return newSeg;
        }
    }

    private async Task ExecuteSegmentWithRetriesAsync(
        DownloadItem item,
        DownloadSegment segment,
        SafeFileHandle fileHandle,
        object segLock,
        Dictionary<int, long> liveBuffered,
        SpeedTracker speedTracker,
        CancellationToken ct)
    {
        // Per-worker 512 KB coalescing buffer dramatically cuts NTFS IOPS & Defender minifilter overhead
        var writeBuf = new byte[WriteCoalesceSize];
        int attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            long reqStart;
            long reqEnd;
            lock (segLock)
            {
                if (segment.RemainingBytes <= 0)
                {
                    segment.State = SegmentState.Completed;
                    return;
                }
                reqStart = segment.CurrentOffset;
                reqEnd = segment.EndOffset;
            }

            int buffered = 0;

            async Task FlushWriteBufferAsync()
            {
                if (buffered <= 0) return;

                int bytesToCommit;
                long writeOffset;
                lock (segLock)
                {
                    var remainingNow = segment.RemainingBytes;
                    if (remainingNow <= 0)
                    {
                        buffered = 0;
                        liveBuffered[segment.Index] = 0;
                        return;
                    }
                    bytesToCommit = (int)Math.Min(buffered, remainingNow);
                    writeOffset = segment.CurrentOffset;
                    segment.DownloadedBytes += bytesToCommit;
                    liveBuffered[segment.Index] = 0;
                }

                try
                {
                    await RandomAccess.WriteAsync(fileHandle, writeBuf.AsMemory(0, bytesToCommit), writeOffset, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    lock (segLock)
                    {
                        segment.DownloadedBytes -= bytesToCommit;
                    }
                    throw;
                }
                finally
                {
                    buffered = 0;
                }
            }

            try
            {
                using var req = CreateRequest(HttpMethod.Get, item.FinalUrl ?? item.Url, item.Headers);
                req.Headers.Range = new RangeHeaderValue(reqStart, reqEnd);

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    throw new HttpRequestException($"Server throttled ({(int)resp.StatusCode})", null, resp.StatusCode);
                }

                if (resp.StatusCode != HttpStatusCode.PartialContent && !(reqStart == 0 && resp.IsSuccessStatusCode))
                {
                    resp.EnsureSuccessStatusCode();
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                attempt = 0;

                while (true)
                {
                    long remainingUnbuffered;
                    lock (segLock)
                    {
                        remainingUnbuffered = segment.RemainingBytes - buffered;
                        if (remainingUnbuffered <= 0)
                            break;
                    }

                    int spaceLeft = writeBuf.Length - buffered;
                    if (spaceLeft <= 0)
                    {
                        await FlushWriteBufferAsync().ConfigureAwait(false);
                        continue;
                    }

                    int toRead = (int)Math.Min(Math.Min(ReadBufferSize, spaceLeft), remainingUnbuffered);
                    int read = await stream.ReadAsync(writeBuf.AsMemory(buffered, toRead), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    await _rateLimiter.ThrottleAsync(read, ct).ConfigureAwait(false);

                    buffered += read;
                    speedTracker.AddBytes(read);

                    bool shouldFlush;
                    lock (segLock)
                    {
                        var maxAllowed = segment.RemainingBytes;
                        if (buffered > maxAllowed)
                            buffered = (int)Math.Max(0, maxAllowed);
                        liveBuffered[segment.Index] = buffered;
                        shouldFlush = buffered >= WriteCoalesceSize || buffered >= maxAllowed;
                    }

                    if (shouldFlush)
                    {
                        await FlushWriteBufferAsync().ConfigureAwait(false);
                    }
                }

                await FlushWriteBufferAsync().ConfigureAwait(false);

                lock (segLock)
                {
                    if (segment.RemainingBytes <= 0)
                    {
                        segment.State = SegmentState.Completed;
                        liveBuffered.Remove(segment.Index);
                        return;
                    }
                }
                throw new IOException("Remote server closed segment stream prematurely.");
            }
            catch (OperationCanceledException)
            {
                // Persist whatever bytes were already downloaded in RAM before pausing
                try { await FlushWriteBufferAsync().ConfigureAwait(false); } catch { }
                lock (segLock)
                {
                    liveBuffered.Remove(segment.Index);
                    if (segment.State == SegmentState.Active)
                        segment.State = SegmentState.Pending;
                }
                throw;
            }
            catch (Exception) when (attempt < MaxRetriesPerSegment)
            {
                try { await FlushWriteBufferAsync().ConfigureAwait(false); } catch { }
                attempt++;
                var backoffMs = Math.Min(8000, 400 * (1 << (attempt - 1)));
                await Task.Delay(backoffMs, ct).ConfigureAwait(false);
            }
            catch
            {
                try { await FlushWriteBufferAsync().ConfigureAwait(false); } catch { }
                lock (segLock)
                {
                    liveBuffered.Remove(segment.Index);
                    segment.State = SegmentState.Failed;
                }
                throw;
            }
        }
    }

    private static void EmitSnapshot(
        long? totalBytes,
        List<DownloadSegment> activeSegments,
        object segLock,
        Dictionary<int, long> liveBuffered,
        SpeedTracker speedTracker,
        Action<DownloadProgressSnapshot> onProgress)
    {
        long downloaded = 0;
        int activeCount = 0;
        List<DownloadSegment> cloned;
        lock (segLock)
        {
            cloned = new List<DownloadSegment>(activeSegments.Count);
            foreach (var s in activeSegments)
            {
                var c = s.Clone();
                if (liveBuffered.TryGetValue(s.Index, out var buf) && buf > 0)
                {
                    var maxLen = c.TotalLength;
                    c.DownloadedBytes = maxLen >= 0
                        ? Math.Min(maxLen, c.DownloadedBytes + buf)
                        : c.DownloadedBytes + buf;
                }
                downloaded += c.DownloadedBytes;
                if (c.State == SegmentState.Active) activeCount++;
                cloned.Add(c);
            }
        }

        var speed = speedTracker.GetSpeedBytesPerSec();
        double? eta = totalBytes.HasValue && speed > 1
            ? Math.Max(0, (totalBytes.Value - downloaded) / speed)
            : null;

        onProgress(new DownloadProgressSnapshot(
            downloaded,
            totalBytes,
            speed,
            eta,
            cloned,
            activeCount > 0 ? $"{activeCount} active connection{(activeCount == 1 ? "" : "s")}" : null));
    }

    private static List<DownloadSegment> BuildInitialSegments(long? totalBytes, bool supportsRange, int maxConnections)
    {
        if (!supportsRange || totalBytes is null or <= 0)
        {
            return
            [
                new DownloadSegment
                {
                    Index = 0,
                    StartOffset = 0,
                    EndOffset = totalBytes.HasValue ? totalBytes.Value - 1 : -1,
                    State = SegmentState.Pending
                }
            ];
        }

        var count = Math.Clamp(maxConnections, 1, 32);
        var maxUseful = (int)Math.Max(1, totalBytes.Value / MinInitialSegmentBytes);
        count = Math.Min(count, maxUseful);

        var segments = new List<DownloadSegment>(count);
        var chunkSize = totalBytes.Value / count;
        long cursor = 0;

        for (int i = 0; i < count; i++)
        {
            var end = (i == count - 1) ? totalBytes.Value - 1 : cursor + chunkSize - 1;
            segments.Add(new DownloadSegment
            {
                Index = i,
                StartOffset = cursor,
                EndOffset = end,
                State = SegmentState.Pending
            });
            cursor = end + 1;
        }

        return segments;
    }

    private static bool IsValidatorCompatible(string? oldEtag, string? newEtag, DateTimeOffset? oldMod, DateTimeOffset? newMod)
    {
        if (!string.IsNullOrEmpty(oldEtag) && !string.IsNullOrEmpty(newEtag))
            return string.Equals(oldEtag, newEtag, StringComparison.Ordinal);

        if (oldMod.HasValue && newMod.HasValue)
            return oldMod.Value == newMod.Value;

        return true;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, IDictionary<string, string>? headers)
    {
        var req = new HttpRequestMessage(method, url);
        bool hasUserAgent = false;

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                    continue;
                if (key.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    hasUserAgent = true;

                req.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (!hasUserAgent)
        {
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DownloadDude/1.0");
        }

        return req;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    private sealed class SpeedTracker
    {
        private readonly object _lock = new();
        private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
        private long _windowBytes;
        private static readonly double WindowSeconds = 2.0;

        public void AddBytes(long bytes)
        {
            var now = Stopwatch.GetTimestamp();
            lock (_lock)
            {
                _samples.Enqueue((now, bytes));
                _windowBytes += bytes;
                Prune(now);
            }
        }

        public double GetSpeedBytesPerSec()
        {
            var now = Stopwatch.GetTimestamp();
            lock (_lock)
            {
                Prune(now);
                if (_samples.Count == 0 || _windowBytes == 0)
                    return 0;

                var oldest = _samples.Peek().Timestamp;
                var span = Math.Max(0.25, Stopwatch.GetElapsedTime(oldest, now).TotalSeconds);
                return _windowBytes / span;
            }
        }

        private void Prune(long now)
        {
            while (_samples.Count > 0 && Stopwatch.GetElapsedTime(_samples.Peek().Timestamp, now).TotalSeconds > WindowSeconds)
            {
                var removed = _samples.Dequeue();
                _windowBytes -= removed.Bytes;
            }
        }
    }
}
