# ScreenLens installer: check what this PC already has. Writes key=value lines to the file given as the first argument.
# Runs without admin rights. Keep this file ASCII (Windows PowerShell 5.1 reads BOM-less files as ANSI).
param([string]$out)
$r = @()
try {
    $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
    $langs = [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | ForEach-Object { $_.LanguageTag }
    $r += 'ocr=' + ($langs -join ',')
} catch { $r += 'ocr=?' }

$g = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '*NVIDIA*' } | Select-Object -First 1
if ($g) {
    $r += 'gpu=' + $g.Name
    # Windows driver version 32.0.15.9144 -> NVIDIA version 591.44
    try {
        $p = $g.DriverVersion.Split('.'); $s = $p[2] + $p[3]; $s = $s.Substring($s.Length - 5)
        $r += 'gpuver=' + $s.Substring(0, 3) + '.' + $s.Substring(3)
        $r += 'gpumajor=' + [int]$s.Substring(0, 3)
    } catch { $r += 'gpumajor=0' }
} else { $r += 'gpu=' }

$rb = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') -or
      (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired')
$r += 'reboot=' + [int]$rb

try { $d = Get-PSDrive -Name $env:LOCALAPPDATA.Substring(0, 1); $r += 'freegb=' + [int]($d.Free / 1GB) } catch { $r += 'freegb=-1' }

$r | Set-Content -Path $out -Encoding ASCII
