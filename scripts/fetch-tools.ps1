$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = Split-Path -Parent $PSScriptRoot
$toolsDir = Join-Path $repoRoot "tools"
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null

$ytDlpDest = Join-Path $toolsDir "yt-dlp.exe"
if (-not (Test-Path $ytDlpDest)) {
    Write-Output "Downloading portable yt-dlp.exe..."
    Invoke-WebRequest -Uri "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe" -OutFile $ytDlpDest
    Write-Output "Saved $ytDlpDest"
} else {
    Write-Output "yt-dlp.exe already present."
}

$ffmpegDest = Join-Path $toolsDir "ffmpeg.exe"
$ffprobeDest = Join-Path $toolsDir "ffprobe.exe"
if (-not (Test-Path $ffmpegDest) -or -not (Test-Path $ffprobeDest)) {
    Write-Output "Downloading portable ffmpeg essentials..."
    $tempZip = Join-Path $env:TEMP "downloaddude-ffmpeg-essentials.zip"
    $tempExtract = Join-Path $env:TEMP "downloaddude-ffmpeg-extract"
    if (Test-Path $tempExtract) { Remove-Item -Recurse -Force $tempExtract }

    Invoke-WebRequest -Uri "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip" -OutFile $tempZip
    Write-Output "Extracting ffmpeg.exe and ffprobe.exe..."
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($tempZip)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.Name -eq "ffmpeg.exe") {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $ffmpegDest, $true)
                Write-Output "Saved $ffmpegDest"
            } elseif ($entry.Name -eq "ffprobe.exe") {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $ffprobeDest, $true)
                Write-Output "Saved $ffprobeDest"
            }
        }
    } finally {
        $zip.Dispose()
    }
    Remove-Item -Force $tempZip -ErrorAction SilentlyContinue
} else {
    Write-Output "ffmpeg.exe and ffprobe.exe already present."
}

Write-Output "Portable tools ready in $toolsDir"
Get-ChildItem $toolsDir -Filter "*.exe" | Select-Object Name, @{N='SizeMB';E={[Math]::Round($_.Length/1MB, 1)}}
