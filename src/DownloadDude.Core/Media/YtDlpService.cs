using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DownloadDude.Core.Engine;
using DownloadDude.Core.Models;
using DownloadDude.Core.Utilities;

namespace DownloadDude.Core.Media;

public sealed class YtDlpService
{
    private readonly Func<string?> _getCustomToolsDir;

    public YtDlpService(Func<string?>? getCustomToolsDir = null)
    {
        _getCustomToolsDir = getCustomToolsDir ?? (() => null);
    }

    public (string? YtDlp, string? Ffmpeg) GetToolPaths()
    {
        var dir = _getCustomToolsDir();
        return (ToolsLocator.FindYtDlp(dir), ToolsLocator.FindFfmpeg(dir));
    }

    public async Task<MediaInfo> ProbeAsync(
        string url,
        IDictionary<string, string>? headers = null,
        string? cookiesNetscape = null,
        CancellationToken ct = default)
    {
        var (ytDlpPath, _) = GetToolPaths();
        if (string.IsNullOrEmpty(ytDlpPath))
            throw new FileNotFoundException("Portable yt-dlp.exe was not found in the tools/ directory.");

        string? tempCookieFile = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.ArgumentList.Add("--dump-single-json");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--skip-download");

            if (!string.IsNullOrWhiteSpace(cookiesNetscape))
            {
                tempCookieFile = Path.Combine(Path.GetTempPath(), $"dd_cookies_{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(tempCookieFile, cookiesNetscape, ct).ConfigureAwait(false);
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(tempCookieFile);
            }

            AppendHeaders(psi, headers);
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start yt-dlp.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                throw new InvalidOperationException(
                    $"yt-dlp probe failed (exit {proc.ExitCode}): {stderr.Trim()}");
            }

            return ParseMediaInfo(stdout, url);
        }
        finally
        {
            TryDeleteTempFile(tempCookieFile);
        }
    }

    public async Task DownloadAsync(
        DownloadItem item,
        Action<DownloadProgressSnapshot> onProgress,
        Action<DownloadStatus>? onStatusChange,
        CancellationToken ct)
    {
        var (ytDlpPath, ffmpegPath) = GetToolPaths();
        if (string.IsNullOrEmpty(ytDlpPath))
            throw new FileNotFoundException("Portable yt-dlp.exe was not found in the tools/ directory.");

        Directory.CreateDirectory(item.SaveDirectory);

        string? tempCookieFile = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.ArgumentList.Add("--newline");
            psi.ArgumentList.Add("--progress");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--continue");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--progress-template");
            psi.ArgumentList.Add("download:DD_PROG|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s|%(progress.status)s|%(progress.fragment_index)s|%(progress.fragment_count)s");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("after_move:DD_FILE|%(filepath)s");

            if (!string.IsNullOrEmpty(ffmpegPath))
            {
                psi.ArgumentList.Add("--ffmpeg-location");
                psi.ArgumentList.Add(Path.GetDirectoryName(ffmpegPath)!);
            }

            var format = string.IsNullOrWhiteSpace(item.YtDlpFormatId)
                ? "bestvideo+bestaudio/best"
                : item.YtDlpFormatId;

            if (format.Equals("audio_mp3", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("bestaudio/best");
                psi.ArgumentList.Add("-x");
                psi.ArgumentList.Add("--audio-format");
                psi.ArgumentList.Add("mp3");
                psi.ArgumentList.Add("--audio-quality");
                psi.ArgumentList.Add("0");
            }
            else if (format.Equals("audio_m4a", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("bestaudio[ext=m4a]/bestaudio/best");
                psi.ArgumentList.Add("-x");
                psi.ArgumentList.Add("--audio-format");
                psi.ArgumentList.Add("m4a");
            }
            else
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(format);
                psi.ArgumentList.Add("--merge-output-format");
                psi.ArgumentList.Add("mp4");
            }

            var outputTemplate = string.IsNullOrWhiteSpace(item.FileName) || item.FileName == "download"
                ? Path.Combine(item.SaveDirectory, "%(title).150s.%(ext)s")
                : Path.Combine(item.SaveDirectory, Path.GetFileNameWithoutExtension(item.FileName) + ".%(ext)s");

            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outputTemplate);

            if (!string.IsNullOrWhiteSpace(item.CookiesNetscape))
            {
                tempCookieFile = Path.Combine(Path.GetTempPath(), $"dd_cookies_{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(tempCookieFile, item.CookiesNetscape, ct).ConfigureAwait(false);
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(tempCookieFile);
            }

            AppendHeaders(psi, item.Headers);
            psi.ArgumentList.Add(item.Url);

            AppLogger.Info("YtDlp", $"Starting download format={format} url={item.Url}");
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start yt-dlp.");

            using var cancelReg = ct.Register(() =>
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch { /* ignore race */ }
            });

            var stderrBuilder = new StringBuilder();
            var stderrTask = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } errLine)
                {
                    stderrBuilder.AppendLine(errLine);
                }
            }, CancellationToken.None);

            string? finalFilePath = null;
            var seg = new DownloadSegment { Index = 0, StartOffset = 0, EndOffset = -1, State = SegmentState.Active };
            var lastEmitTs = Stopwatch.GetTimestamp();

            while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("DD_PROG|", StringComparison.Ordinal))
                {
                    var parts = line.Split('|');
                    if (parts.Length >= 7)
                    {
                        var dl = ParseNullableLong(parts[1]) ?? item.DownloadedBytes;
                        var total = ParseNullableLong(parts[2]) ?? ParseNullableLong(parts[3]) ?? item.TotalBytes;
                        var speed = ParseNullableDouble(parts[4]) ?? 0;
                        var eta = ParseNullableDouble(parts[5]);
                        var st = parts[6];
                        var fragIdx = parts.Length >= 9 ? ParseNullableLong(parts[7]) : null;
                        var fragCnt = parts.Length >= 9 ? ParseNullableLong(parts[8]) : null;

                        // HLS/DASH fragment fallback when byte total isn't known upfront
                        if ((total is null or <= 0) && fragIdx is > 0 && fragCnt is > 0)
                        {
                            total = fragCnt;
                            dl = Math.Min(fragIdx.Value, fragCnt.Value);
                        }

                        item.DownloadedBytes = dl;
                        if (total is > 0)
                        {
                            item.TotalBytes = total;
                            seg.EndOffset = total.Value - 1;
                        }
                        seg.DownloadedBytes = dl;

                        if (st == "finished" || Stopwatch.GetElapsedTime(lastEmitTs).TotalMilliseconds >= 150)
                        {
                            lastEmitTs = Stopwatch.GetTimestamp();
                            var detail = st == "finished"
                                ? "Processing stream..."
                                : (fragIdx is > 0 && fragCnt is > 0 ? $"yt-dlp fragment {fragIdx}/{fragCnt}" : "yt-dlp stream");
                            onProgress(new DownloadProgressSnapshot(
                                dl,
                                item.TotalBytes,
                                speed,
                                eta,
                                [seg.Clone()],
                                detail));
                        }
                    }
                }
                else if (line.StartsWith("DD_FILE|", StringComparison.Ordinal))
                {
                    finalFilePath = line["DD_FILE|".Length..].Trim();
                }
                else if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("[ExtractAudio]", StringComparison.OrdinalIgnoreCase) ||
                         line.Contains("Merging formats", StringComparison.OrdinalIgnoreCase))
                {
                    onStatusChange?.Invoke(DownloadStatus.Merging);
                    onProgress(new DownloadProgressSnapshot(
                        item.DownloadedBytes,
                        item.TotalBytes,
                        0,
                        null,
                        [seg.Clone()],
                        "FFmpeg merging streams..."));
                }
            }

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"yt-dlp failed (exit {proc.ExitCode}): {stderrBuilder.ToString().Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(finalFilePath) && File.Exists(finalFilePath))
            {
                item.SaveDirectory = Path.GetDirectoryName(finalFilePath) ?? item.SaveDirectory;
                item.FileName = Path.GetFileName(finalFilePath);
                var fi = new FileInfo(finalFilePath);
                item.TotalBytes = fi.Length;
                item.DownloadedBytes = fi.Length;
                seg.EndOffset = Math.Max(0, fi.Length - 1);
                seg.DownloadedBytes = fi.Length;
            }

            seg.State = SegmentState.Completed;
            item.Segments = [seg];
            onProgress(new DownloadProgressSnapshot(item.DownloadedBytes, item.TotalBytes, 0, 0, [seg.Clone()], "Completed"));
        }
        finally
        {
            TryDeleteTempFile(tempCookieFile);
        }
    }

    public async Task<string> UpdateYtDlpAsync(CancellationToken ct = default)
    {
        var (ytDlpPath, _) = GetToolPaths();
        if (string.IsNullOrEmpty(ytDlpPath))
            return "yt-dlp.exe not found in tools/ folder.";

        var psi = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            Arguments = "-U",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start yt-dlp -U.");
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return string.Join(Environment.NewLine, new[] { stdout.Trim(), stderr.Trim() }.Where(s => !string.IsNullOrEmpty(s)));
    }

    private static MediaInfo ParseMediaInfo(string json, string fallbackUrl)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var info = new MediaInfo
        {
            Title = GetStr(root, "title") ?? "Untitled Media",
            Uploader = GetStr(root, "uploader") ?? GetStr(root, "channel"),
            DurationSeconds = GetDouble(root, "duration"),
            ThumbnailUrl = GetStr(root, "thumbnail"),
            WebpageUrl = GetStr(root, "webpage_url") ?? fallbackUrl,
            Extractor = GetStr(root, "extractor_key") ?? GetStr(root, "extractor")
        };

        // Always offer smart curated presets at the top
        info.Formats.Add(new MediaFormat
        {
            FormatId = "bestvideo+bestaudio/best",
            Extension = "mp4",
            Resolution = "Best",
            IsPreset = true,
            DisplayLabel = "★ Best Quality (Auto Video + Audio → MP4)"
        });

        var availableHeights = new SortedSet<int>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        var rawFormats = new List<MediaFormat>();

        if (root.TryGetProperty("formats", out var formatsEl) && formatsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in formatsEl.EnumerateArray())
            {
                var fmtId = GetStr(f, "format_id");
                if (string.IsNullOrWhiteSpace(fmtId)) continue;

                var vcodec = GetStr(f, "vcodec");
                var acodec = GetStr(f, "acodec");
                if (vcodec == "none" && acodec == "none") continue;

                var height = GetInt(f, "height");
                var ext = GetStr(f, "ext") ?? "mp4";
                var fps = GetDouble(f, "fps");
                var size = GetLong(f, "filesize") ?? GetLong(f, "filesize_approx");
                var note = GetStr(f, "format_note");

                if (height is > 0 && vcodec != "none")
                    availableHeights.Add(height.Value);

                var resLabel = height is > 0 ? $"{height}p" : (vcodec == "none" ? "Audio" : GetStr(f, "resolution") ?? "Unknown");
                var sizeStr = size is > 0 ? $" • {FormatBytes(size.Value)}" : "";
                var streamType = (vcodec != "none", acodec != "none") switch
                {
                    (true, true) => "Video+Audio",
                    (true, false) => "Video only",
                    _ => "Audio only"
                };

                rawFormats.Add(new MediaFormat
                {
                    FormatId = vcodec != "none" && acodec == "none" ? $"{fmtId}+bestaudio/best" : fmtId,
                    Extension = ext,
                    Resolution = resLabel,
                    Height = height,
                    Fps = fps,
                    VideoCodec = vcodec,
                    AudioCodec = acodec,
                    FileSizeBytes = size,
                    Note = note,
                    DisplayLabel = $"{resLabel}{(fps is >= 50 ? $" {fps:0}fps" : "")} ({ext}, {streamType}){sizeStr}"
                });
            }
        }

        foreach (var h in availableHeights.Where(h => h is 2160 or 1440 or 1080 or 720 or 480))
        {
            info.Formats.Add(new MediaFormat
            {
                FormatId = $"bestvideo[height<={h}]+bestaudio/best[height<={h}]/best",
                Extension = "mp4",
                Resolution = $"{h}p",
                Height = h,
                IsPreset = true,
                DisplayLabel = $"★ {h}p MP4 (Best Video ≤{h}p + Best Audio)"
            });
        }

        info.Formats.Add(new MediaFormat
        {
            FormatId = "audio_mp3",
            Extension = "mp3",
            Resolution = "Audio",
            IsPreset = true,
            DisplayLabel = "♪ Audio Only (MP3 Best Quality)"
        });

        info.Formats.Add(new MediaFormat
        {
            FormatId = "audio_m4a",
            Extension = "m4a",
            Resolution = "Audio",
            IsPreset = true,
            DisplayLabel = "♪ Audio Only (M4A Native)"
        });

        // Append top distinct raw formats
        foreach (var rf in rawFormats
            .OrderByDescending(f => f.Height ?? 0)
            .ThenByDescending(f => f.FileSizeBytes ?? 0)
            .Take(20))
        {
            info.Formats.Add(rf);
        }

        return info;
    }

    private static void AppendHeaders(ProcessStartInfo psi, IDictionary<string, string>? headers)
    {
        if (headers is null) return;
        foreach (var (k, v) in headers)
        {
            if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v)) continue;
            if (k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) continue; // handled via --cookies if provided
            psi.ArgumentList.Add("--add-header");
            psi.ArgumentList.Add($"{k}:{v}");
        }
    }

    private static string? GetStr(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int? GetInt(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static long? GetLong(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;

    private static double? GetDouble(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) ? v : null;

    private static long? ParseNullableLong(string raw)
        => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static double? ParseNullableDouble(string raw)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.##} {units[idx]}";
    }

    private static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }
}
