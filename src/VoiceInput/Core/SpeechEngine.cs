using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SherpaOnnx;

namespace VoiceInput.Core;

/// <summary>Offline speech recognizer (sherpa-onnx). Decodes are serialized; load/reload happens off the UI thread.</summary>
public sealed class SpeechEngine : IDisposable
{
    private readonly object gate = new();
    private volatile OfflineRecognizer? recognizer;
    private volatile bool reloading;
    private SileroVad? vad;

    public string? LoadedLanguage { get; private set; }
    public SpeechModel? LoadedModel { get; private set; }
    public bool HasVad => vad != null;
    internal SileroVad? Vad => vad;

    /// <summary>Whether dictation can start. During <see cref="Reload"/> it can: decodes simply wait for the fresh model.</summary>
    public bool IsReady => (LoadedModel?.IsCloud == true && DashScopeAsr.HasKey) || recognizer != null || reloading;

    /// <summary>Whether results carry a start time per token (CTC models do, Whisper doesn't).</summary>
    public bool HasTokenTimes => LoadedModel?.Kind == ModelKind.SenseVoice;

    /// <summary>
    /// Whether to show text while the user speaks. On a 4-core laptop CPU Whisper needs ≈0.8–1.2 s and Qwen3-ASR ≈0.5 s
    /// per second of audio, so re-decoding while recording would only delay the final result (and keep the CPU busy).
    /// </summary>
    public bool LivePreview => LoadedModel?.Kind == ModelKind.SenseVoice;

    /// <summary>
    /// Longest stretch of audio decoded in one go; longer audio is split at a quiet moment. Whisper can't go past 30 s.
    /// Qwen3-ASR is held to 10 s because ONNX Runtime keeps the memory of its largest decode for good: one 28 s piece
    /// took the process from 1.0 to 3.6 GB. Cloud Qwen3-ASR handles long utterances directly without local RAM pressure.
    /// </summary>
    public int MaxDecodeSamples => LoadedModel?.Kind switch
    {
        ModelKind.Qwen3Asr => AudioFormat.SampleRate * 10,
        ModelKind.Qwen3AsrCloud => AudioFormat.SampleRate * 25,
        ModelKind.Whisper => AudioFormat.SampleRate * 28,
        _ => int.MaxValue,
    };

    /// <summary>The ONNX runtime scales well up to the number of physical cores.</summary>
    public static int DefaultThreads => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    public int Threads { get; set; } = DefaultThreads;

    /// <summary>
    /// Names and terms the user expects to say, comma-separated (see <see cref="Vocabulary.Hotwords"/>). Qwen3-ASR reads
    /// them as context before the audio, so it writes "decouple" rather than something that sounds like it.
    /// The other models ignore them.
    /// </summary>
    public string Hotwords { get; set; } = "";

    /// <summary>Loads the model (≈1–2 s locally, instant for cloud) and frees any previous local model from RAM.</summary>
    public void Load(SpeechModel model, string language)
    {
        if (model.IsCloud)
        {
            OfflineRecognizer? oldLocal;
            lock (gate)
            {
                oldLocal = recognizer;
                recognizer = null;
                LoadedLanguage = language;
                LoadedModel = model;
                vad ??= SileroVad.TryCreate();
            }
            oldLocal?.Dispose();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return;
        }
        var fresh = Create(model, language);
        OfflineRecognizer? old;
        lock (gate)
        {
            old = recognizer;
            recognizer = fresh;
            LoadedLanguage = language;
            LoadedModel = model;
            vad ??= SileroVad.TryCreate();
        }
        old?.Dispose();
    }

    /// <summary>
    /// Recreates the loaded model from scratch. ONNX Runtime never returns the working memory a decode took, so after
    /// long dictations the process stays far above the model's own size; a fresh recognizer starts from that size again.
    /// The old one goes first, so memory never holds two copies, and decodes that arrive meanwhile wait for the new one.
    /// </summary>
    public void Reload()
    {
        if (LoadedModel?.IsCloud == true) return;
        reloading = true;
        try
        {
            lock (gate)
            {
                if (recognizer == null || LoadedModel is not { } model || LoadedLanguage is not { } language) return;
                recognizer.Dispose();
                recognizer = null;
                recognizer = Create(model, language);
            }
        }
        finally
        {
            reloading = false;
        }
    }

    private OfflineRecognizer Create(SpeechModel model, string language)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = AudioFormat.SampleRate;
        config.FeatConfig.FeatureDim = 80;
        if (model.Kind == ModelKind.Qwen3Asr)
        {
            config.ModelConfig.Qwen3Asr.ConvFrontend = model.FilePath("conv_frontend.onnx");
            config.ModelConfig.Qwen3Asr.Encoder = model.FilePath("encoder.int8.onnx");
            config.ModelConfig.Qwen3Asr.Decoder = model.FilePath("decoder.int8.onnx");
            config.ModelConfig.Qwen3Asr.Tokenizer = model.FilePath("tokenizer");
            // Room for a 28 s segment's audio tokens plus its text (the defaults stop short on long sentences).
            config.ModelConfig.Qwen3Asr.MaxTotalLen = 1024;
            config.ModelConfig.Qwen3Asr.MaxNewTokens = 512;
        }
        else if (model.Kind == ModelKind.Whisper)
        {
            config.ModelConfig.Whisper.Encoder = model.ModelPath;
            config.ModelConfig.Whisper.Decoder = model.DecoderPath;
            // Empty means "detect"; Whisper has no "auto".
            config.ModelConfig.Whisper.Language = language == Languages.Auto ? "" : Languages.ModelLanguage(language);
            config.ModelConfig.Whisper.Task = "transcribe";
        }
        else
        {
            config.ModelConfig.SenseVoice.Model = model.ModelPath;
            config.ModelConfig.SenseVoice.Language = Languages.ModelLanguage(language);
            config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        }
        if (model.Kind != ModelKind.Qwen3Asr) config.ModelConfig.Tokens = model.TokensPath;
        config.ModelConfig.NumThreads = Threads;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";

        var fresh = new OfflineRecognizer(config);
        Decode(fresh, new float[AudioFormat.SampleRate / 2]);
        return fresh;
    }

    public void Unload()
    {
        lock (gate)
        {
            recognizer?.Dispose();
            recognizer = null;
            LoadedLanguage = null;
            LoadedModel = null;
        }
    }

    public string Transcribe(float[] samples) => Transcribe(samples, 0, samples.Length);

    public string Transcribe(float[] samples, int offset, int count)
    {
        if (count <= 0) return "";
        var max = MaxDecodeSamples;
        if (count > max)
        {
            // Split at the quietest moment of the last 8 s before the limit, so no word is cut in half.
            var cut = DictationSession.QuietestFrame(samples, offset + Math.Max(max / 5, max - AudioFormat.SampleRate * 8), offset + max);
            // A forced split is mid-thought more often than not: don't let it end a sentence.
            var first = Punctuation.SoftenEnd(Transcribe(samples, offset, cut - offset), soften: true);
            return TranscriptJoin.Join(first, Transcribe(samples, cut, offset + count - cut));
        }
        var segment = vad != null && LoadedModel?.Kind != ModelKind.SenseVoice
            ? vad.TrimSilence(samples, offset, count)
            : (offset == 0 && count == samples.Length ? samples : samples.AsSpan(offset, count).ToArray());
        if (segment.Length < AudioFormat.SampleRate / 10) return "";
        if (LoadedModel?.Kind == ModelKind.Qwen3AsrCloud)
        {
            return DashScopeAsr.Transcribe(segment, LoadedLanguage ?? "zh", Hotwords);
        }
        lock (gate)
        {
            if (recognizer == null) throw new InvalidOperationException("The speech model isn't loaded yet");
            return Decode(recognizer, segment, LoadedModel?.Kind == ModelKind.Qwen3Asr ? Hotwords : "");
        }
    }

    private static string Decode(OfflineRecognizer recognizer, float[] samples, string hotwords = "")
    {
        using var stream = recognizer.CreateStream();
        if (hotwords.Length > 0) SetStreamOption(stream.Handle, "hotwords", hotwords);
        stream.AcceptWaveform(AudioFormat.SampleRate, samples);
        recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    // sherpa-onnx's own OfflineStream.SetOption passes ANSI strings, which turns Chinese terms into "?" on an English Windows.
    [DllImport("sherpa-onnx-c-api", EntryPoint = "SherpaOnnxOfflineStreamSetOption")]
    private static extern void SetStreamOption(IntPtr stream,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    /// <summary>Text plus each token and its start time in seconds (relative to <paramref name="offset"/>).</summary>
    public (string Text, string[] Tokens, float[] Times) TranscribeDetailed(float[] samples, int offset, int count)
    {
        var segment = samples.AsSpan(offset, count).ToArray();
        lock (gate)
        {
            if (recognizer == null) throw new InvalidOperationException("The speech model isn't loaded yet");
            using var stream = recognizer.CreateStream();
            stream.AcceptWaveform(AudioFormat.SampleRate, segment);
            recognizer.Decode(stream);
            var result = stream.Result;
            return (result.Text.Trim(), result.Tokens ?? Array.Empty<string>(), result.Timestamps ?? Array.Empty<float>());
        }
    }

    public void Dispose()
    {
        Unload();
        vad?.Dispose();
        vad = null;
    }
}

/// <summary>
/// One press-to-talk dictation: records, shows live text while you speak, and returns the final transcript on release.
/// Short dictations are decoded as one piece. Past ~20 s, everything up to the latest pause is finalised in the background,
/// so release always leaves at most ~20 s of audio to decode.
/// </summary>
public sealed class DictationSession : IDisposable
{
    private const int Rate = AudioFormat.SampleRate;
    private const int LiveIntervalMs = 450;
    private const int MinNewAudio = Rate / 4;
    // Decoding costs ≈75 ms per second of audio on a 4-core laptop, so the open segment is kept short:
    // past 6 s it is split at a sentence-length pause (≥400 ms), past 15 s at any pause (≥240 ms), past 25 s regardless.
    // Models with a lower SpeechEngine.MaxDecodeSamples (Qwen3-ASR: 10 s) get proportionally earlier splits.
    private const int SoftSegment = Rate * 6;
    private readonly int segmentTarget;
    private readonly int segmentHardLimit;
    private const int SentencePauseFrames = 20;
    /// <summary>A pause at least this long counts as the end of a sentence when choosing the punctuation at a cut.</summary>
    private const int SentenceEndPauseMs = 700;
    private const int ClausePauseFrames = 12;
    private const int FrameSize = Rate / 50; // 20 ms analysis frames

    private readonly SpeechEngine engine;
    private readonly IAudioSource source;
    private readonly object bufferLock = new();
    private float[] buffer = new float[Rate * 30];
    private int length;

    private readonly CancellationTokenSource stop = new();
    private Task? worker;
    private int segmentStart;
    private string committed = "";
    private int lastDecodedEnd;
    private string lastSegmentText = "";

    /// <summary>Raised on a background thread with the transcript so far.</summary>
    public event Action<string>? Partial;

    /// <summary>Raised on the audio thread, roughly every 40 ms, with loudness in 0…1.</summary>
    public event Action<float>? Level;

    /// <summary>Timing of the last <see cref="FinishAsync"/>: how long the final decode took after recording stopped.</summary>
    public TimeSpan FinalDecodeTime { get; private set; }
    public bool ReusedLiveResult { get; private set; }
    public int LiveDecodes { get; private set; }
    public int Segments { get; private set; }

    /// <summary>
    /// Optional per-segment post-processing (AI proofreading). Earlier segments are processed in parallel with recording;
    /// when <see cref="FinalProcessor"/> is also set and earlier segments exist, it merges proofreading the last segment
    /// with cross-segment punctuation fixing into a single LLM round-trip.
    /// </summary>
    public Func<string, bool, Task<string>>? SegmentProcessor { get; set; }

    /// <summary>
    /// Optional merged finalizer: receives (alreadyProofreadPriorText, rawTailText) when earlier segments exist,
    /// returning the complete proofread &amp; repunctuated text in one API call.
    /// </summary>
    public Func<string, string, Task<string>>? FinalProcessor { get; set; }

    private readonly List<Task<string>> processedSegments = new();

    /// <summary>The transcript before <see cref="SegmentProcessor"/>, after <see cref="FinishAsync"/>.</summary>
    public string RawText { get; private set; } = "";

    /// <summary>How long the processing still took after the final decode (only the last segment's, ideally).</summary>
    public TimeSpan ProcessingTime { get; private set; }

    /// <summary>How many milliseconds of trailing silence sit at the end of the recording right now.</summary>
    public int TrailingSilenceMs
    {
        get
        {
            var (samples, end) = Snapshot();
            var lookback = Math.Min(end, Rate * 2);
            if (lookback < SileroVad.WindowSamples) return 0;
            if (engine.Vad is { } vad)
            {
                var spans = vad.DetectSpans(samples, end - lookback, lookback);
                if (spans.Count == 0) return lookback * 1000 / Rate;
                return (lookback - spans[^1].End) * 1000 / Rate;
            }
            var rms = FrameRms(samples, end - lookback, end);
            if (rms.Length == 0) return 0;
            var threshold = Math.Max(Threshold(FrameRms(samples, 0, end)), 0.006f);
            var silent = 0;
            for (var i = rms.Length - 1; i >= 0 && rms[i] < threshold; i--) silent++;
            return silent * (FrameSize * 1000 / Rate);
        }
    }

    /// <summary>Re-decode while recording to show text as it is spoken; defaults to what the loaded model can afford.</summary>
    public bool LivePreview { get; set; }

    public DictationSession(SpeechEngine engine, IAudioSource source)
    {
        this.engine = engine;
        this.source = source;
        LivePreview = engine.LivePreview;
        var max = (long)engine.MaxDecodeSamples;
        segmentTarget = (int)Math.Min(Rate * 15, max * 4 / 5);
        segmentHardLimit = (int)Math.Min(Rate * 25, max * 19 / 20);
    }

    public double RecordedSeconds { get { lock (bufferLock) return length / (double)Rate; } }

    public void Start()
    {
        source.Data += OnData;
        source.Start();
        worker = Task.Run(LiveLoop);
    }

    private void OnData(float[] chunk)
    {
        lock (bufferLock)
        {
            if (length + chunk.Length > buffer.Length) Array.Resize(ref buffer, Math.Max(buffer.Length * 2, length + chunk.Length));
            Array.Copy(chunk, 0, buffer, length, chunk.Length);
            length += chunk.Length;
        }
        Level?.Invoke(AudioFormat.Level(chunk));
    }

    private (float[] Buffer, int Length) Snapshot()
    {
        lock (bufferLock) return (buffer, length);
    }

    private async Task LiveLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(LiveIntervalMs, stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            try
            {
                var (samples, end) = Snapshot();
                if (end - segmentStart > SoftSegment) CommitUpToPause(samples, end);
                if (!LivePreview || end - lastDecodedEnd < MinNewAudio) continue;
                // Only re-decode when something new was said; pauses cost nothing. Once the speaker stops, decode
                // even a very short tail, so the result is complete before the key is released and can be reused.
                var fresh = LoudFrames(samples, Math.Max(segmentStart, lastDecodedEnd - Rate / 10), end);
                var settled = fresh > 0 && IsSilent(samples, end - Rate * 3 / 10, end);
                if (fresh < 5 && !settled) continue;
                var clock = Stopwatch.StartNew();
                var text = engine.Transcribe(samples, segmentStart, end - segmentStart);
                DebugLog.Write($"live {segmentStart / (float)Rate:0.0}–{end / (float)Rate:0.0} s decoded in {clock.ElapsedMilliseconds} ms");
                LiveDecodes++;
                lastDecodedEnd = end;
                lastSegmentText = text;
                Partial?.Invoke(TranscriptJoin.Join(committed, text));
            }
            catch (Exception)
            {
                // Live text is a preview; the final decode reports real errors.
            }
        }
    }

    /// <summary>Finalises the audio up to a good pause so the open segment stays short.</summary>
    private void CommitUpToPause(float[] samples, int end)
    {
        var length = end - segmentStart;
        // Run Silero VAD at most once per tick and reuse the speech spans across pause search, tail check and pause length.
        var vadSpans = engine.Vad is { } vad && length >= SileroVad.WindowSamples
            ? vad.DetectSpans(samples, segmentStart, length)
            : null;

        // Only split once speech has resumed after the pause, so the boundary is decoded with real context.
        var cut = FindPause(samples, segmentStart + Rate * 3, end - Rate * 3 / 2, SentencePauseFrames, vadSpans);
        if (cut < 0 && length > segmentTarget) cut = FindPause(samples, segmentStart + Rate * 6, end - Rate, ClausePauseFrames, vadSpans);
        if (cut < 0)
        {
            if (length < segmentHardLimit) return;
            cut = QuietestFrame(samples, end - Rate * 4, end - Rate * 3 / 10);
        }
        // A pause followed by silence is the end of what was said, not a gap between sentences: leave it for the final decode.
        if (!HasSpeech(samples, cut, end, vadSpans)) return;
        // Decode a little past the cut so the punctuation at the boundary is chosen with what follows in view
        // (a segment decoded on its own always ends in "。"), then keep only the words before the cut.
        // Without token times (Whisper) that can't be split, so decode just up to the cut.
        var contextEnd = Math.Min(end, cut + Rate * 2);
        var clock = Stopwatch.StartNew();
        var text = engine.HasTokenTimes
            ? TextBefore(engine.TranscribeDetailed(samples, segmentStart, contextEnd - segmentStart), (cut - segmentStart) / (float)Rate)
            : null;
        var pause = PauseAround(samples, cut, end, vadSpans);
        // Decoded without what follows, the segment ends in "。" whatever was said. Sentence ends pause longer than
        // commas (in the test recordings ≈1 s against ≈0.5 s), so after a short pause continue the sentence instead.
        text ??= Punctuation.SoftenEnd(engine.Transcribe(samples, segmentStart, cut - segmentStart), pause < SentenceEndPauseMs);
        DebugLog.Write($"segment {segmentStart / (float)Rate:0.0}–{cut / (float)Rate:0.0} s of {end / (float)Rate:0.0} s decoded in {clock.ElapsedMilliseconds} ms, pause {pause} ms: {text}");
        committed = TranscriptJoin.Join(committed, text);
        // Start post-processing (e.g. AI proofreading) of the finished segment right away, while the speaker carries on.
        if (SegmentProcessor is { } process && text.Length > 0) processedSegments.Add(Task.Run(() => process(text, false)));
        segmentStart = cut;
        lastDecodedEnd = cut;
        lastSegmentText = "";
        Segments++;
    }

    /// <summary>Stops recording and returns the full transcript.</summary>
    public async Task<string> FinishAsync()
    {
        source.Stop();
        source.Data -= OnData;
        stop.Cancel();
        if (worker != null)
        {
            try { await worker; } catch (Exception) { }
        }

        var clock = Stopwatch.StartNew();
        var (samples, end) = Snapshot();
        string tail;
        if (end - segmentStart < Rate / 5 || !HasSpeech(samples, segmentStart, end))
        {
            tail = "";
        }
        else if (lastDecodedEnd > segmentStart && IsSilent(samples, Math.Max(segmentStart, lastDecodedEnd - Rate / 10), end))
        {
            // Nothing but silence since the last live decode: that result already covers everything that was said.
            tail = lastSegmentText;
            ReusedLiveResult = true;
        }
        else
        {
            tail = await Task.Run(() => engine.Transcribe(samples, segmentStart, end - segmentStart));
        }
        FinalDecodeTime = clock.Elapsed;
        DebugLog.Write($"final {segmentStart / (float)Rate:0.0}–{end / (float)Rate:0.0} s decoded in {FinalDecodeTime.TotalMilliseconds:0} ms (reused={ReusedLiveResult})");
        RawText = TranscriptJoin.Join(committed, tail);
        if (SegmentProcessor is not { } processor) return RawText;

        // Earlier segments have been processing since they were cut. When FinalProcessor is wired and prior segments exist,
        // wait for the already-in-flight prior pieces and run ONE merged call for the tail + cross-segment punctuation.
        if (FinalProcessor is { } merge && processedSegments.Count > 0)
        {
            var priorPieces = await Task.WhenAll(processedSegments);
            var prior = priorPieces.Aggregate("", TranscriptJoin.Join);
            var merged = await merge(prior, tail);
            ProcessingTime = clock.Elapsed - FinalDecodeTime;
            return merged;
        }

        // Single-segment dictation (or no merged finalizer): proofread the tail directly.
        var last = tail.Length > 0 ? processor(tail, true) : Task.FromResult("");
        var pieces = await Task.WhenAll(processedSegments.Append(last));
        ProcessingTime = clock.Elapsed - FinalDecodeTime;
        return pieces.Aggregate("", TranscriptJoin.Join);
    }

    public void Cancel()
    {
        stop.Cancel();
        source.Data -= OnData;
        source.Stop();
    }

    public void Dispose()
    {
        Cancel();
        source.Dispose();
        stop.Dispose();
    }

    /// <summary>Concatenates the tokens stamped before <paramref name="cutSeconds"/>; null if the model gave no timestamps.</summary>
    private static string? TextBefore((string Text, string[] Tokens, float[] Times) detail, float cutSeconds)
    {
        var (_, tokens, times) = detail;
        if (tokens.Length == 0 || tokens.Length != times.Length) return null;
        var builder = new System.Text.StringBuilder();
        var i = 0;
        for (; i < tokens.Length && times[i] < cutSeconds; i++) builder.Append(tokens[i]);
        // The mark that closes the last word is stamped inside the pause, possibly just after its midpoint.
        if (i < tokens.Length && times[i] < cutSeconds + 0.4f && IsPunctuation(tokens[i])) builder.Append(tokens[i]);
        return builder.ToString().Trim();
    }

    private static bool IsPunctuation(string token) =>
        token.Length > 0 && token.Trim().Length == 1 && "，。！？、；：,.!?;:".Contains(token.Trim()[0]);

    // ---- Simple energy-based speech/pause detection ----

    private static float[] FrameRms(float[] samples, int from, int to)
    {
        from = Math.Max(0, from);
        var frames = Math.Max(0, (to - from) / FrameSize);
        var rms = new float[frames];
        for (var i = 0; i < frames; i++) rms[i] = AudioFormat.Rms(samples.AsSpan(from + i * FrameSize, FrameSize));
        return rms;
    }

    /// <summary>Speech threshold relative to the background noise of this recording.</summary>
    private static float Threshold(float[] rms)
    {
        if (rms.Length == 0) return 0.01f;
        var sorted = (float[])rms.Clone();
        Array.Sort(sorted);
        var noise = sorted[sorted.Length / 10];
        var loud = sorted[Math.Min(sorted.Length - 1, sorted.Length * 9 / 10)];
        return Math.Max(0.004f, Math.Max(noise * 2.5f, noise + (loud - noise) * 0.12f));
    }

    /// <summary>At least 100 ms of speech (reusing precomputed Silero VAD spans when available).</summary>
    private bool HasSpeech(float[] samples, int from, int to, List<SileroVad.Span>? vadSpans = null)
    {
        if (to - from < FrameSize * 5) return false;
        if (vadSpans != null)
        {
            var relFrom = from - segmentStart;
            var relTo = to - segmentStart;
            foreach (var span in vadSpans)
            {
                if (span.End > relFrom && span.Start < relTo) return true;
            }
            return false;
        }
        if (engine.Vad is { } vad && to - from >= SileroVad.WindowSamples)
        {
            return vad.DetectSpans(samples, from, to - from).Count > 0;
        }
        return LoudFrames(samples, from, to) >= 5;
    }

    /// <summary>Not a single 20 ms frame above the speech threshold (stricter than !HasSpeech, so no trailing syllable is lost).</summary>
    private static bool IsSilent(float[] samples, int from, int to) => LoudFrames(samples, from, to) == 0;

    private static int LoudFrames(float[] samples, int from, int to)
    {
        var rms = FrameRms(samples, from, to);
        if (rms.Length == 0) return 0;
        // Compare against the whole recording's noise floor, not just this stretch.
        var threshold = Math.Max(Threshold(FrameRms(samples, 0, to)), 0.006f);
        var loud = 0;
        foreach (var value in rms) if (value > threshold) loud++;
        return loud;
    }

    /// <summary>
    /// Middle of the longest quiet stretch of at least <paramref name="minFrames"/> × 20 ms in [from, to), or −1.
    /// Uses precomputed Silero VAD speech intervals when available so steady office noise doesn't hide pauses.
    /// </summary>
    private int FindPause(float[] samples, int from, int to, int minFrames, List<SileroVad.Span>? vadSpans = null)
    {
        var minGapSamples = FrameSize * minFrames;
        if (to - from < minGapSamples) return -1;
        if (vadSpans is { Count: >= 2 })
        {
            int bestMid = -1, bestGap = 0;
            for (var i = 0; i + 1 < vadSpans.Count; i++)
            {
                var gapStart = segmentStart + vadSpans[i].End;
                var gapEnd = segmentStart + vadSpans[i + 1].Start;
                var gap = gapEnd - gapStart;
                var mid = (gapStart + gapEnd) / 2;
                if (gap >= minGapSamples && mid >= from && mid < to && gap >= bestGap)
                {
                    bestGap = gap;
                    bestMid = mid;
                }
            }
            if (bestMid >= 0) return bestMid;
        }
        var rms = FrameRms(samples, from, to);
        var threshold = Threshold(FrameRms(samples, segmentStart, to));
        int bestStart = -1, bestLength = 0, runStart = -1;
        for (var i = 0; i <= rms.Length; i++)
        {
            var quiet = i < rms.Length && rms[i] < threshold;
            if (quiet)
            {
                if (runStart < 0) runStart = i;
                continue;
            }
            if (runStart >= 0)
            {
                var length = i - runStart;
                if (length >= minFrames && length >= bestLength) (bestStart, bestLength) = (runStart, length);
                runStart = -1;
            }
        }
        return bestStart < 0 ? -1 : from + (bestStart + bestLength / 2) * FrameSize;
    }

    /// <summary>Length in ms of the quiet stretch that <paramref name="at"/> falls in; 0 if it is inside speech.</summary>
    private int PauseAround(float[] samples, int at, int end, List<SileroVad.Span>? vadSpans = null)
    {
        if (vadSpans is { Count: >= 2 })
        {
            var rel = at - segmentStart;
            for (var i = 0; i + 1 < vadSpans.Count; i++)
            {
                if (rel >= vadSpans[i].End - FrameSize && rel <= vadSpans[i + 1].Start + FrameSize)
                {
                    return Math.Max(0, (vadSpans[i + 1].Start - vadSpans[i].End) * 1000 / Rate);
                }
            }
        }
        var from = Math.Max(segmentStart, at - Rate * 2);
        var rms = FrameRms(samples, from, Math.Min(end, at + Rate * 2));
        var center = (at - from) / FrameSize;
        if (center < 0 || center >= rms.Length) return 0;
        var threshold = Threshold(FrameRms(samples, segmentStart, end));
        if (rms[center] >= threshold) return 0;
        int left = center, right = center;
        while (left > 0 && rms[left - 1] < threshold) left--;
        while (right < rms.Length - 1 && rms[right + 1] < threshold) right++;
        return (right - left + 1) * (FrameSize * 1000 / Rate);
    }

    internal static int QuietestFrame(float[] samples, int from, int to)
    {
        var rms = FrameRms(samples, from, to);
        if (rms.Length == 0) return to;
        var best = 0;
        for (var i = 1; i < rms.Length; i++) if (rms[i] < rms[best]) best = i;
        return from + best * FrameSize + FrameSize / 2;
    }
}

/// <summary>Punctuation fixes at the joins between separately decoded pieces of one dictation.</summary>
public static class Punctuation
{
    /// <summary>Turns a closing "。" into "，" when <paramref name="soften"/> is set; other endings (？！, English) are kept.</summary>
    public static string SoftenEnd(string text, bool soften) =>
        soften && text.EndsWith('。') ? text[..^1] + "，" : text;
}
