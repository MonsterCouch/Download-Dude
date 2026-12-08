using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace DownloadDude.Core.Engine;

public static partial class CategoryResolver
{
    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // Compressed
        [".zip"] = "Compressed", [".rar"] = "Compressed", [".7z"] = "Compressed",
        [".tar"] = "Compressed", [".gz"] = "Compressed", [".bz2"] = "Compressed",
        [".xz"] = "Compressed", [".zst"] = "Compressed", [".iso"] = "Compressed",

        // Documents
        [".pdf"] = "Documents", [".doc"] = "Documents", [".docx"] = "Documents",
        [".xls"] = "Documents", [".xlsx"] = "Documents", [".ppt"] = "Documents",
        [".pptx"] = "Documents", [".txt"] = "Documents", [".md"] = "Documents",
        [".csv"] = "Documents", [".epub"] = "Documents",

        // Music
        [".mp3"] = "Music", [".flac"] = "Music", [".wav"] = "Music",
        [".m4a"] = "Music", [".aac"] = "Music", [".ogg"] = "Music",
        [".opus"] = "Music", [".wma"] = "Music",

        // Programs
        [".exe"] = "Programs", [".msi"] = "Programs", [".msix"] = "Programs",
        [".appx"] = "Programs", [".bat"] = "Programs", [".ps1"] = "Programs",
        [".dmg"] = "Programs", [".deb"] = "Programs", [".rpm"] = "Programs",

        // Video
        [".mp4"] = "Video", [".mkv"] = "Video", [".webm"] = "Video",
        [".avi"] = "Video", [".mov"] = "Video", [".wmv"] = "Video",
        [".flv"] = "Video", [".m4v"] = "Video", [".ts"] = "Video"
    };

    public static string ResolveCategory(string fileName, bool isMediaDownload = false)
    {
        if (isMediaDownload)
        {
            var extMedia = Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(extMedia) && ExtensionMap.TryGetValue(extMedia, out var mapped))
                return mapped;
            return "Video";
        }

        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var category))
            return category;

        return "General";
    }

    public static string SanitizeFileName(string? candidate, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return fallback;

        var name = candidate.Trim().Trim('"', '\'');
        name = Path.GetFileName(name);
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray()).Trim();
        cleaned = MultiSpaceRegex().Replace(cleaned, " ");
        cleaned = cleaned.TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned))
            return fallback;

        if (cleaned.Length > 180)
        {
            var ext = Path.GetExtension(cleaned);
            var stem = Path.GetFileNameWithoutExtension(cleaned);
            var maxStem = Math.Max(1, 180 - ext.Length);
            cleaned = stem[..Math.Min(stem.Length, maxStem)] + ext;
        }

        return cleaned;
    }

    public static string ExtractFileNameFromUrl(string url, ContentDispositionHeaderValue? contentDisposition = null)
    {
        var cdName = contentDisposition?.FileNameStar ?? contentDisposition?.FileName;
        if (!string.IsNullOrWhiteSpace(cdName))
            return SanitizeFileName(Uri.UnescapeDataString(cdName.Trim('"')));

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var segment = uri.Segments.LastOrDefault()?.Trim('/');
            if (!string.IsNullOrWhiteSpace(segment))
                return SanitizeFileName(Uri.UnescapeDataString(segment));
        }

        return $"download_{DateTime.Now:yyyyMMdd_HHmmss}";
    }

    public static string EnsureUniqueFileName(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var candidate = fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var counter = 1;

        while (File.Exists(Path.Combine(directory, candidate)))
        {
            candidate = $"{stem} ({counter}){ext}";
            counter++;
        }

        return candidate;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
