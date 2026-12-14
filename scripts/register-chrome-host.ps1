param(
    [Parameter(Mandatory = $false)]
    [string]$ExtensionId
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# Auto-detect DownloadDude unpacked Extension ID across Chrome, Edge, and Brave profiles if omitted
if ([string]::IsNullOrWhiteSpace($ExtensionId)) {
    $browserRoots = @(
        (Join-Path $env:LOCALAPPDATA "Google\Chrome\User Data"),
        (Join-Path $env:LOCALAPPDATA "Microsoft\Edge\User Data"),
        (Join-Path $env:LOCALAPPDATA "BraveSoftware\Brave-Browser\User Data")
    )

    $detectedIds = New-Object System.Collections.Generic.HashSet[string]
    foreach ($root in $browserRoots) {
        if (-not (Test-Path $root)) { continue }
        foreach ($profileDir in (Get-ChildItem $root -Directory -ErrorAction SilentlyContinue)) {
            foreach ($prefName in @("Secure Preferences", "Preferences")) {
                $prefPath = Join-Path $profileDir.FullName $prefName
                if (-not (Test-Path $prefPath)) { continue }
                try {
                    $json = Get-Content $prefPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    $settings = $json.extensions.settings
                    if ($null -eq $settings) { continue }
                    foreach ($prop in $settings.PSObject.Properties) {
                        $extPath = [string]$prop.Value.path
                        $extName = if ($prop.Value.manifest) { [string]$prop.Value.manifest.name } else { "" }
                        if ($extPath -like "*DownloadDude*extension*" -or $extName -eq "DownloadDude") {
                            [void]$detectedIds.Add($prop.Name)
                        }
                    }
                } catch {
                    # Ignore unreadable profile files
                }
            }
        }
    }

    if ($detectedIds.Count -gt 0) {
        $allOrigins = @($detectedIds | ForEach-Object { "chrome-extension://$_/" })
        Write-Host ("Auto-detected DownloadDude Extension ID(s): " + ($detectedIds -join ", ")) -ForegroundColor Cyan
    } else {
        Write-Host "1. Open Chrome and navigate to chrome://extensions" -ForegroundColor Cyan
        Write-Host "2. Turn ON 'Developer mode' (top-right)" -ForegroundColor Cyan
        Write-Host "3. Click 'Load unpacked' and select: $repoRoot\extension" -ForegroundColor Cyan
        Write-Host "4. Copy the 32-character Extension ID shown under DownloadDude." -ForegroundColor Cyan
        $ExtensionId = (Read-Host "Paste your Chrome Extension ID").Trim()
        if ($ExtensionId.Length -lt 16) {
            throw "Invalid Chrome Extension ID."
        }
        $allOrigins = @("chrome-extension://$ExtensionId/")
    }
} else {
    $ExtensionId = $ExtensionId.Trim()
    if ($ExtensionId.Length -lt 16) {
        throw "Invalid Chrome Extension ID."
    }
    $allOrigins = @("chrome-extension://$ExtensionId/")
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

# Save desktop app executable path (UTF-8 WITHOUT BOM!) so NativeHost can auto-launch it on demand
$appCandidates = @(
    (Join-Path $repoRoot "src\DownloadDude.App\bin\x64\Release\net9.0-windows10.0.26100.0\DownloadDude.App.exe"),
    (Join-Path $repoRoot "src\DownloadDude.App\bin\x64\Debug\net9.0-windows10.0.26100.0\DownloadDude.App.exe")
)
$appExe = $appCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($appExe) {
    [System.IO.File]::WriteAllText((Join-Path $manifestDir "app-path.txt"), $appExe, $utf8NoBom)
}

# IMPORTANT: Write JSON as UTF-8 WITHOUT BOM — Chrome rejects Native Messaging manifests containing a UTF-8 BOM!
$manifestObj = [ordered]@{
    name            = "com.downloaddude.host"
    description     = "DownloadDude Chrome Native Messaging Bridge"
    path            = $hostExe
    type            = "stdio"
    allowed_origins = $allOrigins
}

$manifestJson = $manifestObj | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)

# Register for Chrome, Edge, and Brave (Current User — no admin required)
$regPaths = @(
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.downloaddude.host",
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\com.downloaddude.host",
    "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.downloaddude.host"
)

foreach ($rp in $regPaths) {
    New-Item -Path $rp -Force | Out-Null
    Set-ItemProperty -Path $rp -Name "(Default)" -Value $manifestPath
}

Write-Host ""
Write-Host "Registered DownloadDude Native Messaging Host (UTF-8 no-BOM)!" -ForegroundColor Green
Write-Host "  Host Exe : $hostExe"
Write-Host "  App Exe  : $appExe"
Write-Host "  Manifest : $manifestPath"
Write-Host ("  Origins  : " + ($allOrigins -join ", "))
Write-Host "Click Reload on DownloadDude in chrome://extensions."
