param(
  [string]$Wav = "zh-meeting.wav",
  [string]$Exe = "$PSScriptRoot\..\artifacts\publish\Voxlet.exe"
)
$ErrorActionPreference = "Stop"
$S = $PSScriptRoot
. "$S\gui.ps1"
$wavPath = Join-Path "$S\audio" $Wav
if (-not (Test-Path $wavPath)) { & "$S\make-test-audio.ps1" }
$seconds = ((Get-Item $wavPath).Length - 44) / 32000.0
$env:VOXLET_DATA_DIR = Join-Path ([IO.Path]::GetTempPath()) ("voxlet-e2e-" + [guid]::NewGuid().ToString("N"))
$log = Join-Path $env:VOXLET_DATA_DIR "debug.log"
$mirror = Join-Path $S "target-text.txt"

if (Get-Process Voxlet -ErrorAction SilentlyContinue) { throw "Close the Voxlet test instance before running this script." }
$env:VOXLET_FAKE_MIC = $wavPath
$env:VOXLET_DEBUG = "1"
$app = Start-Process $Exe -PassThru
Remove-Item Env:\VOXLET_FAKE_MIC
Remove-Item Env:\VOXLET_DEBUG
Start-Sleep -Seconds 8

$target = Start-Process powershell -ArgumentList "-NoProfile -STA -File `"$S\testtarget.ps1`"" -PassThru
$win = $null
for ($i = 0; $i -lt 60 -and -not $win; $i++) { Start-Sleep -Milliseconds 250; $win = Find-Windows -Title "VoiceInput Test Window" | Select-Object -First 1 }
Start-Sleep -Milliseconds 800
[GuiTest]::SetForegroundWindow($win.Hwnd) | Out-Null
Start-Sleep -Milliseconds 600
[GuiTest]::SetCursorPos($win.Left + 200, $win.Top + 200) | Out-Null
$screen = [System.Windows.Forms.Screen]::FromPoint((New-Object System.Drawing.Point ($win.Left + 200), ($win.Top + 200)))
$wa = $screen.WorkingArea
$shot = @{ Left = [int]($wa.Left + $wa.Width / 2 - 340); Top = [int]($wa.Bottom - 150); Width = 680; Height = 150 }

function Tap { Send-Key 0xA5; Start-Sleep -Milliseconds 80; Send-Key 0xA5 -Up }

"--- 1. double tap = hands-free, tap again = finish"
Tap; Start-Sleep -Milliseconds 150; Tap
Start-Sleep -Milliseconds 1200
Save-ScreenRegion @shot -Path "$S\hf-overlay-locked.png"
Start-Sleep -Milliseconds ([int](($seconds - 1.2 + 0.6) * 1000))
Tap
Start-Sleep -Milliseconds 1500
"text: [$([System.IO.File]::ReadAllText($mirror, [System.Text.Encoding]::UTF8))]"

"--- 2. hands-free, then Esc = cancel (nothing typed)"
$before = [System.IO.File]::ReadAllText($mirror, [System.Text.Encoding]::UTF8)
Tap; Start-Sleep -Milliseconds 150; Tap
Start-Sleep -Milliseconds 1500
Send-Key 0x1B; Send-Key 0x1B -Up
Start-Sleep -Milliseconds 300
Save-ScreenRegion @shot -Path "$S\hf-overlay-cancel.png"
Start-Sleep -Milliseconds 1500
$after = [System.IO.File]::ReadAllText($mirror, [System.Text.Encoding]::UTF8)
"unchanged after Esc: $($before -eq $after)"

"--- 3. a single short tap does nothing"
Tap
Start-Sleep -Milliseconds 1500
"unchanged after one tap: $($after -eq [System.IO.File]::ReadAllText($mirror, [System.Text.Encoding]::UTF8))"

"--- debug.log"
Get-Content $log -Encoding UTF8
Stop-Process -Id $target.Id -Force
Stop-Process -Id $app.Id -Force
