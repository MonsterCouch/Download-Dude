<p align="center">
  <img src="Assets/downloaddude-icon.png" alt="DownloadDude" width="140" />
</p>

<h1 align="center">DownloadDude</h1>

<p align="center">
  A modern Windows 11 download manager built in pure <strong>C# (.NET 9) + WinUI 3</strong> — featuring dynamic multi-segment HTTP acceleration, a multi-level Site Grabber, Batch Jobs &amp; scheduled queues, portable <code>yt-dlp</code> + <code>FFmpeg</code> media grabbing, and a Chrome Manifest V3 extension bridge.
</p>

---

## Features

* **Dynamic Segmented HTTP Engine:** Multi-connection parallel downloading (`Range` requests) with live dynamic chunk-splitting (idle workers split the largest remaining active segment in half), lock-free direct offset writes (`RandomAccess.WriteAsync` — zero post-download merge delay), `ETag`/`Last-Modified` resume verification, exponential backoff retries, and live global bandwidth throttling.
* **IDM-Style Live Segment Inspector:** Select any download to watch every active connection's byte range race in real time, plus one-click **Refresh Link** to resume expired signed URLs from saved offsets.
* **Batch Download Jobs:** Generate wildcard sequences (`pic_*.jpg` with numbered zero-padding/step or `a–z` letters, plus inline `[001-050:2]` syntax), extract URLs from clipboard/text, import & export IDM `.ef2` files, and apply optional HTTP Basic Auth.
* **Multi-Level Site Grabber:** Crawl web pages up to 5 levels deep with project templates (*All Files, Images, Audio, Video, Docs & Archives, Custom Extensions*), domain & external CDN asset controls, URL include/exclude filters, optional folder-structure mirroring, resizable auto-fit columns, and 1-second hover tooltips showing full filenames/URLs.
* **Queues & Scheduler:** Multiple named queues persisted in SQLite (WAL mode) with per-queue concurrency caps, local `HH:mm` auto-start/stop scheduling, and completion actions.
* **Portable Media Grabber (`yt-dlp` + `FFmpeg`):** Built-in format/quality picker (Best MP4, 4K/1080p/720p, MP3/M4A audio-only, raw streams), Chrome cookie forwarding, and one-click `yt-dlp -U` updates in Settings.
* **Chrome Extension + Native Messaging Bridge:** Auto-intercepts Chrome downloads (forwarding cookies, `User-Agent`, and `Referer`), right-click **"Download all links on page"** batch grabbing, and live HLS (`.m3u8`) / DASH (`.mpd`) / video stream sniffing per tab.

---

## Prerequisites

* Windows 10/11 (x64)
* [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
* Windows App Runtime 1.7+ (included automatically on modern Windows 11 or via Microsoft Windows App SDK)

---

## Quick Start

### 1. Fetch Portable `yt-dlp` and `FFmpeg`
Third-party binaries are excluded from git. Run the included helper script to drop portable `yt-dlp.exe`, `ffmpeg.exe`, and `ffprobe.exe` into `tools/`:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\fetch-tools.ps1
```

### 2. Build & Launch DownloadDude
```powershell
powershell -ExecutionPolicy Bypass -File run.ps1
```

Or build manually from the CLI:
```powershell
dotnet build src\DownloadDude.App\DownloadDude.App.csproj -c Release -p:Platform=x64
```

### 3. Run Unit Tests
```powershell
dotnet test tests\DownloadDude.Core.Tests\DownloadDude.Core.Tests.csproj -c Release
```

### 4. Connect the Chrome Extension (One-Time Setup)
1. Open Chrome and navigate to `chrome://extensions`.
2. Turn **Developer mode** ON (top right).
3. Click **Load unpacked** and select the `extension\` folder.
4. Copy the generated 32-character **Extension ID**.
5. Register the Native Messaging bridge:
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\register-chrome-host.ps1 -ExtensionId <YOUR_EXTENSION_ID>
   ```
6. Reload the extension in `chrome://extensions`.

---

## Project Structure

```text
├── Assets/                     # App icon (.png & multi-size .ico)
├── extension/                  # Chrome Manifest V3 extension
├── scripts/                    # fetch-tools.ps1 & register-chrome-host.ps1
├── src/
│   ├── DownloadDude.Core/      # Segmented engine, Site Grabber, Batch expander, SQLite, yt-dlp, IPC
│   ├── DownloadDude.App/       # WinUI 3 desktop application
│   └── DownloadDude.NativeHost/# Chrome Native Messaging stdio <-> Named Pipe bridge
├── tests/
│   └── DownloadDude.Core.Tests/# xUnit tests for engine, chunking, batch, grabber, queues, IPC
└── tools/                      # Portable yt-dlp.exe & ffmpeg.exe (gitignored)
```

---

## License

Licensed under the **[PolyForm Noncommercial License 1.0.0](LICENSE)** (`PolyForm-Noncommercial-1.0.0`).
Free to use, fork, modify, and share for non-commercial purposes; commercial use or resale is not permitted without permission.
