param(
    [Parameter(Mandatory = $false)]
    [string]$ExtensionId
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($ExtensionId)) {
    Write-Host "1. Open Chrome and navigate to chrome://extensions" -ForegroundColor Cyan
    Write-Host "2. Turn ON 'Developer mode' (top-right)" -ForegroundColor Cyan
    Write-Host "3. Click 'Load unpacked' and select: $repoRoot\extension" -ForegroundColor Cyan
    Write-Host "4. Copy the 32-character Extension ID shown under DownloadDude." -ForegroundColor Cyan
    $ExtensionId = Read-Host "Paste your Chrome Extension ID"
}

$ExtensionId = $ExtensionId.Trim()
if ($ExtensionId.Length -lt 16) {
    throw "Invalid Chrome Extension ID."
}

# Locate built NativeHost exe (Release preferred, fallback to Debug)
$candidates = @(
    (Join-Path $repoRoot "src\DownloadDude.NativeHost\bin\Release\net9.0-windows\DownloadDude.NativeHost.exe"),
    (Join-Path $repoRoot "src\DownloadDude.NativeHost\bin\Debug\net9.0-windows\DownloadDude.NativeHost.exe")
)

$hostExe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $hostExe) {
    Write-Output "Building DownloadDude.NativeHost..."
    dotnet build (Join-Path $repoRoot "src\DownloadDude.NativeHost\DownloadDude.NativeHost.csproj") -c Release
    $hostExe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $hostExe) {
    throw "Could not find DownloadDude.NativeHost.exe after build."
}

$manifestDir = Join-Path $env:LOCALAPPDATA "DownloadDude"
New-Item -ItemType Directory -Force -Path $manifestDir | Out-Null
$manifestPath = Join-Path $manifestDir "com.downloaddude.host.json"

# Save desktop app executable path so NativeHost can auto-launch it on demand
$appCandidates = @(
    (Join-Path $repoRoot "src\DownloadDude.App\bin\x64\Release\net9.0-windows10.0.26100.0\DownloadDude.App.exe"),
    (Join-Path $repoRoot "src\DownloadDude.App\bin\x64\Debug\net9.0-windows10.0.26100.0\DownloadDude.App.exe")
)
$appExe = $appCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($appExe) {
    Set-Content -Path (Join-Path $manifestDir "app-path.txt") -Value $appExe -Encoding UTF8
}

$manifest = @{
    name            = "com.downloaddude.host"
    description     = "DownloadDude Chrome Native Messaging Bridge"
    path            = $hostExe
    type            = "stdio"
    allowed_origins = @("chrome-extension://$ExtensionId/")
}

$manifest | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestPath -Encoding UTF8

# Register for Chrome and Edge (Current User — no admin required)
$regPaths = @(
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.downloaddude.host",
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\com.downloaddude.host"
)

foreach ($rp in $regPaths) {
    New-Item -Path $rp -Force | Out-Null
    Set-ItemProperty -Path $rp -Name "(Default)" -Value $manifestPath
}

Write-Host ""
Write-Host "Registered DownloadDude Native Messaging Host!" -ForegroundColor Green
Write-Host "  Host Exe : $hostExe"
Write-Host "  Manifest : $manifestPath"
Write-Host "  Origin   : chrome-extension://$ExtensionId/"
Write-Host "Reload the extension in chrome://extensions if it was already loaded."
