using System.Net;
using System.Text;
using DownloadDude.Core.Engine;
using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;
using Xunit;

namespace DownloadDude.Core.Tests;

public sealed class BatchAndGrabberTests : IDisposable
{
    private readonly string _tempDir;

    public BatchAndGrabberTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"DownloadDudeBatchTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void BatchExpander_NumbersWithZeroPaddingAndStep_ExpandsCorrectly()
    {
        var urls = BatchUrlExpander.ExpandPattern(new BatchPatternOptions
        {
            PatternUrl = "https://cdn.example.com/photos/pic_*.jpg",
            Mode = BatchWildcardMode.Numbers,
            NumberFrom = 1,
            NumberTo = 7,
            NumberStep = 2,
            ZeroPadWidth = 3
        });

        Assert.Equal(
        [
            "https://cdn.example.com/photos/pic_001.jpg",
            "https://cdn.example.com/photos/pic_003.jpg",
            "https://cdn.example.com/photos/pic_005.jpg",
            "https://cdn.example.com/photos/pic_007.jpg"
        ], urls);
    }

    [Fact]
    public void BatchExpander_LettersAndInlineRanges_ExpandCorrectly()
    {
        var letterUrls = BatchUrlExpander.ExpandPattern(new BatchPatternOptions
        {
            PatternUrl = "https://example.com/vol_*.zip",
            Mode = BatchWildcardMode.Letters,
            LetterFrom = 'a',
            LetterTo = 'd'
        });

        Assert.Equal(
        [
            "https://example.com/vol_a.zip",
            "https://example.com/vol_b.zip",
            "https://example.com/vol_c.zip",
            "https://example.com/vol_d.zip"
        ], letterUrls);

        var inlineUrls = BatchUrlExpander.ExpandPattern(new BatchPatternOptions
        {
            PatternUrl = "https://example.com/ep_[01-05:2].mp4"
        });

        Assert.Equal(
        [
            "https://example.com/ep_01.mp4",
            "https://example.com/ep_03.mp4",
            "https://example.com/ep_05.mp4"
        ], inlineUrls);
    }

    [Fact]
    public void BatchExpander_Ef2ExportAndImport_PreservesHeadersAndFilenames()
    {
        var items = new[]
        {
            new DownloadItem
            {
                Url = "https://files.example.com/a.zip",
                FileName = "custom_a.zip",
                Headers = new Dictionary<string, string>
                {
                    ["Referer"] = "https://files.example.com/index.html",
                    ["Cookie"] = "sid=abc123"
                }
            },
            new DownloadItem
            {
                Url = "https://files.example.com/b.pdf",
                FileName = "guide.pdf"
            }
        };

        var ef2 = BatchUrlExpander.ExportToEf2(items);
        var parsed = BatchUrlExpander.ParseUrlListOrEf2(ef2);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("https://files.example.com/a.zip", parsed[0].Url);
        Assert.Equal("custom_a.zip", parsed[0].SuggestedFileName);
        Assert.Equal("https://files.example.com/index.html", parsed[0].Referrer);
        Assert.Equal("sid=abc123", parsed[0].Headers!["Cookie"]);
        Assert.Equal("guide.pdf", parsed[1].SuggestedFileName);
    }

    [Fact]
    public async Task SiteGrabber_MultiDepthCrawl_RespectsDepthTemplateAndExternalAssets()
    {
        var pages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://site.test/"] = """
                <html><body>
                    <img src="/img/hero.png" />
                    <img srcset="https://cdn.other.test/pic_hd.webp 2x" />
                    <a href="/docs/manual.pdf">Manual</a>
                    <a href="/gallery/page2.html">Next Page</a>
                    <a href="https://external.test/offsite.html">Offsite</a>
                </body></html>
                """,
            ["https://site.test/gallery/page2.html"] = """
                <html><body>
                    <img src="photo2.jpg" />
                    <a href="/archives/pack.zip">Pack</a>
                    <a href="/gallery/deep/page3.html">Too Deep</a>
                </body></html>
                """,
            ["https://site.test/gallery/deep/page3.html"] = """
                <html><body>
                    <img src="secret_depth2.png" />
                </body></html>
                """
        };

        using var handler = new FakeSiteHandler(pages);
        using var http = new HttpClient(handler);
        using var grabber = new SiteGrabberEngine(http);

        // Crawl depth 1, Images template, include external CDN assets
        var images = await grabber.CrawlAsync(new SiteGrabberOptions
        {
            StartUrl = "https://site.test/",
            Template = GrabberTemplate.Images,
            MaxDepth = 1,
            SameDomainOnly = true,
            IncludeExternalAssets = true
        }, null, null, CancellationToken.None);

        var imageUrls = images.Select(i => i.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("https://site.test/img/hero.png", imageUrls);
        Assert.Contains("https://cdn.other.test/pic_hd.webp", imageUrls);
        Assert.Contains("https://site.test/gallery/photo2.jpg", imageUrls);
        Assert.DoesNotContain("https://site.test/gallery/deep/secret_depth2.png", imageUrls); // depth 2 excluded
        Assert.DoesNotContain("https://site.test/docs/manual.pdf", imageUrls); // non-image excluded

        // Verify mirrored relative subdir computation
        var photo2 = images.Single(i => i.FileName == "photo2.jpg");
        Assert.Equal(Path.Combine("site.test", "gallery"), photo2.RelativeSubdirectory);

        // Custom extension template (.pdf; .zip) at depth 1
        var custom = await grabber.CrawlAsync(new SiteGrabberOptions
        {
            StartUrl = "https://site.test/",
            Template = GrabberTemplate.Custom,
            CustomExtensions = "*.pdf; .zip",
            MaxDepth = 1
        }, null, null, CancellationToken.None);

        Assert.Equal(2, custom.Count);
        Assert.Contains(custom, f => f.FileName == "manual.pdf");
        Assert.Contains(custom, f => f.FileName == "pack.zip");
    }

    [Fact]
    public async Task CustomQueue_PausedBatchStartsAndCompletesOnStartQueue()
    {
        var payload = Encoding.UTF8.GetBytes("hello downloaddude batch payload");
        using var handler = new StaticPayloadHandler(payload);
        using var http = new HttpClient(handler);
        var dbPath = Path.Combine(_tempDir, "queue.db");

        using var manager = new DownloadManagerService(dbPath, http);
        await manager.InitializeAsync();
        await manager.UpdateSettingsAsync(new AppSettings
        {
            DefaultDownloadDirectory = _tempDir,
            AutoCategorizeFolders = false,
            MaxConcurrentDownloads = 4
        });

        var customQueue = await manager.CreateQueueAsync("Nightly Batch", maxConcurrent: 2);
        Assert.False(customQueue.IsRunning);

        var requests = Enumerable.Range(1, 3).Select(i => new DownloadRequest
        {
            Url = $"https://batch.test/file_{i}.txt",
            FileName = $"file_{i}.txt",
            QueueId = customQueue.Id,
            StartImmediately = false
        });

        var items = await manager.EnqueueBatchAsync(requests);
        Assert.All(items, i => Assert.Equal(DownloadStatus.Paused, i.Status));

        var doneTcs = new TaskCompletionSource<DownloadQueue>();
        manager.QueueCompleted += q =>
        {
            if (q.Id == customQueue.Id) doneTcs.TrySetResult(q);
        };

        await manager.StartQueueAsync(customQueue.Id);
        var finishedQueue = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(customQueue.Id, finishedQueue.Id);

        foreach (var item in items)
        {
            var latest = manager.GetDownload(item.Id);
            Assert.NotNull(latest);
            Assert.Equal(DownloadStatus.Completed, latest!.Status);
            Assert.Equal(payload, await File.ReadAllBytesAsync(latest.FullPath));
        }
    }

    private sealed class FakeSiteHandler(Dictionary<string, string> pages) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (pages.TryGetValue(url, out var html))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(html, Encoding.UTF8, "text/html")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }

    private sealed class StaticPayloadHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = request.Method == HttpMethod.Head ? new ByteArrayContent([]) : new ByteArrayContent(data)
            };
            resp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(resp);
        }
    }
}
