using System;
using System.Collections.Generic;
using System.IO;
using SherpaOnnx;

namespace VoiceInput.Core;

/// <summary>
/// Local Silero VAD backed by sherpa-onnx's built-in VoiceActivityDetector (~0.6 MB model, CPU < 0.2 ms/frame).
/// Detects real speech spans even in noisy office environments, trims dead air before Qwen3-ASR decoding,
/// and finds accurate speech-pause cut points. Falls back silently when the model file isn't present.
/// </summary>
public sealed class SileroVad : IDisposable
{
    public const int WindowSamples = 512; // 32 ms at 16 kHz
    public static string DefaultModelPath => Path.Combine(ModelStore.Root, "silero-vad", "silero_vad.onnx");
    public static bool IsModelPresent => File.Exists(DefaultModelPath);

    private readonly object gate = new();
    private VoiceActivityDetector? detector;

    public readonly record struct Span(int Start, int End)
    {
        public int Length => End - Start;
    }

    private SileroVad(VoiceActivityDetector detector) => this.detector = detector;

    /// <summary>Loads Silero VAD if the model file exists; returns null otherwise so callers fall back cleanly.</summary>
    public static SileroVad? TryCreate(string? modelPath = null)
    {
        var path = modelPath ?? DefaultModelPath;
        if (!File.Exists(path)) return null;
        try
        {
            var config = new VadModelConfig
            {
                SampleRate = AudioFormat.SampleRate,
                NumThreads = 1,
                Provider = "cpu",
                Debug = 0,
                SileroVad = new SileroVadModelConfig
                {
                    Model = path,
                    Threshold = 0.45f,
                    MinSilenceDuration = 0.22f,
                    MinSpeechDuration = 0.12f,
                    WindowSize = WindowSamples,
                    MaxSpeechDuration = 30f,
                },
            };
            return new SileroVad(new VoiceActivityDetector(config, bufferSizeInSeconds: 60f));
        }
        catch (Exception ex)
        {
            DebugLog.Write("silero vad init failed, falling back to energy VAD: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Returns all speech spans inside <c>samples[offset .. offset + count)</c>, with coordinates relative to <paramref name="offset"/>.
    /// </summary>
    public List<Span> DetectSpans(float[] samples, int offset, int count)
    {
        var spans = new List<Span>();
        if (count < WindowSamples) return spans;
        lock (gate)
        {
            if (detector == null) return spans;
            detector.Reset();
            var chunk = new float[WindowSamples];
            var pos = 0;
            while (pos + WindowSamples <= count)
            {
                Array.Copy(samples, offset + pos, chunk, 0, WindowSamples);
                detector.AcceptWaveform(chunk);
                pos += WindowSamples;
            }
            if (pos < count)
            {
                Array.Clear(chunk);
                Array.Copy(samples, offset + pos, chunk, 0, count - pos);
                detector.AcceptWaveform(chunk);
            }
            detector.Flush();
            while (!detector.IsEmpty())
            {
                var seg = detector.Front();
                var start = (int)Math.Clamp(seg.Start, 0, count);
                var end = (int)Math.Clamp(seg.Start + seg.Samples.Length, start, count);
                if (end > start) spans.Add(new Span(start, end));
                detector.Pop();
            }
            detector.Reset();
        }
        return spans;
    }

    /// <summary>
    /// Trims leading/trailing dead air and compresses overly long internal silence (> 1.0 s → 0.45 s)
    /// so Qwen3-ASR decodes only speech without losing natural pause rhythm.
    /// Returns empty array if no human speech was detected.
    /// </summary>
    public float[] TrimSilence(float[] samples, int offset, int count)
    {
        var spans = DetectSpans(samples, offset, count);
        if (spans.Count == 0) return Array.Empty<float>();

        const int leadPad = AudioFormat.SampleRate * 160 / 1000;  // 160 ms
        const int tailPad = AudioFormat.SampleRate * 220 / 1000;  // 220 ms
        const int maxGap = AudioFormat.SampleRate;                // 1000 ms
        const int keepGap = AudioFormat.SampleRate * 450 / 1000;  // 450 ms

        // Expand first/last with padding and merge close spans.
        var merged = new List<Span>(spans.Count);
        foreach (var raw in spans)
        {
            var s = Math.Max(0, raw.Start - leadPad);
            var e = Math.Min(count, raw.End + tailPad);
            if (merged.Count > 0 && s <= merged[^1].End + (maxGap - leadPad - tailPad))
            {
                merged[^1] = new Span(merged[^1].Start, Math.Max(merged[^1].End, e));
            }
            else
            {
                merged.Add(new Span(s, e));
            }
        }

        if (merged.Count == 1)
        {
            var only = merged[0];
            if (only.Start == 0 && only.End == count && offset == 0 && count == samples.Length) return samples;
            var slice = new float[only.Length];
            Array.Copy(samples, offset + only.Start, slice, 0, only.Length);
            return slice;
        }

        var total = 0;
        for (var i = 0; i < merged.Count; i++)
        {
            total += merged[i].Length;
            if (i + 1 < merged.Count) total += keepGap;
        }
        var output = new float[total];
        var dst = 0;
        for (var i = 0; i < merged.Count; i++)
        {
            var span = merged[i];
            Array.Copy(samples, offset + span.Start, output, dst, span.Length);
            dst += span.Length;
            if (i + 1 < merged.Count) dst += keepGap; // zeros = clean silence
        }
        return output;
    }

    public void Dispose()
    {
        lock (gate)
        {
            detector?.Dispose();
            detector = null;
        }
    }
}
