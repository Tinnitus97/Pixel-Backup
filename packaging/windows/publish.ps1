<#
    Erzeugt eine eigenständige Windows-Fassung von Pixel Backup.
    Aufruf aus dem Projektstamm:

        powershell -ExecutionPolicy Bypass -File .\packaging\windows\publish.ps1
        powershell -ExecutionPolicy Bypass -File .\packaging\windows\publish.ps1 -Runtime win-arm64

    Ergebnis: .\publish\PixelBackup.exe – eine einzelne Datei ohne vorinstalliertes .NET.

    Gebaut wird mit Native AOT, wenn die C++-Werkzeuge von Visual Studio da sind
    („Desktopentwicklung mit C++“): vorab in Maschinencode übersetzt, etwa halb so
    groß und schneller beim Start. Sonst der Rückfall, gekürzt und vorübersetzt.
    Was beides genau heißt, steht in Bauart.targets. -Bauart erzwingt eines davon.
#>
param(
    [string]$Runtime = "win-x64",
    [string]$Output  = "publish",
    [ValidateSet("auto", "aot", "selfcontained")]
    [string]$Bauart  = "auto"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host "Das .NET-SDK fehlt. Bezugsquelle: https://dotnet.microsoft.com/download" -ForegroundColor Yellow
    exit 1
}

# Native AOT linkt mit dem Linker von Visual Studio - gesucht wie vom
# AOT-Compiler selbst, über vswhere.
if ($Bauart -eq "auto") {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    $cpp = if (Test-Path $vswhere) {
        & $vswhere -latest -prerelease -products * `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    }
    $Bauart = if ($cpp) { "aot" } else { "selfcontained" }
    if (-not $cpp) {
        Write-Host "C++-Werkzeuge von Visual Studio nicht gefunden - gebaut wird ohne Native AOT." -ForegroundColor Yellow
    }
}

Write-Host "Baue Pixel Backup für $Runtime ($Bauart) ..." -ForegroundColor Cyan

dotnet publish (Join-Path $root "src\PixelBackup.App") `
    -c Release -r $Runtime -p:Bauart=$Bauart -p:DebugType=None `
    -o (Join-Path $root $Output)

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Handbuch beilegen: unter Windows gibt es kein "man", die Textfassung tut es auch.
$manual = Join-Path $root "packaging\man\pixel-backup.1.txt"
if (Test-Path $manual) {
    Copy-Item $manual (Join-Path (Join-Path $root $Output) "HANDBUCH.txt") -Force
}

Write-Host ""
Write-Host "Fertig: $(Join-Path $root $Output)\PixelBackup.exe" -ForegroundColor Green
Write-Host "Kommandozeile: PixelBackup.exe --help   (Handbuch: PixelBackup.exe manual)"
Write-Host "adb wird beim ersten Start selbst nachgeladen, falls es fehlt."
