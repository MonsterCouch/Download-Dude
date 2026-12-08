using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using DownloadDude.Core.Models;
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
    private const long MinDynamicSplitBytes = 512 * 1024; // 512 KB minimum remaining to split
    private const long MinInitialSegmentBytes = 256 * 1024; // 256 KB minimum per initial segment
    private const int ReadBufferSize = 64 * 1024; // 64 KB read chunks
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

                // Some servers omit Accept-Ranges on HEAD or return ContentLength only on Range GET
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
        var probe = await ProbeAsync(item.FinalUrl ?? item.Url, item.Headers, ct).ConfigureAwait(false);
        item.FinalUrl = probe.FinalUrl;

        // Determine if an existing paused download can safely resume
        bool canResume = item.Segments.Count > 0
            && File.Exists(item.FullPath)
            && probe.SupportsRange
            && probe.TotalBytes.HasValue
            && item.TotalBytes == probe.TotalBytes
            && IsValidatorCompatible(item.ETag, probe.ETag, item.LastModified, probe.LastModified);

        if (!canResume)
        {
            item.TotalBytes = probe.TotalBytes;
            item.SupportsRange = probe.SupportsRange;
            item.ETag = probe.ETag;
            item.LastModified = probe.LastModified;
            item.DownloadedBytes = 0;
            item.Segments = BuildInitialSegments(probe.TotalBytes, probe.SupportsRange, item.MaxConnections);
        }
        else
        {
            // Normalize previously active/failed segments back to Pending for resume
            foreach (var seg in item.Segments)
            {
                if (seg.EndOffset >= 0 && seg.RemainingBytes <= 0)
                    seg.State = SegmentState.Completed;
                else
                    seg.State = SegmentState.Pending;
            }
            item.DownloadedBytes = item.Segments.Sum(s => s.DownloadedBytes);
        }

        Directory.CreateDirectory(item.SaveDirectory);

        using SafeFileHandle fileHandle = File.OpenHandle(
            item.FullPath,
            canResume ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        if (item.TotalBytes is > 0 && !canResume)
        {
            RandomAccess.SetLength(fileHandle, item.TotalBytes.Value);
        }

        if (!item.SupportsRange || item.TotalBytes is null or <= 0)
        {
            await DownloadSingleStreamAsync(item, fileHandle, onProgress, ct).ConfigureAwait(false);
            return;
        }

        await DownloadSegmentedAsync(item, fileHandle, onProgress, ct).ConfigureAwait(false);
    }

    private async Task DownloadSingleStreamAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        Action<DownloadProgressSnapshot> onProgress,
        CancellationToken ct)
    {
        var seg = item.Segments.FirstOrDefault() ?? new DownloadSegment { Index = 0, StartOffset = 0, EndOffset = item.TotalBytes.HasValue ? item.TotalBytes.Value - 1 : -1 };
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
        var buffer = new byte[ReadBufferSize];
        long offset = 0;
        var speedTracker = new SpeedTracker();
        var lastReport = Stopwatch.GetTimestamp();

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;

            await _rateLimiter.ThrottleAsync(read, ct).ConfigureAwait(false);
            await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), offset, ct).ConfigureAwait(false);

            offset += read;
            seg.DownloadedBytes = offset;
            item.DownloadedBytes = offset;
            speedTracker.AddBytes(read);

            if (Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 150)
            {
                lastReport = Stopwatch.GetTimestamp();
                var speed = speedTracker.GetSpeedBytesPerSec();
                double? eta = item.TotalBytes.HasValue && speed > 1
                    ? Math.Max(0, (item.TotalBytes.Value - offset) / speed)
                    : null;
                onProgress(new DownloadProgressSnapshot(
                    offset,
                    item.TotalBytes,
                    speed,
                    eta,
                    [seg.Clone()],
                    "Single stream"));
            }
        }

        seg.State = SegmentState.Completed;
        if (!item.TotalBytes.HasValue)
        {
            item.TotalBytes = offset;
            seg.EndOffset = offset > 0 ? offset - 1 : 0;
        }

        onProgress(new DownloadProgressSnapshot(offset, item.TotalBytes, 0, 0, [seg.Clone()], "Completed"));
    }

    private async Task DownloadSegmentedAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        Action<DownloadProgressSnapshot> onProgress,
        CancellationToken ct)
    {
        var segLock = new object();
        var maxWorkers = Math.Clamp(item.MaxConnections, 1, 32);
        var speedTracker = new SpeedTracker();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Background reporter timer so UI gets smooth, consistent updates
        using var reporterCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
        var reporterTask = Task.Run(async () =>
        {
            try
            {
                while (!reporterCts.IsCancellationRequested)
                {
                    await Task.Delay(150, reporterCts.Token).ConfigureAwait(false);
                    EmitSnapshot(item, segLock, speedTracker, onProgress);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on completion/cancel
            }
        }, CancellationToken.None);

        var workers = Enumerable.Range(0, maxWorkers)
            .Select(_ => Task.Run(() => WorkerLoopAsync(item, fileHandle, segLock, speedTracker, linkedCts), linkedCts.Token))
            .ToArray();

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            await reporterCts.CancelAsync().ConfigureAwait(false);
            await reporterTask.ConfigureAwait(false);
            EmitSnapshot(item, segLock, speedTracker, onProgress);
        }

        // Verify all bytes accounted for
        lock (segLock)
        {
            item.DownloadedBytes = item.Segments.Sum(s => s.DownloadedBytes);
            if (item.TotalBytes.HasValue && item.DownloadedBytes < item.TotalBytes.Value)
            {
                throw new IOException($"Download ended incomplete ({item.DownloadedBytes}/{item.TotalBytes.Value} bytes).");
            }
        }
    }

    private async Task WorkerLoopAsync(
        DownloadItem item,
        SafeFileHandle fileHandle,
        object segLock,
        SpeedTracker speedTracker,
        CancellationTokenSource linkedCts)
    {
        var ct = linkedCts.Token;

        while (!ct.IsCancellationRequested)
        {
            var segment = AcquireOrSplitSegment(item, segLock);
            if (segment is null)
                return;

            await ExecuteSegmentWithRetriesAsync(item, segment, fileHandle, segLock, speedTracker, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Claims a Pending segment, or dynamically splits the largest remaining Active segment in half (IDM-style).
    /// </summary>
    private static DownloadSegment? AcquireOrSplitSegment(DownloadItem item, object segLock)
    {
        lock (segLock)
        {
            var pending = item.Segments.FirstOrDefault(s => s.State == SegmentState.Pending && s.RemainingBytes > 0);
            if (pending is not null)
            {
                pending.State = SegmentState.Active;
                return pending;
            }

            // Dynamic split: steal the second half of the active segment with the most bytes left
            DownloadSegment? largest = null;
            long largestRemaining = 0;

            foreach (var seg in item.Segments)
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
                Index = item.Segments.Count,
                StartOffset = splitOffset,
                EndOffset = oldEnd,
                DownloadedBytes = 0,
                State = SegmentState.Active
            };
            item.Segments.Add(newSeg);
            return newSeg;
        }
    }

    private async Task ExecuteSegmentWithRetriesAsync(
        DownloadItem item,
        DownloadSegment segment,
        SafeFileHandle fileHandle,
        object segLock,
        SpeedTracker speedTracker,
        CancellationToken ct)
    {
        var buffer = new byte[ReadBufferSize];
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
                attempt = 0; // reset retry counter once stream opens

                while (true)
                {
                    long allowedToRead;
                    long writeOffset;
                    lock (segLock)
                    {
                        allowedToRead = segment.RemainingBytes;
                        writeOffset = segment.CurrentOffset;
                        if (allowedToRead <= 0)
                        {
                            segment.State = SegmentState.Completed;
                            return;
                        }
                    }

                    var toRead = (int)Math.Min(buffer.Length, allowedToRead);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    await _rateLimiter.ThrottleAsync(read, ct).ConfigureAwait(false);

                    // Re-check boundary in case another worker dynamically shrunk our EndOffset while reading
                    int bytesToCommit;
                    lock (segLock)
                    {
                        var remainingNow = segment.RemainingBytes;
                        if (remainingNow <= 0)
                        {
                            segment.State = SegmentState.Completed;
                            return;
                        }
                        bytesToCommit = (int)Math.Min(read, remainingNow);
                        writeOffset = segment.CurrentOffset;
                        segment.DownloadedBytes += bytesToCommit;
                    }

                    try
                    {
                        await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, bytesToCommit), writeOffset, CancellationToken.None)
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

                    speedTracker.AddBytes(bytesToCommit);

                    lock (segLock)
                    {
                        if (segment.RemainingBytes <= 0)
                        {
                            segment.State = SegmentState.Completed;
                            return;
                        }
                    }
                }

                // Stream closed before EndOffset reached — loop to resume from CurrentOffset if needed
                lock (segLock)
                {
                    if (segment.RemainingBytes <= 0)
                    {
                        segment.State = SegmentState.Completed;
                        return;
                    }
                }
                throw new IOException("Remote server closed segment stream prematurely.");
            }
            catch (OperationCanceledException)
            {
                lock (segLock)
                {
                    if (segment.State == SegmentState.Active)
                        segment.State = SegmentState.Pending;
                }
                throw;
            }
            catch (Exception) when (attempt < MaxRetriesPerSegment)
            {
                attempt++;
                var backoffMs = Math.Min(8000, 400 * (1 << (attempt - 1)));
                await Task.Delay(backoffMs, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (segLock)
                {
                    segment.State = SegmentState.Failed;
                }
                throw;
            }
        }
    }

    private static void EmitSnapshot(
        DownloadItem item,
        object segLock,
        SpeedTracker speedTracker,
        Action<DownloadProgressSnapshot> onProgress)
    {
        long downloaded;
        int activeCount;
        List<DownloadSegment> cloned;
        lock (segLock)
        {
            downloaded = item.Segments.Sum(s => s.DownloadedBytes);
            activeCount = item.Segments.Count(s => s.State == SegmentState.Active);
            cloned = item.Segments.Select(s => s.Clone()).ToList();
        }

        item.DownloadedBytes = downloaded;
        var speed = speedTracker.GetSpeedBytesPerSec();
        double? eta = item.TotalBytes.HasValue && speed > 1
            ? Math.Max(0, (item.TotalBytes.Value - downloaded) / speed)
            : null;

        onProgress(new DownloadProgressSnapshot(
            downloaded,
            item.TotalBytes,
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
