using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using DownloadDude.Core.Models;

namespace DownloadDude.Core.Engine;

public enum GrabberTemplate
{
    AllFiles,
    Images,
    Audio,
    Video,
    DocumentsAndArchives,
    Custom
}

public sealed class SiteGrabberOptions
{
    public required string StartUrl { get; init; }
    public GrabberTemplate Template { get; init; } = GrabberTemplate.AllFiles;
    public int MaxDepth { get; init; } = 1;
    public int MaxPagesToCrawl { get; init; } = 60;
    public int MaxConcurrency { get; init; } = 4;
    public bool SameDomainOnly { get; init; } = true;
    public bool IncludeExternalAssets { get; init; } = true;
    public bool PreserveFolderStructure { get; init; } = false;
    public string CustomExtensions { get; init; } = string.Empty; // e.g. ".pdf; .zip; .mp4"
    public string IncludeUrlContains { get; init; } = string.Empty;
    public string ExcludeUrlContains { get; init; } = string.Empty;
    public string? BasicAuthUsername { get; init; }
    public string? BasicAuthPassword { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class GrabbedFileItem
{
    public required string Url { get; init; }
    public required string FileName { get; init; }
    public required string Extension { get; init; }
    public required string Category { get; init; }
    public required string RelativeSubdirectory { get; init; }
    public required string SourcePageUrl { get; init; }
    public int Depth { get; init; }
    public long? ContentLength { get; set; }
}

public sealed record SiteGrabberProgress(
    int PagesCrawled,
    int PagesQueued,
    int FilesFound,
    string CurrentPageUrl);

/// <summary>
/// IDM-style multi-level Site Grabber crawler with depth limits, domain scoping,
/// asset/extension templates, and folder-structure mirroring.
/// </summary>
public sealed partial class SiteGrabberEngine : IDisposable
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".svg", ".bmp", ".ico", ".avif", ".tiff" };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma" };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".m4v", ".flv", ".m3u8", ".mpd" };

    private static readonly HashSet<string> DocArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".epub", ".txt", ".csv", ".zip", ".rar", ".7z", ".tar", ".gz", ".iso" };

    private static readonly HashSet<string> NonFilePageExts = new(StringComparer.OrdinalIgnoreCase)
        { "", ".html", ".htm", ".php", ".asp", ".aspx", ".jsp", ".cfm", ".shtml", ".xhtml" };

    private static readonly HashSet<string> IgnoredStaticNoiseExts = new(StringComparer.OrdinalIgnoreCase)
        { ".css", ".js", ".mjs", ".map", ".woff", ".woff2", ".ttf", ".eot", ".otf", ".json", ".xml", ".rss" };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SiteGrabberEngine(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            _ownsHttp = true;
        }
    }

    public async Task<List<GrabbedFileItem>> CrawlAsync(
        SiteGrabberOptions options,
        Action<GrabbedFileItem>? onFileFound,
        Action<SiteGrabberProgress>? onProgress,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(options.StartUrl.Trim(), UriKind.Absolute, out var startUri))
            throw new ArgumentException("Start URL must be a valid absolute http/https URL.");

        var allowedExts = ResolveAllowedExtensions(options);
        var visitedPages = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var discoveredFiles = new ConcurrentDictionary<string, GrabbedFileItem>(StringComparer.OrdinalIgnoreCase);
        var results = new ConcurrentBag<GrabbedFileItem>();

        var frontier = new ConcurrentQueue<(Uri PageUri, int Depth)>();
        frontier.Enqueue((startUri, 0));
        visitedPages.TryAdd(NormalizePageKey(startUri), 0);

        int pagesCrawled = 0;
        int maxPages = Math.Clamp(options.MaxPagesToCrawl, 1, 2000);
        int maxDepth = Math.Clamp(options.MaxDepth, 0, 5);
        int concurrency = Math.Clamp(options.MaxConcurrency, 1, 10);

        using var sem = new SemaphoreSlim(concurrency, concurrency);
        var inFlight = new ConcurrentBag<Task>();

        while (!ct.IsCancellationRequested)
        {
            bool startedAny = false;
            while (frontier.TryDequeue(out var next))
            {
                if (ct.IsCancellationRequested) break;
                if (Interlocked.Increment(ref pagesCrawled) > maxPages)
                {
                    Interlocked.Decrement(ref pagesCrawled);
                    break;
                }

                await sem.WaitAsync(ct).ConfigureAwait(false);
                startedAny = true;

                var task = Task.Run(async () =>
                {
                    try
                    {
                        onProgress?.Invoke(new SiteGrabberProgress(
                            Volatile.Read(ref pagesCrawled),
                            frontier.Count,
                            discoveredFiles.Count,
                            next.PageUri.ToString()));

                        var html = await FetchHtmlPageAsync(next.PageUri, options, ct).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(html))
                            return;

                        var extracted = ExtractUrlsFromHtml(html, next.PageUri);
                        foreach (var (uri, isAssetTag) in extracted)
                        {
                            if (ct.IsCancellationRequested) break;

                            var urlStr = uri.ToString();
                            var ext = GetCleanExtension(uri);
                            bool sameHost = IsSameSite(startUri, uri);

                            // Check if this URL qualifies as a downloadable target file
                            if (MatchesFileFilter(uri, ext, isAssetTag, sameHost, options, allowedExts))
                            {
                                if (!discoveredFiles.ContainsKey(urlStr))
                                {
                                    var fileName = CategoryResolver.ExtractFileNameFromUrl(urlStr);
                                    var relSub = ComputeRelativeSubdir(uri);
                                    var item = new GrabbedFileItem
                                    {
                                        Url = urlStr,
                                        FileName = fileName,
                                        Extension = ext,
                                        Category = CategoryResolver.ResolveCategory(fileName),
                                        RelativeSubdirectory = relSub,
                                        SourcePageUrl = next.PageUri.ToString(),
                                        Depth = next.Depth
                                    };

                                    if (discoveredFiles.TryAdd(urlStr, item))
                                    {
                                        results.Add(item);
                                        onFileFound?.Invoke(item);
                                    }
                                }
                            }

                            // Enqueue child HTML pages if within crawl depth & scope
                            if (!isAssetTag && next.Depth < maxDepth && NonFilePageExts.Contains(ext))
                            {
                                if (options.SameDomainOnly && !sameHost)
                                    continue;

                                var pageKey = NormalizePageKey(uri);
                                if (visitedPages.TryAdd(pageKey, 0))
                                {
                                    frontier.Enqueue((uri, next.Depth + 1));
                                }
                            }
                        }

                        onProgress?.Invoke(new SiteGrabberProgress(
                            Volatile.Read(ref pagesCrawled),
                            frontier.Count,
                            discoveredFiles.Count,
                            next.PageUri.ToString()));
                    }
                    catch (OperationCanceledException) { }
                    catch
                    {
                        // Ignore broken individual pages during crawl
                    }
                    finally
                    {
                        sem.Release();
                    }
                }, CancellationToken.None);

                inFlight.Add(task);
            }

            if (!startedAny)
            {
                var pending = inFlight.Where(t => !t.IsCompleted).ToArray();
                if (pending.Length == 0)
                    break;
                await Task.WhenAny(pending).ConfigureAwait(false);
            }
        }

        await Task.WhenAll(inFlight).ConfigureAwait(false);
        return results.OrderBy(f => f.Depth).ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<string?> FetchHtmlPageAsync(Uri pageUri, SiteGrabberOptions options, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, pageUri);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DownloadDude/1.0");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

        foreach (var (k, v) in options.Headers)
            req.Headers.TryAddWithoutValidation(k, v);

        if (!string.IsNullOrWhiteSpace(options.BasicAuthUsername))
        {
            var creds = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                $"{options.BasicAuthUsername}:{options.BasicAuthPassword ?? ""}"));
            req.Headers.TryAddWithoutValidation("Authorization", $"Basic {creds}");
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(mediaType))
        {
            return null;
        }

        // Cap HTML page read at 4 MB so a mislabeled binary download doesn't blow memory
        if (resp.Content.Headers.ContentLength is > 4 * 1024 * 1024)
            return null;

        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public static List<(Uri Uri, bool IsAssetTag)> ExtractUrlsFromHtml(string html, Uri baseUri)
    {
        var list = new List<(Uri, bool)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // <base href="..."> support
        var effectiveBase = baseUri;
        var baseMatch = BaseTagRegex().Match(html);
        if (baseMatch.Success && Uri.TryCreate(baseUri, baseMatch.Groups[1].Value.Trim(), out var parsedBase))
            effectiveBase = parsedBase;

        void TryAdd(string raw, bool isAsset)
        {
            raw = WebUtility.HtmlDecode(raw).Trim();
            if (string.IsNullOrWhiteSpace(raw) ||
                raw.StartsWith('#') ||
                raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Uri.TryCreate(effectiveBase, raw, out var resolved) &&
                (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
            {
                // Strip fragment
                var clean = new UriBuilder(resolved) { Fragment = string.Empty }.Uri;
                if (seen.Add(clean.AbsoluteUri))
                    list.Add((clean, isAsset));
            }
        }

        foreach (Match m in AnchorHrefRegex().Matches(html))
            TryAdd(m.Groups[1].Value, isAsset: false);

        foreach (Match m in MediaSrcRegex().Matches(html))
            TryAdd(m.Groups[1].Value, isAsset: true);

        foreach (Match m in SrcSetRegex().Matches(html))
        {
            var srcset = m.Groups[1].Value;
            foreach (var part in srcset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var urlPart = part.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(urlPart))
                    TryAdd(urlPart, isAsset: true);
            }
        }

        return list;
    }

    private static bool MatchesFileFilter(
        Uri uri,
        string ext,
        bool isAssetTag,
        bool sameHost,
        SiteGrabberOptions options,
        HashSet<string>? allowedExts)
    {
        if (options.SameDomainOnly && !sameHost && !(options.IncludeExternalAssets && isAssetTag))
            return false;

        var urlStr = uri.AbsoluteUri;
        if (!string.IsNullOrWhiteSpace(options.IncludeUrlContains) &&
            !urlStr.Contains(options.IncludeUrlContains.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(options.ExcludeUrlContains))
        {
            var excludes = options.ExcludeUrlContains.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (excludes.Any(ex => urlStr.Contains(ex, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (allowedExts is not null)
        {
            return !string.IsNullOrEmpty(ext) && allowedExts.Contains(ext);
        }

        // AllFiles template: exclude bare HTML pages & CSS/JS/font noise
        if (NonFilePageExts.Contains(ext) || IgnoredStaticNoiseExts.Contains(ext))
            return false;

        return !string.IsNullOrEmpty(ext);
    }

    private static HashSet<string>? ResolveAllowedExtensions(SiteGrabberOptions options) => options.Template switch
    {
        GrabberTemplate.Images => ImageExts,
        GrabberTemplate.Audio => AudioExts,
        GrabberTemplate.Video => VideoExts,
        GrabberTemplate.DocumentsAndArchives => DocArchiveExts,
        GrabberTemplate.Custom => ParseCustomExtensions(options.CustomExtensions),
        _ => null
    };

    private static HashSet<string>? ParseCustomExtensions(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in raw.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var clean = token.TrimStart('*');
            if (!clean.StartsWith('.')) clean = "." + clean;
            if (clean.Length > 1) set.Add(clean);
        }
        return set.Count > 0 ? set : null;
    }

    private static string GetCleanExtension(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path) || path.EndsWith('/'))
            return string.Empty;
        return Path.GetExtension(path);
    }

    private static string ComputeRelativeSubdir(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length <= 1) return uri.Host;
        var folderParts = segments[..^1].Select(s => CategoryResolver.SanitizeFileName(Uri.UnescapeDataString(s), "dir"));
        return Path.Combine([uri.Host, .. folderParts]);
    }

    private static bool IsSameSite(Uri root, Uri candidate)
    {
        if (root.Host.Equals(candidate.Host, StringComparison.OrdinalIgnoreCase))
            return true;
        return candidate.Host.EndsWith("." + root.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePageKey(Uri uri)
        => $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath.TrimEnd('/')}{uri.Query}";

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    [GeneratedRegex(@"<base\b[^>]*?\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex BaseTagRegex();

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex AnchorHrefRegex();

    [GeneratedRegex(@"<(?:img|source|video|audio|embed)\b[^>]*?\b(?:src|data-src|data-original)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex MediaSrcRegex();

    [GeneratedRegex(@"\bsrcset\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex SrcSetRegex();
}
