# Voxlet for Windows

Voxlet is a Windows tray app for push-to-talk dictation. Hold Right Alt, speak, and release to insert the transcript into the focused text field. Double-press the shortcut for hands-free dictation, or press Escape to cancel.

The default speech engine is local SenseVoice. Voxlet also supports user-configured Alibaba DashScope cloud transcription and optional proofreading or Chinese-to-English translation through DeepSeek or Grok.

## Run on Windows

1. Use an x64 version of Windows supported by [.NET 10](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions). Install the [x64 .NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
2. Extract the entire Windows x64 ZIP into a new folder and run `Voxlet.exe`. Keep its DLLs beside the executable.
3. Allow desktop app microphone access in Windows Settings, then use the Home page to download SenseVoice (about 228 MiB). Once the model is present, local dictation works offline.
4. Hold Right Alt in a text field and release after speaking. Change the microphone, language, or shortcut in Settings. Exit from the tray icon.

This edition uses `%APPDATA%\Voxlet` for its own settings and `%LOCALAPPDATA%\Voxlet\Models` for model files. A fresh profile starts with an empty vocabulary, history, and correction-learning state. Data from older editions is not imported.

![Voxlet Home before first use](docs/images/first-run.png)

## Cloud services and privacy

- **Local dictation** processes audio on the computer. Model downloads connect to the model host.
- **Cloud dictation** is enabled by choosing the DashScope engine and adding your own key. Voxlet sends audio and configured vocabulary to DashScope. Costs and available models depend on the user's account.
- **Optional proofreading and English translation** send transcript text and relevant vocabulary to the selected DeepSeek or Grok service when enabled. Translation can also send an application name to help select a tone.
- API keys are written to Windows Credential Manager under `Voxlet/Windows/`. Use the Settings UI to add or remove your own keys. A new installation comes without credentials or a user-specific service URL.
- History, vocabulary, and learned corrections stay in the local profile. Settings and History provide controls to disable learning or clear history. Optional diagnostic logs can contain dictated text. Review logs before sharing them.

## Build from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and run in PowerShell:

```powershell
.\build.ps1
```

The script fetches the pinned Windows dependencies from NuGet and verifies their SHA-512 checksums. It then publishes to `artifacts\publish`. Use `-OutputDirectory` to choose another new or empty output folder. Building does not install or launch the app. See [tests](tests/README.md) for verification commands.

## License

Voxlet source code is distributed under the [MIT License](LICENSE). See [third-party notices](THIRD-PARTY-NOTICES.md) for dependency and model terms.
