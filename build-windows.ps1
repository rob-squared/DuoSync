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

Publish "src\DuoSync.App\DuoSync.App.csproj"
Publish "src\DuoSync.Cli\DuoSync.Cli.csproj"

Write-Host "`nDone. Run $out\DuoSync.exe  (command line: $out\duosync-cli.exe help)" -ForegroundColor Green
