using System.Text.RegularExpressions;

namespace DownloadDude.Core.Engine;

public enum BatchWildcardMode
{
    Numbers,
    Letters
}

public sealed class BatchPatternOptions
{
    public string PatternUrl { get; set; } = string.Empty;
    public BatchWildcardMode Mode { get; set; } = BatchWildcardMode.Numbers;
    public int NumberFrom { get; set; } = 1;
    public int NumberTo { get; set; } = 10;
    public int NumberStep { get; set; } = 1;
    public int ZeroPadWidth { get; set; } = 1;
    public char LetterFrom { get; set; } = 'a';
    public char LetterTo { get; set; } = 'z';
}

public sealed record BatchImportEntry(
    string Url,
    string? Referrer = null,
    string? SuggestedFileName = null,
    Dictionary<string, string>? Headers = null);

/// <summary>
/// IDM-compatible Batch URL generator supporting wildcard (*) numeric/letter ranges,
/// inline [start-end] ranges, plain URL lists, and IDM .ef2 export files.
/// </summary>
public static partial class BatchUrlExpander
{
    public const int MaxExpandedUrls = 10_000;

    public static List<string> ExpandPattern(BatchPatternOptions options)
    {
        var results = new List<string>();
        var pattern = options.PatternUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(pattern))
            return results;

        // If pattern has no wildcard '*', check for inline bracket syntax like [001-050] or [a-z]
        if (!pattern.Contains('*'))
        {
            var inlineExpanded = ExpandInlineBrackets(pattern);
            return inlineExpanded.Count > 0 ? inlineExpanded : [pattern];
        }

        if (options.Mode == BatchWildcardMode.Numbers)
        {
            var step = Math.Max(1, Math.Abs(options.NumberStep));
            var pad = Math.Clamp(options.ZeroPadWidth, 1, 10);
            int from = options.NumberFrom;
            int to = options.NumberTo;
            int dir = from <= to ? 1 : -1;

            for (long n = from; dir > 0 ? n <= to : n >= to; n += dir * step)
            {
                if (results.Count >= MaxExpandedUrls) break;
                var token = pad > 1 ? n.ToString($"D{pad}") : n.ToString();
                results.Add(ReplaceFirstWildcard(pattern, token));
            }
        }
        else
        {
            char from = options.LetterFrom;
            char to = options.LetterTo;
            int dir = from <= to ? 1 : -1;

            for (int c = from; dir > 0 ? c <= to : c >= to; c += dir)
            {
                if (results.Count >= MaxExpandedUrls) break;
                if (!char.IsLetter((char)c)) continue;
                results.Add(ReplaceFirstWildcard(pattern, ((char)c).ToString()));
            }
        }

        return results;
    }

    /// <summary>
    /// Parses plain text URL lists, clipboard text, or IDM .ef2 batch files.
    /// </summary>
    public static List<BatchImportEntry> ParseUrlListOrEf2(string text)
    {
        var entries = new List<BatchImportEntry>();
        if (string.IsNullOrWhiteSpace(text))
            return entries;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Detect IDM .ef2 format: blocks wrapped in < ... >
        if (text.Contains('<') && text.Contains('>') && text.Contains("http", StringComparison.OrdinalIgnoreCase))
        {
            var ef2Matches = Ef2BlockRegex().Matches(text);
            if (ef2Matches.Count > 0)
            {
                foreach (Match block in ef2Matches)
                {
                    var lines = block.Groups[1].Value
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                    string? url = null;
                    string? referer = null;
                    string? fileName = null;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var line in lines)
                    {
                        if (url is null && (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                            line.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                        {
                            url = line;
                        }
                        else if (line.StartsWith("referer:", StringComparison.OrdinalIgnoreCase))
                        {
                            referer = line["referer:".Length..].Trim();
                        }
                        else if (line.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
                        {
                            headers["Cookie"] = line["cookie:".Length..].Trim();
                        }
                        else if (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))
                        {
                            headers["User-Agent"] = line["User-Agent:".Length..].Trim();
                        }
                        else if (line.StartsWith("filename:", StringComparison.OrdinalIgnoreCase))
                        {
                            fileName = line["filename:".Length..].Trim();
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out _) && seen.Add(url))
                    {
                        entries.Add(new BatchImportEntry(url, referer, fileName, headers.Count > 0 ? headers : null));
                    }
                }

                if (entries.Count > 0)
                    return entries;
            }
        }

        // Standard line / free-text URL extraction
        foreach (Match m in UrlExtractRegex().Matches(text))
        {
            var candidate = m.Value.TrimEnd('.', ',', ';', ')', ']', '"', '\'');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                seen.Add(candidate))
            {
                entries.Add(new BatchImportEntry(candidate));
            }
        }

        return entries;
    }

    public static string ExportToEf2(IEnumerable<DownloadDude.Core.Models.DownloadItem> items)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var item in items)
        {
            sb.AppendLine("<");
            sb.AppendLine(item.Url);
            if (!string.IsNullOrWhiteSpace(item.FileName))
                sb.AppendLine($"filename: {item.FileName}");
            if (item.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
                sb.AppendLine($"referer: {referer}");
            if (item.Headers.TryGetValue("Cookie", out var cookie) && !string.IsNullOrWhiteSpace(cookie))
                sb.AppendLine($"cookie: {cookie}");
            sb.AppendLine(">");
        }
        return sb.ToString();
    }

    private static List<string> ExpandInlineBrackets(string pattern)
    {
        // Supports [001-025] or [1-50:2] or [a-z]
        var numMatch = InlineNumRangeRegex().Match(pattern);
        if (numMatch.Success)
        {
            var rawStart = numMatch.Groups[1].Value;
            var rawEnd = numMatch.Groups[2].Value;
            var step = numMatch.Groups[3].Success && int.TryParse(numMatch.Groups[3].Value, out var s) ? Math.Max(1, s) : 1;
            int pad = rawStart.StartsWith('0') && rawStart.Length > 1 ? rawStart.Length : 1;

            if (int.TryParse(rawStart, out var from) && int.TryParse(rawEnd, out var to))
            {
                var list = new List<string>();
                int dir = from <= to ? 1 : -1;
                for (long n = from; dir > 0 ? n <= to : n >= to; n += dir * step)
                {
                    if (list.Count >= MaxExpandedUrls) break;
                    var tok = pad > 1 ? n.ToString($"D{pad}") : n.ToString();
                    list.Add(pattern[..numMatch.Index] + tok + pattern[(numMatch.Index + numMatch.Length)..]);
                }
                return list;
            }
        }

        var charMatch = InlineCharRangeRegex().Match(pattern);
        if (charMatch.Success)
        {
            char from = charMatch.Groups[1].Value[0];
            char to = charMatch.Groups[2].Value[0];
            var list = new List<string>();
            int dir = from <= to ? 1 : -1;
            for (int c = from; dir > 0 ? c <= to : c >= to; c += dir)
            {
                if (list.Count >= MaxExpandedUrls) break;
                list.Add(pattern[..charMatch.Index] + (char)c + pattern[(charMatch.Index + charMatch.Length)..]);
            }
            return list;
        }

        return [];
    }

    private static string ReplaceFirstWildcard(string input, string replacement)
    {
        var idx = input.IndexOf('*');
        if (idx < 0) return input;
        return string.Concat(input.AsSpan(0, idx), replacement, input.AsSpan(idx + 1));
    }

    [GeneratedRegex(@"<([\s\S]*?)>")]
    private static partial Regex Ef2BlockRegex();

    [GeneratedRegex(@"https?://[^\s<>""']+")]
    private static partial Regex UrlExtractRegex();

    [GeneratedRegex(@"\[(\d+)-(\d+)(?::(\d+))?\]")]
    private static partial Regex InlineNumRangeRegex();

    [GeneratedRegex(@"\[([a-zA-Z])-([a-zA-Z])\]")]
    private static partial Regex InlineCharRangeRegex();
}
