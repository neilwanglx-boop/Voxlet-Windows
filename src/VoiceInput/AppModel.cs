using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using VoiceInput.Core;

namespace VoiceInput;

public enum DictationPhase
{
    Idle,
    Recording,
    Processing,
}

public enum ModelStatus
{
    Preparing,
    NeedsDownload,
    Ready,
    Failed,
}

public enum Page
{
    Home,
    History,
    Vocabulary,
    Settings,
}

/// <summary>Live state shared by the tray icon, the overlay and the main window.</summary>
public sealed class AppModel : INotifyPropertyChanged
{
    private static readonly Color Red = Color.FromRgb(0xE5, 0x48, 0x4D);
    private static readonly Color Orange = Color.FromRgb(0xF5, 0x9E, 0x0B);
    private static readonly Color Green = Color.FromRgb(0x2E, 0xA0, 0x43);
    private static readonly Color Gray = Color.FromRgb(0x8B, 0x8D, 0x98);

    private DictationPhase phase;
    private ModelStatus modelStatus = ModelStatus.Preparing;
    private string? modelError;
    private bool microphoneAllowed = MicrophonePrivacy.Allowed;
    private bool hasMicrophone = MicrophoneSource.HasDevice;
    private Page page = Page.Home;

    public AppModel(Settings settings, ModelStore store)
    {
        Settings = settings;
        Store = store;
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Settings.Language) or nameof(Settings.TranslateToEnglish) or nameof(Settings.AiProofread) or nameof(Settings.Model))
            {
                Changed(nameof(EngineSummary));
            }
            if (e.PropertyName == nameof(Settings.Model))
            {
                Changed(nameof(Model));
                StatusChanged();
            }
        };
        store.PropertyChanged += (_, _) =>
        {
            Changed(nameof(ModelStatusText));
            Changed(nameof(StatusText));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Settings Settings { get; }
    public ModelStore Store { get; }
    /// <summary>The model chosen in settings (it may still be loading, or not downloaded yet).</summary>
    public SpeechModel Model => Settings.Model;

    public DictationPhase Phase
    {
        get => phase;
        set { if (Set(ref phase, value)) StatusChanged(); }
    }

    public ModelStatus ModelStatus
    {
        get => modelStatus;
        set { if (Set(ref modelStatus, value)) StatusChanged(); }
    }

    public string? ModelError
    {
        get => modelError;
        set { if (Set(ref modelError, value)) StatusChanged(); }
    }

    public bool MicrophoneAllowed
    {
        get => microphoneAllowed;
        private set { if (Set(ref microphoneAllowed, value)) StatusChanged(); }
    }

    public bool HasMicrophone
    {
        get => hasMicrophone;
        private set { if (Set(ref hasMicrophone, value)) StatusChanged(); }
    }

    public Page Page
    {
        get => page;
        set => Set(ref page, value);
    }

    public bool ModelReady => modelStatus == ModelStatus.Ready;
    public bool ModelDownloaded => Model.IsDownloaded;
    public bool MicrophoneReady => microphoneAllowed && hasMicrophone;
    public bool NeedsSetup => modelStatus is ModelStatus.NeedsDownload or ModelStatus.Failed || !MicrophoneReady;

    public string ModelStatusText => modelStatus switch
    {
        _ when Store.Progress is { } p => $"Downloading speech model {(int)(p * 100)}%",
        ModelStatus.Preparing => "Loading speech model…",
        ModelStatus.NeedsDownload => Model.IsCloud ? "Add DashScope API key in Settings" : "Download the speech model first",
        ModelStatus.Ready => "Ready",
        _ => "Model unavailable: " + (modelError ?? "unknown error"),
    };

    public string StatusText => phase switch
    {
        DictationPhase.Recording => "Listening…",
        DictationPhase.Processing => "Transcribing…",
        _ when modelStatus == ModelStatus.Ready && !hasMicrophone => "No microphone found",
        _ when modelStatus == ModelStatus.Ready && !microphoneAllowed => "Microphone not allowed",
        _ => modelStatus == ModelStatus.Ready ? "Ready" : ModelStatusText,
    };

    public Color StatusColor => phase switch
    {
        DictationPhase.Recording => Red,
        DictationPhase.Processing => Orange,
        _ when modelStatus == ModelStatus.Ready => MicrophoneReady ? Green : Orange,
        _ when modelStatus == ModelStatus.Failed => Gray,
        _ => Orange,
    };

    public Brush StatusBrush => Frozen(new SolidColorBrush(StatusColor));
    public Brush StatusBackground => Frozen(new SolidColorBrush(Color.FromArgb(0x22, StatusColor.R, StatusColor.G, StatusColor.B)));

    public string EngineSummary =>
        $"{Languages.Name(Settings.Language)} · {Model.ShortName} · " +
        (Settings.TranslateToEnglish ? "English output" : Settings.AiProofread ? "AI proofreading" : Model.IsCloud ? "Cloud" : "Offline");

    public void RefreshPermissions()
    {
        MicrophoneAllowed = MicrophonePrivacy.Allowed;
        HasMicrophone = MicrophoneSource.HasDevice;
    }

    private void StatusChanged()
    {
        Changed(nameof(StatusText));
        Changed(nameof(StatusColor));
        Changed(nameof(StatusBrush));
        Changed(nameof(StatusBackground));
        Changed(nameof(ModelStatusText));
        Changed(nameof(ModelReady));
        Changed(nameof(ModelDownloaded));
        Changed(nameof(MicrophoneReady));
        Changed(nameof(NeedsSetup));
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Changed(name);
        return true;
    }

    public void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
