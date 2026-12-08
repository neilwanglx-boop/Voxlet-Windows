param(
  [string]$Wav = "zh-trip.wav",
  [double]$HoldExtra = 0.6,      # keep holding this long after the recording ends
  [string]$Exe = "$PSScriptRoot\..\artifacts\publish\Voxlet.exe",
  [double]$LoadSeconds = 8,      # wait for the model to load (Whisper: ~20)
  [double]$TextTimeout = 4       # how long to wait for text after release
)
$ErrorActionPreference = "Stop"
$S = $PSScriptRoot
. "$S\gui.ps1"
$wavPath = Join-Path "$S\audio" $Wav
if (-not (Test-Path $wavPath)) { & "$S\make-test-audio.ps1" }
$seconds = ((Get-Item $wavPath).Length - 44) / 32000.0
$env:VOXLET_DATA_DIR = Join-Path ([IO.Path]::GetTempPath()) ("voxlet-e2e-" + [guid]::NewGuid().ToString("N"))
$log = Join-Path $env:VOXLET_DATA_DIR "debug.log"

if (Get-Process Voxlet -ErrorAction SilentlyContinue) { throw "Close the Voxlet test instance before running this script." }
$env:VOXLET_FAKE_MIC = $wavPath
$env:VOXLET_DEBUG = "1"
$app = Start-Process $Exe -PassThru
Remove-Item Env:\VOXLET_FAKE_MIC
Remove-Item Env:\VOXLET_DEBUG
Start-Sleep -Milliseconds ([int]($LoadSeconds * 1000))

$target = Start-Process powershell -ArgumentList "-NoProfile -STA -File `"$S\testtarget.ps1`"" -PassThru
$win = $null
for ($i = 0; $i -lt 60 -and -not $win; $i++) { Start-Sleep -Milliseconds 250; $win = Find-Windows -Title "VoiceInput Test Window" | Select-Object -First 1 }
Start-Sleep -Milliseconds 800
if (-not $win) { throw "test window not found" }
[GuiTest]::SetForegroundWindow($win.Hwnd) | Out-Null
Start-Sleep -Milliseconds 600
$fg = [GuiTest]::GetForegroundWindow()
"foreground is test window: $($fg -eq $win.Hwnd) (hwnd $($win.Hwnd))"

# Overlay sits bottom-centre of the monitor under the mouse; park the mouse over the test window's monitor.
[GuiTest]::SetCursorPos($win.Left + 200, $win.Top + 200) | Out-Null
$screen = [System.Windows.Forms.Screen]::FromPoint((New-Object System.Drawing.Point ($win.Left + 200), ($win.Top + 200)))
$wa = $screen.WorkingArea
$shot = @{ Left = [int]($wa.Left + $wa.Width / 2 - 340); Top = [int]($wa.Bottom - 150); Width = 680; Height = 150 }

$clock = [Diagnostics.Stopwatch]::StartNew()
Send-Key 0xA5                                  # right Alt down
Start-Sleep -Milliseconds 1500
Save-ScreenRegion @shot -Path "$S\e2e-overlay-1.png"
Start-Sleep -Milliseconds ([int](($seconds - 1.5) * 1000 * 0.6))
Save-ScreenRegion @shot -Path "$S\e2e-overlay-2.png"
Start-Sleep -Milliseconds ([int](($seconds * 0.4 + $HoldExtra) * 1000))
Send-Key 0xA5 -Up                              # release
$released = $clock.ElapsedMilliseconds
Start-Sleep -Milliseconds 120
Save-ScreenRegion @shot -Path "$S\e2e-overlay-3.png"
Start-Sleep -Milliseconds 900
Save-ScreenRegion @shot -Path "$S\e2e-overlay-4.png"

# Wait for the text to land.
$text = ""
$landed = -1
$mirror = Join-Path $S "target-text.txt"
for ($i = 0; $i -lt [int]($TextTimeout * 20); $i++) {
  Start-Sleep -Milliseconds 50
  $text = [System.IO.File]::ReadAllText($mirror, [System.Text.Encoding]::UTF8)
  if ($text) { $landed = $clock.ElapsedMilliseconds - $released; break }
}
Start-Sleep -Milliseconds 400
$text = [System.IO.File]::ReadAllText($mirror, [System.Text.Encoding]::UTF8)
Save-WindowShot -Hwnd $win.Hwnd -Path "$S\e2e-target.png"
"released after $released ms; text appeared $landed ms after release (incl. 250 ms trailing audio)"
"text: $text"

$history = Get-Content "$env:VOXLET_DATA_DIR\history.json" -Raw -Encoding UTF8 | ConvertFrom-Json
"history[0]: $($history[0].Text) | app=$($history[0].AppName) | duration=$($history[0].Duration)"
if (Test-Path $log) { "--- debug.log"; Get-Content $log -Encoding UTF8 | Select-Object -Last 12 }

Stop-Process -Id $target.Id -Force
Stop-Process -Id $app.Id -Force
