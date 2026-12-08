# A throwaway window with one big text box: the place dictated text should land during tests.
# It mirrors its text into target-text.txt every 100 ms, so the test reads exactly what the box holds.
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
$out = Join-Path $PSScriptRoot "target-text.txt"
Set-Content -Path $out -Value "" -Encoding UTF8 -NoNewline
$form = New-Object System.Windows.Forms.Form
$form.Text = "VoiceInput Test Window"
$form.Width = 760
$form.Height = 360
$form.StartPosition = "Manual"
$form.Left = 120
$form.Top = 120
$box = New-Object System.Windows.Forms.TextBox
$box.Multiline = $true
$box.Dock = "Fill"
$box.Font = New-Object System.Drawing.Font("Microsoft YaHei UI", 14)
$box.ScrollBars = "Vertical"
$form.Controls.Add($box)
$last = ""
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 100
$timer.Add_Tick({
  if ($box.Text -ne $script:last) {
    $script:last = $box.Text
    [System.IO.File]::WriteAllText($out, $box.Text, [System.Text.Encoding]::UTF8)
  }
})
$timer.Start()
$form.Add_Shown({ $form.Activate(); $box.Focus() })
[System.Windows.Forms.Application]::Run($form)
