<#
Generates the test recordings in tests\audio with the voices built into Windows (16 kHz mono WAV).
All phrases below are synthetic fixtures generated on demand.
#>
Add-Type -AssemblyName System.Speech
$dir = Join-Path $PSScriptRoot "audio"
New-Item -ItemType Directory -Force $dir | Out-Null
$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$items = @(
  @{ Name = "zh-trip";    Voice = "Microsoft Huihui Desktop"; Text = "明天上午九点我去图书馆，下午三点去公园散步。记得提醒我带上水和雨伞。" },
  @{ Name = "zh-mixed";   Voice = "Microsoft Huihui Desktop"; Text = "我刚用 Swift 写了一个应用，在 macOS 上运行得很好，下周发布到 App Store。" },
  @{ Name = "zh-meeting"; Voice = "Microsoft Huihui Desktop"; Text = "嗯，记得带上电脑，会议室在三楼。" },
  @{ Name = "zh-time";    Voice = "Microsoft Huihui Desktop"; Text = "我们下午三点开会，五点半结束。" },
  @{ Name = "en-update";  Voice = "Microsoft Zira Desktop";   Text = "Hey team, a quick update on the project. We are on track for Friday, and the demo is ready." },
  @{ Name = "zh-long";    Voice = "Microsoft Huihui Desktop"; Text = "我们打算在周六办一次社区读书会。上午先把桌椅摆好，再准备几本适合不同年龄的书。活动开始以后，每个人先读一小段自己喜欢的内容，然后说说为什么喜欢。中午大家可以到院子里休息。下午我们用彩纸做书签，并把作品放在门口的小桌上。结束前请记得把借来的书放回书架。" }
)
foreach ($item in $items) {
  $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
  $synth.SelectVoice($item.Voice)
  $path = Join-Path $dir ($item.Name + ".wav")
  $synth.SetOutputToWaveFile($path, $format)
  $synth.Speak($item.Text)
  $synth.Dispose()
  "{0,-12} {1,5:0.0} s" -f $item.Name, (((Get-Item $path).Length - 44) / 32000)
}
