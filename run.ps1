$exe = Join-Path $PSScriptRoot "src\DownloadDude.App\bin\x64\Release\net9.0-windows10.0.26100.0\DownloadDude.App.exe"
if (-not (Test-Path $exe)) {
    Write-Output "Building DownloadDude (Release x64)..."
    dotnet build (Join-Path $PSScriptRoot "src\DownloadDude.App\DownloadDude.App.csproj") -c Release -p:Platform=x64
}
Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe)
