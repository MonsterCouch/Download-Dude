using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DownloadDude.Core.Engine;
using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;
using DownloadDude.Core.Storage;
using Xunit;

namespace DownloadDude.Core.Tests;

public sealed class CoreEngineTests : IDisposable
{
    private readonly string _tempDir;

    public CoreEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"DownloadDudeTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task SegmentedDownload_WithDynamicSplitting_MatchesByteForByte()
    {
        // 8 MB deterministic payload so initial 6 segments (~1.33 MB each) exceed dynamic split threshold
        var payload = CreateDeterministicPayload(8 * 1024 * 1024);
        var expectedHash = SHA256.HashData(payload);

        // Make the first segment slower so idle workers dynamically split it!
        using var handler = new SimulatedHttpHandler(payload, supportsRange: true, slowFirstRangeMs: 25);
        using var http = new HttpClient(handler);
        using var downloader = new SegmentedHttpDownloader(new TokenBucketRateLimiter(0), http);

        var item = new DownloadItem
        {
            Url = "https://test.local/bigfile.bin",
            FileName = "bigfile.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 6
        };

        await downloader.DownloadAsync(item, _ => { }, CancellationToken.None);

        Assert.True(File.Exists(item.FullPath));
        var downloaded = await File.ReadAllBytesAsync(item.FullPath);
        Assert.Equal(payload.Length, downloaded.Length);
        Assert.Equal(expectedHash, SHA256.HashData(downloaded));
        // Should have dynamically split beyond initial 6 segments because segment 0 was slow
        Assert.True(item.Segments.Count > 6, $"Expected dynamic splitting (>6 segments), got {item.Segments.Count}");
    }

    [Fact]
    public async Task PauseAndResume_PreservesExactIntegrity()
    {
        var payload = CreateDeterministicPayload(3 * 1024 * 1024);
        var expectedHash = SHA256.HashData(payload);

        using var handler = new SimulatedHttpHandler(payload, supportsRange: true, perChunkDelayMs: 6);
        using var http = new HttpClient(handler);
        using var downloader = new SegmentedHttpDownloader(new TokenBucketRateLimiter(0), http);

        var item = new DownloadItem
        {
            Url = "https://test.local/resume.bin",
            FileName = "resume.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 4
        };

        using var pauseCts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await downloader.DownloadAsync(item, snap =>
            {
                if (snap.DownloadedBytes >= 512 * 1024)
                    pauseCts.Cancel();
            }, pauseCts.Token);
        });

        Assert.True(item.DownloadedBytes > 0 && item.DownloadedBytes < payload.Length);

        // Resume with no delay
        handler.PerChunkDelayMs = 0;
        await downloader.DownloadAsync(item, _ => { }, CancellationToken.None);

        var downloaded = await File.ReadAllBytesAsync(item.FullPath);
        Assert.Equal(payload.Length, downloaded.Length);
        Assert.Equal(expectedHash, SHA256.HashData(downloaded));
    }

    [Fact]
    public async Task ETagChange_OnResume_ResetsAndDownloadsNewContent()
    {
        var payloadV1 = CreateDeterministicPayload(2 * 1024 * 1024, seed: 11);
        var payloadV2 = CreateDeterministicPayload(2 * 1024 * 1024, seed: 99);

        using var handler = new SimulatedHttpHandler(payloadV1, supportsRange: true, perChunkDelayMs: 5) { ETag = "\"v1\"" };
        using var http = new HttpClient(handler);
        using var downloader = new SegmentedHttpDownloader(new TokenBucketRateLimiter(0), http);

        var item = new DownloadItem
        {
            Url = "https://test.local/evolving.bin",
            FileName = "evolving.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 4
        };

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await downloader.DownloadAsync(item, snap =>
            {
                if (snap.DownloadedBytes >= 256 * 1024) cts.Cancel();
            }, cts.Token);
        });

        // Swap payload and ETag on server
        handler.ReplacePayload(payloadV2, "\"v2\"");
        handler.PerChunkDelayMs = 0;

        await downloader.DownloadAsync(item, _ => { }, CancellationToken.None);

        var downloaded = await File.ReadAllBytesAsync(item.FullPath);
        Assert.Equal(SHA256.HashData(payloadV2), SHA256.HashData(downloaded));
    }

    [Fact]
    public async Task SingleStreamFallback_WhenRangeNotSupported_Succeeds()
    {
        var payload = CreateDeterministicPayload(1024 * 1024);
        using var handler = new SimulatedHttpHandler(payload, supportsRange: false);
        using var http = new HttpClient(handler);
        using var downloader = new SegmentedHttpDownloader(new TokenBucketRateLimiter(0), http);

        var item = new DownloadItem
        {
            Url = "https://test.local/nostreamrange.dat",
            FileName = "nostreamrange.dat",
            SaveDirectory = _tempDir,
            MaxConnections = 8
        };

        await downloader.DownloadAsync(item, _ => { }, CancellationToken.None);

        Assert.False(item.SupportsRange);
        Assert.Single(item.Segments);
        var downloaded = await File.ReadAllBytesAsync(item.FullPath);
        Assert.Equal(SHA256.HashData(payload), SHA256.HashData(downloaded));
    }

    [Fact]
    public async Task RepositoryAndManager_PersistAndCompleteDownload()
    {
        var payload = CreateDeterministicPayload(2 * 1024 * 1024);
        using var handler = new SimulatedHttpHandler(payload, supportsRange: true);
        using var http = new HttpClient(handler);
        var dbPath = Path.Combine(_tempDir, "state.db");

        using var manager = new DownloadManagerService(dbPath, http);
        await manager.InitializeAsync();
        await manager.UpdateSettingsAsync(new AppSettings
        {
            DefaultDownloadDirectory = _tempDir,
            AutoCategorizeFolders = false,
            MaxConnectionsPerDownload = 4,
            MaxConcurrentDownloads = 2
        });

        var tcs = new TaskCompletionSource<DownloadItem>();
        manager.ItemUpdated += updated =>
        {
            if (updated.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                tcs.TrySetResult(updated);
        };

        var added = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = "https://test.local/archive.zip",
            FileName = "archive.zip"
        });

        var completed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal("Compressed", completed.Category);
        Assert.Equal(SHA256.HashData(payload), SHA256.HashData(await File.ReadAllBytesAsync(completed.FullPath)));

        // Reload from SQLite in a fresh repository to prove persistence
        using var repo = new DownloadRepository(dbPath);
        var persisted = await repo.LoadAllDownloadsAsync();
        Assert.Contains(persisted, i => i.Id == added.Id && i.Status == DownloadStatus.Completed);
    }

    [Fact]
    public async Task NamedPipeIpc_RoundTripsMessage()
    {
        using var server = new NamedPipeIpcServer(req =>
            Task.FromResult(new IpcResponse { Ok = true, Message = $"echo:{req.Action}:{req.Url}" }));
        server.Start();

        await Task.Delay(50);
        var resp = await NamedPipeIpcClient.SendAsync(new IpcRequest
        {
            Action = "add_download",
            Url = "https://example.com/file.zip"
        });

        Assert.True(resp.Ok);
        Assert.Equal("echo:add_download:https://example.com/file.zip", resp.Message);
    }

    [Fact]
    public async Task ManagerSegmentedDownload_OverMultipleProgressTicks_ContinuouslyAdvancesAndCompletes()
    {
        // Regression test for the bug where HandleProgress replaced item.Segments with a cloned snapshot
        // after the first 150ms tick, freezing all progress meters and breaking completion!
        var payload = CreateDeterministicPayload(3 * 1024 * 1024);
        var expectedHash = SHA256.HashData(payload);
        using var handler = new SimulatedHttpHandler(payload, supportsRange: true, perChunkDelayMs: 35);
        using var http = new HttpClient(handler);
        var dbPath = Path.Combine(_tempDir, "progress_regression.db");

        using var manager = new DownloadManagerService(dbPath, http);
        await manager.InitializeAsync();
        await manager.UpdateSettingsAsync(new AppSettings
        {
            DefaultDownloadDirectory = _tempDir,
            AutoCategorizeFolders = false,
            MaxConnectionsPerDownload = 6,
            MaxConcurrentDownloads = 2
        });

        var observedBytes = new List<long>();
        var doneTcs = new TaskCompletionSource<DownloadItem>();
        manager.ItemUpdated += snap =>
        {
            if (snap.Status == DownloadStatus.Downloading && snap.DownloadedBytes > 0)
            {
                lock (observedBytes)
                {
                    if (observedBytes.Count == 0 || observedBytes[^1] != snap.DownloadedBytes)
                        observedBytes.Add(snap.DownloadedBytes);
                }
            }
            if (snap.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                doneTcs.TrySetResult(snap);
        };

        var added = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = "https://test.local/model.gguf",
            FileName = "model.gguf"
        });

        var completed = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.True(observedBytes.Count >= 3, $"Expected >=3 distinct live progress ticks, got {observedBytes.Count}");
        Assert.True(observedBytes[^1] > observedBytes[0], "Progress bytes must advance past the first 150ms tick");
        Assert.False(File.Exists(SegmentedHttpDownloader.GetWorkingPath(completed)), ".ddpart file should be renamed on completion");
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(completed.FullPath)));
    }

    [Fact]
    public void SparseAllocation_Large24GBHighOffsetWrite_CompletesInstantlyWithoutZeroFill()
    {
        if (!OperatingSystem.IsWindows()) return;

        var sparsePath = Path.Combine(_tempDir, "virtual_24gb.ddpart");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using (var handle = File.OpenHandle(sparsePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous))
        {
            bool sparseOk = SparseFileHelper.TrySetSparse(handle, enable: true);
            Assert.True(sparseOk, "Expected NTFS sparse file support on Windows drive");

            const long size24Gb = 24L * 1024 * 1024 * 1024;
            const long highOffset = 21L * 1024 * 1024 * 1024;
            RandomAccess.SetLength(handle, size24Gb);
            RandomAccess.Write(handle, new byte[65536], highOffset);
        }

        sw.Stop();
        File.Delete(sparsePath);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Sparse high-offset write took {sw.ElapsedMilliseconds}ms (expected instant, no zero-fill!)");
    }

    [Fact]
    public void AppLogger_WritesAndReadsRecentEntries_WithoutLocking()
    {
        var logDir = Path.Combine(_tempDir, "logs");
        DownloadDude.Core.Utilities.AppLogger.Configure("testlog", logDir);
        DownloadDude.Core.Utilities.AppLogger.Info("Test", "Hello DownloadDude log");
        DownloadDude.Core.Utilities.AppLogger.Error("Test", "Sample error", new InvalidOperationException("boom"));

        var recent = DownloadDude.Core.Utilities.AppLogger.ReadRecentLines(50);
        Assert.Contains("Hello DownloadDude log", recent);
        Assert.Contains("InvalidOperationException: boom", recent);
    }

    private static byte[] CreateDeterministicPayload(int size, int seed = 42)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private sealed class SimulatedHttpHandler : HttpMessageHandler
    {
        private byte[] _payload;
        private readonly bool _supportsRange;
        private readonly int _slowFirstRangeMs;
        public int PerChunkDelayMs { get; set; }
        public string ETag { get; set; } = "\"test-etag-1\"";

        public SimulatedHttpHandler(byte[] payload, bool supportsRange, int perChunkDelayMs = 0, int slowFirstRangeMs = 0)
        {
            _payload = payload;
            _supportsRange = supportsRange;
            PerChunkDelayMs = perChunkDelayMs;
            _slowFirstRangeMs = slowFirstRangeMs;
        }

        public void ReplacePayload(byte[] newPayload, string newEtag)
        {
            _payload = newPayload;
            ETag = newEtag;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent([])
                };
                head.Content.Headers.ContentLength = _payload.Length;
                head.Headers.ETag = new EntityTagHeaderValue(ETag);
                if (_supportsRange)
                    head.Headers.AcceptRanges.Add("bytes");
                return Task.FromResult(head);
            }

            if (_supportsRange && request.Headers.Range is { Ranges.Count: > 0 })
            {
                var range = request.Headers.Range.Ranges.First();
                var from = range.From ?? 0;
                var to = range.To ?? (_payload.Length - 1);
                to = Math.Min(to, _payload.Length - 1);
                var len = (int)(to - from + 1);
                var delay = (from == 0 && len > 1 && _slowFirstRangeMs > 0) ? _slowFirstRangeMs : PerChunkDelayMs;

                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = new StreamContent(new ThrottledMemoryStream(_payload, (int)from, len, delay))
                };
                resp.Headers.ETag = new EntityTagHeaderValue(ETag);
                resp.Headers.AcceptRanges.Add("bytes");
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, _payload.Length);
                resp.Content.Headers.ContentLength = len;
                return Task.FromResult(resp);
            }

            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(new ThrottledMemoryStream(_payload, 0, _payload.Length, PerChunkDelayMs))
            };
            full.Headers.ETag = new EntityTagHeaderValue(ETag);
            full.Content.Headers.ContentLength = _payload.Length;
            return Task.FromResult(full);
        }
    }

    private sealed class ThrottledMemoryStream(byte[] source, int start, int length, int delayMs) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= length) return 0;
            if (delayMs > 0)
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);

            var chunk = Math.Min(Math.Min(buffer.Length, 32 * 1024), length - _pos);
            source.AsMemory(start + _pos, chunk).CopyTo(buffer);
            _pos += chunk;
            return chunk;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
