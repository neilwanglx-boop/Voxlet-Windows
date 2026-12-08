using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace VoiceInput.Core;

public enum LearningMode
{
    Automatic,
    RecordOnly,
    Off,
}

public static class LearningModes
{
    public static readonly LearningMode[] All = { LearningMode.Automatic, LearningMode.RecordOnly, LearningMode.Off };

    public static string Title(LearningMode mode) => mode switch
    {
        LearningMode.RecordOnly => "Only keep a record",
        LearningMode.Off => "Off",
        _ => "Add it to Vocabulary",
    };
}

public sealed class PendingCorrection
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public int Count { get; set; }
    public DateTime LastSeen { get; set; }

    [JsonIgnore] public CorrectionPair Pair => new(From, To);
    [JsonIgnore] public string Title => Pair.ToString();
    [JsonIgnore] public string Detail => Count == 1 ? "Seen once" : $"Seen {Count} times";
}

public sealed class LearningLogEntry
{
    public DateTime Time { get; set; }
    public string App { get; set; } = "";
    public string Message { get; set; } = "";

    [JsonIgnore] public string Line => $"{Time.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}  ·  {App}  ·  {Message}";
}

/// <summary>
/// Counts the fixes <see cref="CorrectionFinder"/> finds and adds the repeated ones to Vocabulary. A fix the user turned
/// down or deleted is never learned again. All public members belong on the UI thread.
/// </summary>
public sealed class CorrectionLearner
{
    private const int PendingLimit = 100;
    private const int LearnedLimit = 300;
    private const int LogLimit = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string StorePath => Path.Combine(Settings.DataDirectory, "learning.json");

    public static CorrectionLearner Shared { get; } = Load();

    private sealed class Stored
    {
        public List<PendingCorrection> Pending { get; set; } = new();
        public List<CorrectionPair> Learned { get; set; } = new();
        public HashSet<string> Rejected { get; set; } = new();
        public List<LearningLogEntry> Log { get; set; } = new();
    }

    private readonly Stored stored;
    private readonly Settings settings = Settings.Shared;

    /// <summary>The pending list or the log changed.</summary>
    public event Action? Changed;

    /// <summary>Words were added on their own, as opposed to by the user.</summary>
    public event Action<IReadOnlyList<CorrectionPair>>? WordsLearned;

    /// <summary>Most recent batch added automatically, kept so the user can undo it in one click from the toast or tray menu.</summary>
    public IReadOnlyList<CorrectionPair> LastAutoLearned { get; private set; } = Array.Empty<CorrectionPair>();

    private CorrectionLearner(Stored stored) => this.stored = stored;

    public IReadOnlyList<PendingCorrection> Pending => stored.Pending;

    public IReadOnlyList<LearningLogEntry> Log => stored.Log;

    public async void Consider(WatchOutcome outcome)
    {
        if (settings.LearningMode == LearningMode.Off) return;
        if (outcome.Failure != WatchFailure.None)
        {
            AddLog(outcome.App, "Couldn't read: " + Describe(outcome.Failure));
            Commit();
            return;
        }
        CorrectionResult result;
        try
        {
            result = await Task.Run(() => CorrectionFinder.Find(outcome.Pasted, outcome.Final, outcome.Translated));
        }
        catch (Exception ex)
        {
            DebugLog.Write("comparing the edit failed: " + ex.GetType().Name);
            return;
        }
        Apply(outcome.App, result);
    }

    private static string Describe(WatchFailure failure) => failure switch
    {
        WatchFailure.NoField => "no text field at the cursor",
        WatchFailure.Secure => "password field, not read",
        WatchFailure.Unreadable => "this app doesn't share the text in its fields",
        _ => "the pasted text wasn't found in the field",
    };

    internal void Apply(string app, CorrectionResult result)
    {
        if (result.Overall == "No change") AddLog(app, "Read it, no edits");
        else if (result.Overall != null) AddLog(app, "Not learned: " + result.Overall);
        foreach (var skipped in result.Skipped) AddLog(app, "Not learned: " + skipped);

        var added = new List<CorrectionPair>();
        foreach (var pair in result.Pairs)
        {
            if (stored.Rejected.Contains(pair.Key))
            {
                AddLog(app, $"You removed this before, so it isn't learned again: {pair}");
                continue;
            }
            if (InVocabulary(pair))
            {
                stored.Pending.RemoveAll(p => p.Pair == pair);
                AddLog(app, $"Already in Vocabulary: {pair}");
                continue;
            }

            var entry = stored.Pending.FirstOrDefault(p => p.Pair == pair);
            if (entry == null)
            {
                entry = new PendingCorrection { From = pair.From, To = pair.To };
                stored.Pending.Insert(0, entry);
                if (stored.Pending.Count > PendingLimit) stored.Pending.RemoveRange(PendingLimit, stored.Pending.Count - PendingLimit);
            }
            entry.Count++;
            entry.LastSeen = DateTime.Now;

            var needed = settings.LearningThreshold;
            if (needed > 1 && CorrectionFinder.IsHighConfidenceTerm(pair)) needed = 1;
            if (settings.LearningMode == LearningMode.Automatic && entry.Count >= needed)
            {
                stored.Pending.Remove(entry);
                AddLearned(pair);
                AddLog(app, $"Added to Vocabulary: {pair}");
                added.Add(pair);
            }
            else
            {
                AddLog(app, settings.LearningMode == LearningMode.Automatic ? $"Found: {pair} ({entry.Count} of {needed})" : $"Found: {pair} (seen {entry.Count})");
            }
        }
        Commit();
        if (added.Count > 0)
        {
            LastAutoLearned = added;
            WordsLearned?.Invoke(added);
        }
    }

    /// <summary>Reverts a batch of auto-learned entries and marks them rejected so they will never be re-learned.</summary>
    public bool UndoLearned(IReadOnlyList<CorrectionPair> pairs)
    {
        if (pairs.Count == 0) return false;
        var lines = settings.Vocabulary.ToList();
        var changed = false;
        foreach (var pair in pairs)
        {
            stored.Rejected.Add(pair.Key);
            stored.Learned.Remove(pair);
            stored.Pending.RemoveAll(p => p.Pair == pair);
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                var (from, to) = Vocabulary.Split(lines[i]);
                if (to != pair.To) continue;
                var sources = Sources(from);
                if (pair.From.Length == 0)
                {
                    if (sources.Count == 0)
                    {
                        lines.RemoveAt(i);
                        changed = true;
                    }
                }
                else if (sources.RemoveAll(s => string.Equals(s, pair.From, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    if (sources.Count == 0) lines.RemoveAt(i);
                    else lines[i] = $"{string.Join(", ", sources)} → {to}";
                    changed = true;
                }
            }
            AddLog("Voxlet", $"Undid auto-learned (won't learn again): {pair}");
        }
        if (changed) settings.Vocabulary = lines;
        if (LastAutoLearned.SequenceEqual(pairs)) LastAutoLearned = Array.Empty<CorrectionPair>();
        Commit();
        return changed;
    }

    public void AddPending(PendingCorrection entry)
    {
        stored.Pending.Remove(entry);
        if (!InVocabulary(entry.Pair)) AddLearned(entry.Pair);
        AddLog("Voxlet", $"Added to Vocabulary: {entry.Pair}");
        Commit();
    }

    public void IgnorePending(PendingCorrection entry)
    {
        stored.Pending.Remove(entry);
        stored.Rejected.Add(entry.Pair.Key);
        AddLog("Voxlet", $"Ignored, won't be learned again: {entry.Pair}");
        Commit();
    }

    public void ClearLog()
    {
        stored.Log.Clear();
        Commit();
    }

    /// <summary>Learned before the line is written, so Vocabulary's listeners already see it as learned.</summary>
    private void AddLearned(CorrectionPair pair)
    {
        stored.Learned.Add(pair);
        if (stored.Learned.Count > LearnedLimit) stored.Learned.RemoveRange(0, stored.Learned.Count - LearnedLimit);
        AddToVocabulary(pair);
    }

    /// <summary>True when a Vocabulary line came from learning.</summary>
    public bool IsLearned(string line) => LearnedIn(line).Any();

    /// <summary>The user deleted a Vocabulary line: whatever was learned in it stays gone for good.</summary>
    public void LineRemoved(string line)
    {
        var learned = LearnedIn(line).ToList();
        if (learned.Count == 0) return;
        foreach (var pair in learned)
        {
            stored.Rejected.Add(pair.Key);
            stored.Learned.Remove(pair);
        }
        Commit();
    }

    private IEnumerable<CorrectionPair> LearnedIn(string line)
    {
        var (from, to) = Vocabulary.Split(line);
        var sources = Sources(from);
        return stored.Learned.Where(pair => pair.To == to && (pair.From.Length == 0 ? sources.Count == 0 : sources.Contains(pair.From, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>The way in for apps that can't be read: the user types the right word against a dictation in History.</summary>
    /// <returns>What happened, to show next to the row.</returns>
    public string Remember(string typed, HistoryEntry entry)
    {
        var word = typed.Trim().Trim(typed.Where(c => !char.IsLetterOrDigit(c) && c != ' ').Distinct().ToArray()).Trim();
        if (word.Length == 0) return "Type the correct word first";
        if (word.Length > 30 || word.Contains('\n')) return "That's too long. Enter only the corrected word";
        if (word.Length < 2) return "One character is too short for Vocabulary";

        var source = entry.Original == null && !entry.Text.Contains(word, StringComparison.Ordinal) ? CorrectionFinder.FindSource(word, entry.Text) : null;
        var pair = new CorrectionPair(source ?? "", word);
        stored.Rejected.Remove(pair.Key);
        stored.Pending.RemoveAll(p => p.To == word);
        if (InVocabulary(pair))
        {
            Commit();
            return $"Already in Vocabulary: {word}";
        }
        AddToVocabulary(pair);
        AddLog(entry.AppName ?? "Voxlet", $"Added by you: {pair}");
        Commit();
        return $"Added to Vocabulary: {pair}";
    }

    private static List<string> Sources(string from) =>
        from.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private bool InVocabulary(CorrectionPair pair) => settings.Vocabulary.Any(line =>
    {
        var (from, to) = Vocabulary.Split(line);
        return to == pair.To && (pair.From.Length == 0 || Sources(from).Contains(pair.From, StringComparer.OrdinalIgnoreCase));
    });

    /// <summary>A second way of mishearing a known word joins its line: "思维复, swt → Swift".</summary>
    private void AddToVocabulary(CorrectionPair pair)
    {
        var lines = settings.Vocabulary.ToList();
        var index = lines.FindIndex(line => Vocabulary.Split(line).To == pair.To);
        if (index < 0)
        {
            lines.Add(pair.ToString());
        }
        else
        {
            if (pair.From.Length == 0) return;
            var (from, to) = Vocabulary.Split(lines[index]);
            if (Sources(from).Contains(pair.From, StringComparer.OrdinalIgnoreCase)) return;
            lines[index] = $"{(from.Length == 0 ? pair.From : from + ", " + pair.From)} → {to}";
        }
        settings.Vocabulary = lines;
    }

    private void AddLog(string app, string message)
    {
        stored.Log.Insert(0, new LearningLogEntry { Time = DateTime.Now, App = app, Message = message });
        if (stored.Log.Count > LogLimit) stored.Log.RemoveRange(LogLimit, stored.Log.Count - LogLimit);
    }

    private void Commit()
    {
        Settings.WriteAtomically(StorePath, JsonSerializer.Serialize(stored, JsonOptions));
        Changed?.Invoke();
    }

    private static CorrectionLearner Load()
    {
        try
        {
            if (File.Exists(StorePath)) return new CorrectionLearner(JsonSerializer.Deserialize<Stored>(File.ReadAllText(StorePath), JsonOptions) ?? new Stored());
        }
        catch (Exception)
        {
        }
        return new CorrectionLearner(new Stored());
    }
}
