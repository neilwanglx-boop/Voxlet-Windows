using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VoiceInput.Core;
using VoiceInput.UI;

namespace VoiceInput;

/// <summary>Owns the dictation flow (hotkey → record → transcribe → type) plus the tray icon, overlay and main window.</summary>
public sealed class AppController : IDisposable
{
    private enum State
    {
        Idle,
        Recording,
        Processing,
    }

    /// <summary>Shorter presses count as taps (two taps = hands-free mode).</summary>
    private static readonly TimeSpan TapThreshold = TimeSpan.FromSeconds(0.3);
    private static readonly TimeSpan DoubleTapWindow = TimeSpan.FromSeconds(0.45);
    /// <summary>Keep recording briefly after release so the last syllable isn't cut off.</summary>
    private static readonly TimeSpan TrailingAudio = TimeSpan.FromMilliseconds(250);
    /// <summary>Delay the pill slightly so accidental taps don't flash it.</summary>
    private static readonly TimeSpan OverlayDelay = TimeSpan.FromMilliseconds(120);
    /// <summary>Segoe Fluent Icons "Warning".</summary>
    private const string ErrorGlyph = "\uE7BA";

    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Settings settings = Settings.Shared;
    private readonly AppModel model;
    private readonly ModelStore store;
    private readonly SpeechEngine engine = new();
    private readonly HotkeyHook hook = new();
    private readonly OverlayWindow overlay = new();
    private readonly TrayIcon tray;
    private readonly FieldWatch fieldWatch = new();
    private readonly CorrectionLearner learner = CorrectionLearner.Shared;
    private readonly DispatcherTimer flashTimer;
    private readonly DispatcherTimer overlayTimer;
    private readonly DispatcherTimer memoryTimer;
    /// <summary>Private bytes right after the model loaded: the yardstick for <see cref="FreeMemoryIfIdle"/>.</summary>
    private long modelMemory;
    private readonly HwndSource clipboardOwner;
    private MainWindow? mainWindow;

    private State state = State.Idle;
    private bool locked;
    private DictationSession? session;
    private DateTime pressStartedAt;
    private DateTime recordingStartedAt;
    private DateTime? lastTapEndedAt;
    private bool ignoreNextRelease;
    private int loadGeneration;

    public AppModel Model => model;

    public AppController(AppModel model)
    {
        this.model = model;
        store = model.Store;
        tray = new TrayIcon(model, () => ShowMainWindow(), () => ShowMainWindow(Page.Settings), text => CopyToClipboard(text, flash: true), Quit);
        flashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        flashTimer.Tick += (_, _) =>
        {
            flashTimer.Stop();
            if (state == State.Idle) overlay.HidePill();
        };
        overlayTimer = new DispatcherTimer { Interval = OverlayDelay };
        overlayTimer.Tick += (_, _) =>
        {
            overlayTimer.Stop();
            if (state == State.Recording) overlay.ShowPill();
        };
        memoryTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        memoryTimer.Tick += (_, _) => FreeMemoryIfIdle();
        // The clipboard needs an owner window that lives as long as the app.
        clipboardOwner = new HwndSource(new HwndSourceParameters("VoiceInputClipboard") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
    }

    public void Start(bool background)
    {
        hook.Hotkey = settings.Hotkey;
        // Hook events arrive on the hook's own thread; hand them to the UI thread so the hook returns immediately.
        hook.Pressed += () => dispatcher.InvokeAsync(HotkeyPressed);
        hook.Released += () => dispatcher.InvokeAsync(HotkeyReleased);
        hook.OtherKey += vk => dispatcher.InvokeAsync(() => OtherKeyPressed(vk));
        try
        {
            hook.Install();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Voxlet", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        UpdateEngineHotwords();
        DashScopeAsr.ApplySettings(settings.DashScopeModel, settings.DashScopeKnownModels);
        DeepSeek.Current = AiServices.Backend(settings.AiService);
        // Subscribed before any window, so Settings already sees the new service when it refreshes.
        settings.PropertyChanged += OnSettingsChanged;
        store.ModelsChanged += LoadEngine;
        LoadEngine();
        if (model.Model.IsCloud && DashScopeAsr.HasKey) _ = RefreshCloudModelsAsync();
        fieldWatch.Finished += outcome => dispatcher.InvokeAsync(() => learner.Consider(outcome));
        learner.WordsLearned += ShowWordsLearned;
        tray.Show();

        // Behave like a normal app when opened by the user; stay quiet when started at sign-in, unless setup is needed.
        if (!background || !model.Model.IsDownloaded || !model.MicrophoneReady) ShowMainWindow();
        settings.HasLaunchedBefore = true;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Settings.Language):
            case nameof(Settings.Model):
                LoadEngine();
                break;
            case nameof(Settings.Theme):
                App.ApplyTheme(settings.Theme);
                break;
            case nameof(Settings.Vocabulary):
                UpdateEngineHotwords();
                break;
            case nameof(Settings.DashScopeModel):
                DashScopeAsr.ApplySettings(settings.DashScopeModel, settings.DashScopeKnownModels);
                break;
            case nameof(Settings.AiService):
                DeepSeek.Current = AiServices.Backend(settings.AiService);
                break;
            case nameof(Settings.Hotkey):
                hook.Hotkey = settings.Hotkey;
                tray.ShowHint("Shortcut changed", $"Now hold {settings.HotkeyTitle} to speak.");
                break;
        }
    }

    private void UpdateEngineHotwords()
    {
        var vocab = new Vocabulary(settings.Vocabulary);
        engine.Hotwords = model.Model.IsCloud ? vocab.Hotwords : vocab.AsrHotwords;
    }

    public void RefreshCloudModel()
    {
        LoadEngine();
        if (model.Model.IsCloud && DashScopeAsr.HasKey) _ = RefreshCloudModelsAsync();
    }

    public async Task<DashScopeAsr.DiscoveryResult> RefreshCloudModelsAsync()
    {
        var result = await DashScopeAsr.DiscoverModelsAsync();
        await dispatcher.InvokeAsync(() =>
        {
            if (result.VerifiedModels.Count > 0)
            {
                settings.DashScopeKnownModels = result.VerifiedModels;
                DashScopeAsr.ApplySettings(settings.DashScopeModel, settings.DashScopeKnownModels);
            }
        });
        return result;
    }

    private void ShowWordsLearned(System.Collections.Generic.IReadOnlyList<CorrectionPair> pairs)
    {
        var title = pairs.Count == 1 ? "Voxlet learned a word" : $"Voxlet learned {pairs.Count} words";
        var summary = string.Join(", ", pairs);
        var body = $"{summary} — click here to undo (won't learn again).";
        tray.ShowHint(title, body, () =>
        {
            if (learner.UndoLearned(pairs)) Flash($"Undid: {summary}", "\uE7A7");
            else ShowMainWindow(Page.Vocabulary);
        });
    }

    // ---- Main window ----

    public void ShowMainWindow(Page? page = null)
    {
        if (mainWindow == null)
        {
            mainWindow = new MainWindow(model);
            mainWindow.HiddenToTray += () =>
            {
                if (settings.HasSeenTrayHint) return;
                settings.HasSeenTrayHint = true;
                tray.ShowHint("Voxlet is still running", $"Hold {settings.HotkeyTitle} any time to speak. Click the icon in the notification area to open the window again.");
            };
        }
        if (page != null) model.Page = page.Value;
        model.RefreshPermissions();
        mainWindow.ShowAndActivate();
    }

    // ---- Hotkey ----

    private void HotkeyPressed()
    {
        DebugLog.Write($"hotkey down, state={state} locked={locked}");
        switch (state)
        {
            case State.Idle:
                pressStartedAt = DateTime.Now;
                BeginRecording();
                break;
            case State.Recording when locked:
                ignoreNextRelease = true;
                FinishRecording();
                break;
        }
    }

    private void HotkeyReleased()
    {
        DebugLog.Write($"hotkey up, state={state} locked={locked} held={(DateTime.Now - pressStartedAt).TotalMilliseconds:0} ms");
        if (ignoreNextRelease)
        {
            ignoreNextRelease = false;
            return;
        }
        if (state != State.Recording || locked) return;
        if (DateTime.Now - pressStartedAt < TapThreshold)
        {
            if (lastTapEndedAt is { } last && DateTime.Now - last < DoubleTapWindow)
            {
                lastTapEndedAt = null;
                locked = true;
                hook.SwallowEscape = true;
                overlay.Locked = true;
                overlayTimer.Stop();
                overlay.ShowPill();
            }
            else
            {
                lastTapEndedAt = DateTime.Now;
                CancelRecording();
            }
            return;
        }
        FinishRecording();
    }

    private void OtherKeyPressed(int vk)
    {
        if (state != State.Recording) return;
        if (!locked)
        {
            // The hotkey is being used as part of a shortcut, not for dictation.
            CancelRecording();
        }
        else if (vk == Native.VK_ESCAPE)
        {
            CancelRecording();
            Flash("Cancelled", "\uE711");
        }
    }

    // ---- Dictation ----

    private void BeginRecording()
    {
        if (!engine.IsReady)
        {
            Flash(model.ModelStatusText, "\uE916");
            if (model.ModelStatus is ModelStatus.NeedsDownload or ModelStatus.Failed) ShowMainWindow(model.Model.IsCloud ? Page.Settings : Page.Home);
            return;
        }
        model.RefreshPermissions();
        if (!model.HasMicrophone)
        {
            Flash("No microphone found", "\uE720");
            return;
        }
        if (!model.MicrophoneAllowed)
        {
            Flash("Allow desktop apps to use the microphone in Windows Settings first", "\uE720");
            MicrophonePrivacy.OpenSettings();
            return;
        }

        flashTimer.Stop();
        var translate = settings.TranslateToEnglish;
        // Whisper is slower than speech on this kind of laptop, so it shows no text until release.
        overlay.Reset(engine.LivePreview
            ? translate ? "Speak Chinese… (types English)" : "Listening…"
            : translate ? "Speak Chinese… English appears when you release" : "Listening… text appears when you release");
        IAudioSource source;
        try
        {
            // Test hook: play a WAV file instead of the microphone.
            var fake = Environment.GetEnvironmentVariable("VOXLET_FAKE_MIC");
            source = !string.IsNullOrEmpty(fake) && File.Exists(fake) ? new FileAudioSource(fake) : new MicrophoneSource();
        }
        catch (Exception ex)
        {
            Flash(ex.Message, "\uE7BA");
            return;
        }
        var current = new DictationSession(engine, source);
        // With AI proofreading, each finished segment is proofread while you keep talking,
        // so a long dictation isn't proofread all at once after release.
        if (!translate && settings.AiProofread && DeepSeek.HasKey)
        {
            var language = settings.Language;
            var removeFillers = settings.RemoveFillers;
            var vocabulary = new Vocabulary(settings.Vocabulary);
            current.SegmentProcessor = (raw, isLast) => DeepSeek.ProofreadSegmentAsync(raw, isLast, language, vocabulary, removeFillers);
            current.FinalProcessor = (prior, tail) => DeepSeek.ProofreadFinalWithContextAsync(prior, tail, language, vocabulary, removeFillers);
        }
        if (translate || current.SegmentProcessor != null) DeepSeek.Warm();
        if (model.Model.IsCloud) DashScopeAsr.Warm();
        current.Partial += text => dispatcher.InvokeAsync(() =>
        {
            if (session == current && state == State.Recording) overlay.SetText(text);
        });
        current.Level += level => dispatcher.InvokeAsync(() =>
        {
            if (session == current) overlay.PushLevel(level);
        });
        try
        {
            current.Start();
        }
        catch (Exception ex)
        {
            current.Dispose();
            Flash(ex.Message, "\uE7BA");
            return;
        }
        session = current;
        fieldWatch.Stop();
        recordingStartedAt = DateTime.Now;
        locked = false;
        SetState(State.Recording);
        overlayTimer.Stop();
        overlayTimer.Start();
    }

    private async void FinishRecording()
    {
        var current = session;
        if (current == null) return;
        session = null;
        overlayTimer.Stop();
        var duration = (DateTime.Now - recordingStartedAt).TotalSeconds;
        SetState(State.Processing);
        overlay.SetPhase(OverlayWindow.Phase.Processing);
        overlay.ShowPill();

        var language = settings.Language;
        var removeFillers = settings.RemoveFillers;
        var vocabulary = new Vocabulary(settings.Vocabulary);
        // Translating English into English is pointless; otherwise translation wins over proofreading.
        var translate = settings.TranslateToEnglish && language != "en";
        var proofreadWhileRecording = current.SegmentProcessor != null;
        var proofreadAfter = !translate && !proofreadWhileRecording && settings.AiProofread && DeepSeek.HasKey;
        var tone = settings.EnglishTone;
        if (!engine.LivePreview) overlay.SetText($"Transcribing with {engine.LoadedModel?.ShortName}…");
        else if (proofreadWhileRecording) overlay.SetText("AI proofreading…");
        try
        {
            // Adaptive trailing pad: if the speaker was already silent right before release, skip unnecessary waiting.
            var remainingPad = Math.Max(0, (int)TrailingAudio.TotalMilliseconds - current.TrailingSilenceMs);
            if (remainingPad > 0) await Task.Delay(remainingPad);
            var text = await current.FinishAsync();
            DebugLog.Write($"recognised in {current.FinalDecodeTime.TotalMilliseconds:0} ms (reused={current.ReusedLiveResult}), " +
                           $"segment processing {current.ProcessingTime.TotalMilliseconds:0} ms: {text}");
            // Proofread segments were already tidied (and multi-segment joins repunctuated in FinalProcessor).
            if (!proofreadWhileRecording) text = TextCleaner.Tidy(text, language, vocabulary, removeFillers);
            if (text.Length == 0)
            {
                SetState(State.Idle);
                Flash("Didn't catch that. Try again?", "\uE946");
                return;
            }
            var appName = ForegroundApp.Name(Native.GetForegroundWindow());
            string? original = null;
            if (translate)
            {
                overlay.SetText("Translating to English…");
                try
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var english = await DeepSeek.TranslateAsync(text, tone, appName, vocabulary.Terms);
                    DebugLog.Write($"translated in {clock.ElapsedMilliseconds} ms: {english}");
                    original = text;
                    text = english;
                }
                catch (Exception ex)
                {
                    // Never type Chinese into what is probably an English conversation; hand it over instead.
                    settings.Record(text, duration, appName);
                    TextInserter.Copy(text, clipboardOwner.Handle);
                    SetState(State.Idle);
                    Flash($"Translation failed: {ex.Message}. The Chinese is on the clipboard", ErrorGlyph);
                    return;
                }
            }
            else if (proofreadAfter)
            {
                overlay.SetText("AI proofreading…");
                // Same language either way, so on any failure the local text is typed as is.
                try
                {
                    text = await DeepSeek.ProofreadAsync(text, vocabulary.Terms);
                }
                catch (Exception ex)
                {
                    DebugLog.Write("proofread failed: " + ex.Message);
                }
            }

            // Type first; bookkeeping (history file, window refresh) can wait a moment.
            var target = Native.GetForegroundWindow();
            var typeable = ForegroundApp.CanTypeInto(target);
            SetState(State.Idle);
            overlay.HidePill();
            var inserted = typeable && TextInserter.Insert(text, clipboardOwner.Handle);
            settings.Record(text, duration, ForegroundApp.Name(target), original);
            if (inserted && settings.LearningMode != LearningMode.Off) fieldWatch.Start(text, target, ForegroundApp.Name(target) ?? "", translated: original != null);
            if (!inserted)
            {
                TextInserter.Copy(text, clipboardOwner.Handle);
                Flash(typeable ? "Couldn't type here. Copied to clipboard, press Ctrl+V" : "This window runs as administrator. Copied to clipboard, press Ctrl+V","\uE8C8");
            }
        }
        catch (Exception ex)
        {
            SetState(State.Idle);
            Flash("Recognition failed: " + ex.Message, "\uE7BA");
        }
        finally
        {
            current.Dispose();
            if (state == State.Processing) SetState(State.Idle);
            RestartMemoryTimer();
        }
    }

    private void CancelRecording()
    {
        overlayTimer.Stop();
        var current = session;
        session = null;
        current?.Dispose();
        locked = false;
        SetState(State.Idle);
        overlay.HidePill();
        RestartMemoryTimer();
    }

    private void SetState(State value)
    {
        state = value;
        // Esc cancels hands-free dictation, and only then is it kept from the app in front.
        hook.SwallowEscape = value == State.Recording && locked;
        model.Phase = value switch
        {
            State.Recording => DictationPhase.Recording,
            State.Processing => DictationPhase.Processing,
            _ => DictationPhase.Idle,
        };
    }

    private void Flash(string message, string glyph = "\uE946")
    {
        overlay.SetPhase(OverlayWindow.Phase.Message, message, glyph);
        overlay.ShowPill();
        flashTimer.Stop();
        flashTimer.Start();
    }

    public void CopyToClipboard(string text, bool flash)
    {
        TextInserter.Copy(text, clipboardOwner.Handle);
        if (flash) Flash("Copied to clipboard", "\uE8C8");
    }

    // ---- Model ----

    /// <summary>Loads the model in the background; reloading on language change. Older loads that finish late are ignored.</summary>
    private void LoadEngine()
    {
        var generation = ++loadGeneration;
        var speechModel = model.Model;
        UpdateEngineHotwords();
        if (!speechModel.IsDownloaded)
        {
            engine.Unload();
            model.ModelStatus = ModelStatus.NeedsDownload;
            return;
        }
        model.ModelError = null;
        model.ModelStatus = ModelStatus.Preparing;
        var language = settings.Language;
        Task.Run(() => engine.Load(speechModel, language)).ContinueWith(task => dispatcher.InvokeAsync(() =>
        {
            if (generation != loadGeneration) return;
            if (task.Exception is { } error)
            {
                model.ModelError = error.InnerException?.Message ?? error.Message;
                model.ModelStatus = ModelStatus.Failed;
            }
            else
            {
                model.ModelStatus = ModelStatus.Ready;
                modelMemory = PrivateBytes();
            }
        }));
    }

    // ---- Memory ----

    /// <summary>Growth past the freshly loaded model that makes an idle minute worth a reload.</summary>
    private const long MemoryGrowthLimit = 300L << 20;

    private void RestartMemoryTimer()
    {
        memoryTimer.Stop();
        memoryTimer.Start();
    }

    /// <summary>
    /// A minute after the last dictation, if the process has grown well past the freshly loaded model (ONNX Runtime keeps
    /// the working memory of every long decode), recreate the model to give that memory back. Dictating during the
    /// reload still works; the text just waits for the model.
    /// </summary>
    private void FreeMemoryIfIdle()
    {
        memoryTimer.Stop();
        if (state != State.Idle || modelMemory == 0 || !engine.IsReady) return;
        var used = PrivateBytes();
        if (used - modelMemory < MemoryGrowthLimit) return;
        DebugLog.Write($"memory {used >> 20} MB, {modelMemory >> 20} MB after loading: reloading the model");
        var generation = loadGeneration;
        Task.Run(engine.Reload).ContinueWith(task => dispatcher.InvokeAsync(() =>
        {
            if (generation != loadGeneration) return;
            if (task.Exception != null)
            {
                LoadEngine();
                return;
            }
            modelMemory = PrivateBytes();
            DebugLog.Write($"memory after reload {modelMemory >> 20} MB");
        }));
    }

    private static long PrivateBytes()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    public async void DownloadOrRetryModel()
    {
        if (store.IsDownloading)
        {
            store.Cancel();
            return;
        }
        if (model.Model.IsDownloaded)
        {
            LoadEngine();
            return;
        }
        await store.DownloadAsync(model.Model);
    }

    public void DeleteModel()
    {
        engine.Unload();
        store.Delete(model.Model);
    }

    // ---- Lifetime ----

    public void Quit()
    {
        Dispose();
        Application.Current.Shutdown();
    }

    public void Dispose()
    {
        hook.Dispose();
        fieldWatch.Stop();
        session?.Dispose();
        tray.Dispose();
        engine.Dispose();
        if (mainWindow != null)
        {
            mainWindow.AllowClose = true;
            mainWindow.Close();
        }
        overlay.Close();
        clipboardOwner.Dispose();
    }
}
