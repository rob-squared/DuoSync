# Builds DuoSync for Windows into .\publish\win-x64 (self-contained: no .NET install needed to run it).
# Usage:  powershell -ExecutionPolicy Bypass -File .\build-windows.ps1  [-Runtime win-arm64]
param([string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$out = Join-Path $PSScriptRoot "publish\$Runtime"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

function Publish($project) {
    Write-Host "`n=== Building $project ===" -ForegroundColor Cyan
    dotnet publish $project -c Release -r $Runtime --self-contained true -o $out -p:DebugType=None
    if ($LASTEXITCODE -ne 0) {
        Write-Host "`nBUILD FAILED ($project). Copy the error lines above (they contain 'error') and send them over." -ForegroundColor Red
        exit 1
    }
}

# command-line tool first, desktop app last (so nothing can overwrite the app's files)
Publish "src\DuoSync.Cli\DuoSync.Cli.csproj"
Publish "src\DuoSync.App\DuoSync.App.csproj"

$missing = @("DuoSync.exe", "duosync-cli.exe") | Where-Object { -not (Test-Path (Join-Path $out $_)) }
if ($missing) {
    Write-Host "`nThe build reported success but these are missing from ${out}: $($missing -join ', ')" -ForegroundColor Red
    Write-Host "Files that were produced:"
    Get-ChildItem $out -Filter *.exe | ForEach-Object { "  " + $_.Name }
    Get-ChildItem $out -Filter "DuoSync*.dll" | ForEach-Object { "  " + $_.Name }
    exit 1
}

Write-Host "`nDone. App: $out\DuoSync.exe    Command line: $out\duosync-cli.exe help" -ForegroundColor Green
