# Builds DuoSync for Windows into .\publish\win-x64 (self-contained: no .NET install needed to run it).
# Usage:  powershell -ExecutionPolicy Bypass -File .\build-windows.ps1  [-Runtime win-arm64]
param([string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$out = Join-Path $PSScriptRoot "publish\$Runtime"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish src\DuoSync.App\DuoSync.App.csproj -c Release -r $Runtime --self-contained true -o $out -p:DebugType=None
dotnet publish src\DuoSync.Cli\DuoSync.Cli.csproj -c Release -r $Runtime --self-contained true -o $out -p:DebugType=None

Write-Host ""
Write-Host "Done. Run $out\DuoSync.exe  (command line: $out\duosync.exe help)"
