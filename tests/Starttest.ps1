<#
 Startet die fertige EXE und prueft, was erst an der EXE selbst zu sehen ist.

 WOZU: Mit Native AOT wird ungenutzter Code weggelassen und die Grafik-DLLs
 stecken in der EXE. Fehlt dort etwas, uebersetzt alles fehlerfrei - und erst
 beim Start bleibt das Fenster aus. Das faellt sonst niemandem auf, bis die EXE
 verteilt ist.

 Nur fuer die Windows-EXE - unter Linux prueft build.yml den Start unter X11.
 Laeuft unter Windows PowerShell 5.1 und PowerShell 7. Das Programm wird am
 Ende beendet. Uebernommen vom COMPULAN Skript-Launcher.
#>
param(
    [string]$Exe = (Join-Path (Get-Location) 'publish\win-x64\PixelBackup.exe'),
    [ValidateSet('aot', 'selfcontained')]
    [string]$Bauart = 'aot'
)
$ErrorActionPreference = 'Stop'
$script:fehler = 0
function Pruefe($text, $ok, $detail) {
    if ($ok) { Write-Host "  [OK]   $text" }
    else { $script:fehler++; Write-Host "  [FAIL] $text$(if ($detail) { "  -> $detail" })" }
}

$soll = ([xml](Get-Content 'Directory.Build.props')).Project.PropertyGroup.Version | Where-Object { $_ }

function Teste($exe, $titel, $ordner) {
    Write-Host "== $(Split-Path $exe -Leaf) ($([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"
    Pruefe 'keine DLL liegt daneben' (-not (Get-ChildItem (Split-Path $exe) -Filter *.dll))

    $nummer = (Get-Item $exe).VersionInfo.ProductVersion
    Pruefe "Dateieigenschaften nennen $soll" ("$nummer".StartsWith($soll)) $nummer

    $uhr = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $exe -PassThru
    while ($uhr.Elapsed.TotalSeconds -lt 60 -and -not $p.HasExited) {
        $p.Refresh()
        if ($p.MainWindowHandle -ne 0 -and $p.MainWindowTitle) { break }
        Start-Sleep -Milliseconds 50
    }
    $dauer = $uhr.ElapsedMilliseconds
    Pruefe "Fenster `"$titel...`" erscheint" ("$($p.MainWindowTitle)".StartsWith($titel)) "$($p.MainWindowTitle)"
    Write-Host "         nach $dauer ms"

    if (-not $p.HasExited) {
        Start-Sleep -Seconds 3      # zeichnen, nach adb und Geraeten suchen
        $p.Refresh()
        Pruefe 'laeuft nach drei Sekunden noch' (-not $p.HasExited)
        $geladen = @($p.Modules | Where-Object { $_.ModuleName -match '^(libSkiaSharp|libHarfBuzzSharp|av_libglesv2)\.dll$' })
        Pruefe 'Grafik-DLLs sind geladen' ($geladen.Count -eq 3) ($geladen.ModuleName -join ', ')
        if ($Bauart -eq 'aot') {
            $falsch = @($geladen | Where-Object { $_.FileName -notmatch "\\$ordner\\nativ\\[0-9a-f]{16}\\" })
            Pruefe '... und zwar die aus der EXE' ($geladen.Count -and -not $falsch) ($falsch.FileName -join ', ')
        }
        $p | Stop-Process -Force
        $p.WaitForExit()
    }
}

Teste $Exe 'Pixel Backup' 'PixelBackup'

Write-Host ''
if ($script:fehler) { Write-Host "::error::Starttest: $script:fehler Fehler."; exit 1 }
Write-Host 'Starttest bestanden.'
exit 0
