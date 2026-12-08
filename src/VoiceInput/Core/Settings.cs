using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceInput.Core;

public enum HotkeyChoice
{
    RightAlt,
    RightCtrl,
    CapsLock,
}

public static class Hotkeys
{
    public static readonly HotkeyChoice[] All = { HotkeyChoice.RightAlt, HotkeyChoice.RightCtrl, HotkeyChoice.CapsLock };

    public static string Title(HotkeyChoice choice) => choice switch
    {
        HotkeyChoice.RightCtrl => "Right Ctrl",
        HotkeyChoice.CapsLock => "Caps Lock",
        _ => "Right Alt",
    };

    public static int VirtualKey(HotkeyChoice choice) => choice switch
    {
        HotkeyChoice.RightCtrl => Native.VK_RCONTROL,
        HotkeyChoice.CapsLock => Native.VK_CAPITAL,
        _ => Native.VK_RMENU,
    };

    /// <summary>Modifier hotkeys can be re-sent so Alt+Tab etc. still work; Caps Lock can't without toggling it.</summary>
    public static bool IsModifier(HotkeyChoice choice) => choice != HotkeyChoice.CapsLock;
}

public sealed record Language(string Id, string Name);

/// <summary>The main window's colours: follow Windows, or always light / always dark.</summary>
public enum AppTheme
{
    System,
    Light,
    Dark,
}

public static class AppThemes
{
    public static readonly AppTheme[] All = { AppTheme.System, AppTheme.Light, AppTheme.Dark };

    public static string Title(AppTheme theme) => theme switch
    {
        AppTheme.Light => "Light",
        AppTheme.Dark => "Dark",
        _ => "Use Windows setting",
    };
}

public static class Languages
{
    public const string Auto = "auto";

    public static readonly Language[] All =
    {
        new("zh", "Chinese (Mandarin)"),
        new("zh-TW", "Chinese (Traditional)"),
        new("yue", "Cantonese"),
        new("en", "English"),
        new("ja", "Japanese"),
        new("ko", "Korean"),
        new(Auto, "Detect automatically"),
    };

    public static string Name(string id) => All.FirstOrDefault(l => l.Id == id)?.Name ?? id;

    public static bool IsChinese(string id) => id is "zh" or "zh-TW" or "yue";

    /// <summary>The language hint SenseVoice understands.</summary>
    public static string ModelLanguage(string id) => id == "zh-TW" ? "zh" : id;
}

public sealed class HistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Text { get; set; } = "";
    public DateTime Date { get; set; } = DateTime.Now;
    /// <summary>Seconds of speech.</summary>
    public double Duration { get; set; }
    /// <summary>App the text was typed into.</summary>
    public string? AppName { get; set; }
    /// <summary>What was said, when <see cref="Text"/> is its English translation.</summary>
    public string? Original { get; set; }
}

/// <summary>Persisted preferences, history and usage stats. Observable so the window updates live.</summary>
public sealed class Settings : INotifyPropertyChanged
{
    /// <summary>
    /// Typing speed assumed when estimating time saved, in characters (or English words) per minute, until the user sets
    /// their own. Ordinary pinyin typists are usually put at 40–60 characters a minute; a study of 168,000 English typists
    /// averaged about 52 words a minute (Dhakal et al., CHI 2018).
    /// </summary>
    public const int DefaultTypingSpeed = 50;
    public const int MinTypingSpeed = 10;
    public const int MaxTypingSpeed = 300;
    private const int HistoryLimit = 200;

    /// <summary>VOXLET_DATA_DIR is a test hook, so tests can't touch the real vocabulary and history.</summary>
    public static string DataDirectory { get; } = Environment.GetEnvironmentVariable("VOXLET_DATA_DIR") is { Length: > 0 } testDirectory
        ? testDirectory
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Voxlet");

    private static string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    private static string HistoryPath => Path.Combine(DataDirectory, "history.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Settings Shared { get; } = Load();

    private sealed class Stored
    {
        public string Language { get; set; } = "zh";
        public string ModelId { get; set; } = SpeechModel.SenseVoice.Id;
        public string DashScopeModel { get; set; } = DashScopeAsr.AutoModel;
        public List<string> DashScopeKnownModels { get; set; } = new();
        public HotkeyChoice Hotkey { get; set; } = HotkeyChoice.RightAlt;
        public bool RemoveFillers { get; set; } = true;
        public bool AiProofread { get; set; }
        public bool TranslateToEnglish { get; set; }
        public EnglishTone EnglishTone { get; set; } = EnglishTone.Auto;
        public AiService AiService { get; set; } = AiService.DeepSeek;
        public AppTheme Theme { get; set; } = AppTheme.System;
        public List<string> Vocabulary { get; set; } = new();
        public LearningMode LearningMode { get; set; } = LearningMode.Automatic;
        public int LearningThreshold { get; set; } = 2;
        public int TotalWords { get; set; }
        public int TotalSessions { get; set; }
        public double TotalSeconds { get; set; }
        public double SavedSeconds { get; set; }
        public int TypingSpeed { get; set; } = DefaultTypingSpeed;
        /// <summary>The speed <see cref="SavedSeconds"/> was worked out with; 0 in files from before it was a setting (they used 40).</summary>
        public int SavedSecondsSpeed { get; set; }
        public bool HasLaunchedBefore { get; set; }
        public bool HasSeenTrayHint { get; set; }
    }

    private readonly Stored stored;
    private bool loading = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<HistoryEntry> History { get; }

    private Settings(Stored stored, IEnumerable<HistoryEntry> history)
    {
        this.stored = stored;
        History = new ObservableCollection<HistoryEntry>(history);
        stored.TypingSpeed = Math.Clamp(stored.TypingSpeed, MinTypingSpeed, MaxTypingSpeed);
        if (stored.SavedSecondsSpeed != stored.TypingSpeed)
        {
            RecomputeSavedTime();
            Save();
        }
        loading = false;
    }

    public string Language
    {
        get => stored.Language;
        set => Set(stored.Language, value, v => stored.Language = v);
    }

    /// <summary>Which speech model to use (<see cref="SpeechModel.Id"/>); unknown ids fall back to SenseVoice.</summary>
    public SpeechModel Model
    {
        get => SpeechModel.Find(stored.ModelId) ?? SpeechModel.SenseVoice;
        set => Set(stored.ModelId, value.Id, v => stored.ModelId = v);
    }

    /// <summary>Alibaba DashScope cloud ASR model: "auto" (latest verified compatible) or an explicit model ID.</summary>
    public string DashScopeModel
    {
        get => string.IsNullOrWhiteSpace(stored.DashScopeModel) ? DashScopeAsr.AutoModel : stored.DashScopeModel;
        set
        {
            var clean = string.IsNullOrWhiteSpace(value) ? DashScopeAsr.AutoModel : value.Trim();
            Set(stored.DashScopeModel, clean, v => stored.DashScopeModel = v);
        }
    }

    /// <summary>Cached list of verified compatible DashScope ASR models from the last online discovery.</summary>
    public IReadOnlyList<string> DashScopeKnownModels
    {
        get => stored.DashScopeKnownModels;
        set
        {
            if (stored.DashScopeKnownModels.SequenceEqual(value, StringComparer.OrdinalIgnoreCase)) return;
            stored.DashScopeKnownModels = value.ToList();
            Changed();
        }
    }

    public HotkeyChoice Hotkey
    {
        get => stored.Hotkey;
        set => Set(stored.Hotkey, value, v => stored.Hotkey = v);
    }

    public bool RemoveFillers
    {
        get => stored.RemoveFillers;
        set => Set(stored.RemoveFillers, value, v => stored.RemoveFillers = v);
    }

    /// <summary>The AI service proofreads Chinese output (punctuation, homophones, English casing) without rewording it.</summary>
    public bool AiProofread
    {
        get => stored.AiProofread;
        set => Set(stored.AiProofread, value, v => stored.AiProofread = v);
    }

    /// <summary>"说中文，输出英文": the AI service turns the dictated Chinese into natural English before it is typed.</summary>
    public bool TranslateToEnglish
    {
        get => stored.TranslateToEnglish;
        set => Set(stored.TranslateToEnglish, value, v => stored.TranslateToEnglish = v);
    }

    public EnglishTone EnglishTone
    {
        get => stored.EnglishTone;
        set => Set(stored.EnglishTone, value, v => stored.EnglishTone = v);
    }

    /// <summary>Which online model does AI proofreading and English output; each has its own key.</summary>
    public AiService AiService
    {
        get => stored.AiService;
        set => Set(stored.AiService, value, v => stored.AiService = v);
    }

    public AppTheme Theme
    {
        get => stored.Theme;
        set => Set(stored.Theme, value, v => stored.Theme = v);
    }

    /// <summary>One entry per line: a term ("Swift") or a fix-up rule ("swt → Swift"). See <see cref="Core.Vocabulary"/>.</summary>
    public IReadOnlyList<string> Vocabulary
    {
        get => stored.Vocabulary;
        set
        {
            if (stored.Vocabulary.SequenceEqual(value)) return;
            stored.Vocabulary = value.ToList();
            Changed();
        }
    }

    /// <summary>What to do when the user fixes a misheard word in the text Voxlet just pasted. See <see cref="CorrectionLearner"/>.</summary>
    public LearningMode LearningMode
    {
        get => stored.LearningMode;
        set => Set(stored.LearningMode, value, v => stored.LearningMode = v);
    }

    /// <summary>How many times the same fix must be seen before it goes into Vocabulary (1–3).</summary>
    public int LearningThreshold
    {
        get => Math.Clamp(stored.LearningThreshold, 1, 3);
        set => Set(stored.LearningThreshold, Math.Clamp(value, 1, 3), v => stored.LearningThreshold = v);
    }

    /// <summary>How fast the user types, for "Time saved". Changing it works the saved time out again.</summary>
    public int TypingSpeed
    {
        get => stored.TypingSpeed;
        set
        {
            value = Math.Clamp(value, MinTypingSpeed, MaxTypingSpeed);
            if (value == stored.TypingSpeed) return;
            stored.TypingSpeed = value;
            RecomputeSavedTime();
            Changed();
            Changed(nameof(SavedSeconds));
        }
    }

    public int TotalWords => stored.TotalWords;
    public int TotalSessions => stored.TotalSessions;
    public double TotalSeconds => stored.TotalSeconds;
    public double SavedSeconds => stored.SavedSeconds;

    public bool HasLaunchedBefore
    {
        get => stored.HasLaunchedBefore;
        set => Set(stored.HasLaunchedBefore, value, v => stored.HasLaunchedBefore = v);
    }

    /// <summary>The "still running in the notification area" hint is shown once, the first time the window is closed.</summary>
    public bool HasSeenTrayHint
    {
        get => stored.HasSeenTrayHint;
        set => Set(stored.HasSeenTrayHint, value, v => stored.HasSeenTrayHint = v);
    }

    public string HotkeyTitle => Hotkeys.Title(Hotkey);

    public void Record(string text, double duration, string? appName, string? original = null)
    {
        var words = TextStats.WordCount(text);
        History.Insert(0, new HistoryEntry { Text = text, Date = DateTime.Now, Duration = duration, AppName = appName, Original = original });
        while (History.Count > HistoryLimit) History.RemoveAt(History.Count - 1);
        stored.TotalWords += words;
        stored.TotalSessions += 1;
        stored.TotalSeconds += duration;
        stored.SavedSeconds += SavedBy(words, duration);
        SaveHistory();
        Changed(nameof(TotalWords));
        Changed(nameof(TotalSessions));
        Changed(nameof(TotalSeconds));
        Changed(nameof(SavedSeconds));
    }

    /// <summary>Typing <paramref name="words"/> at the user's speed, minus the time spent saying them.</summary>
    private double SavedBy(int words, double seconds) => Math.Max(0, words * 60.0 / stored.TypingSpeed - seconds);

    /// <summary>
    /// Works the time saved out again at the current typing speed: per dictation from the history, and for dictations no
    /// longer in it (deleted, or older than the last 200) from what is left of the totals.
    /// </summary>
    private void RecomputeSavedTime()
    {
        double saved = 0, seconds = 0;
        long words = 0;
        foreach (var entry in History)
        {
            var count = TextStats.WordCount(entry.Text);
            saved += SavedBy(count, entry.Duration);
            words += count;
            seconds += entry.Duration;
        }
        var restWords = stored.TotalWords - words;
        if (restWords > 0) saved += SavedBy((int)restWords, Math.Max(0, stored.TotalSeconds - seconds));
        stored.SavedSeconds = saved;
        stored.SavedSecondsSpeed = stored.TypingSpeed;
    }

    public void DeleteHistory(Guid id)
    {
        var entry = History.FirstOrDefault(e => e.Id == id);
        if (entry == null) return;
        History.Remove(entry);
        SaveHistory();
    }

    public void ClearHistory()
    {
        History.Clear();
        SaveHistory();
    }

    private void Set<T>(T current, T value, Action<T> assign, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        Changed(name);
        if (name == nameof(Hotkey)) Changed(nameof(HotkeyTitle));
    }

    private void Changed([CallerMemberName] string? name = null)
    {
        if (loading) return;
        Save();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static Settings Load()
    {
        Stored stored;
        try
        {
            stored = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(SettingsPath), JsonOptions) ?? new Stored()
                : new Stored();
        }
        catch (Exception)
        {
            stored = new Stored();
        }
        if (Languages.All.All(l => l.Id != stored.Language)) stored.Language = "zh";

        List<HistoryEntry> history;
        try
        {
            history = File.Exists(HistoryPath)
                ? JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(HistoryPath), JsonOptions) ?? new()
                : new();
        }
        catch (Exception)
        {
            history = new();
        }
        return new Settings(stored, history);
    }

    private void Save() => WriteAtomically(SettingsPath, JsonSerializer.Serialize(stored, JsonOptions));

    private void SaveHistory() => WriteAtomically(HistoryPath, JsonSerializer.Serialize(History.ToList(), JsonOptions));

    internal static void WriteAtomically(string path, string contents)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, contents);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception)
        {
            // Losing a settings write is not worth interrupting dictation for.
        }
    }
}
