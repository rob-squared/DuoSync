# Builds DuoSync for Windows into .\publish\win-x64 (self-contained: no .NET install needed to run it).
# Usage:  powershell -ExecutionPolicy Bypass -File .\build-windows.ps1  [-Runtime win-arm64]
param([string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$out = Join-Path $PSScriptRoot "publish\$Runtime"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

function Publish($project, $name) {
    Write-Host "`n=== Building $project ===" -ForegroundColor Cyan
    $tmp = Join-Path $PSScriptRoot "publish\.tmp-$name-$Runtime"
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
    dotnet publish $project -c Release -r $Runtime --self-contained true -o $tmp -p:DebugType=None
    if ($LASTEXITCODE -ne 0) {
        Write-Host "`nBUILD FAILED ($project). Copy the error lines above (they contain 'error') and send them over." -ForegroundColor Red
        exit 1
    }
    # each project is published on its own, then merged (publishing both into one folder makes the second remove the first's files)
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    Copy-Item -Path (Join-Path $tmp "*") -Destination $out -Recurse -Force
    Remove-Item $tmp -Recurse -Force
}

Publish "src\DuoSync.Cli\DuoSync.Cli.csproj" "cli"
Publish "src\DuoSync.App\DuoSync.App.csproj" "app"

$missing = @("DuoSync.exe", "duosync-cli.exe") | Where-Object { -not (Test-Path (Join-Path $out $_)) }
if ($missing) {
    Write-Host "`nThe build reported success but these are missing from ${out}: $($missing -join ', ')" -ForegroundColor Red
    Write-Host "Files that were produced:"
    Get-ChildItem $out -Filter *.exe | ForEach-Object { "  " + $_.Name }
    Get-ChildItem $out -Filter "DuoSync*.dll" | ForEach-Object { "  " + $_.Name }
    exit 1
}

Write-Host "`nDone. App: $out\DuoSync.exe    Command line: $out\duosync-cli.exe help" -ForegroundColor Green
