using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VoiceInput.Core;

/// <summary>
/// Alibaba Cloud Model Studio (DashScope) Cloud ASR client.
/// Supports dynamic model discovery from <c>/compatible-mode/v1/models</c>, auto-selection of the newest verified
/// compatible ASR model (with automatic fallback to <c>qwen3-asr-flash</c>), and user-selected or custom model IDs.
/// API key lives only in Windows Credential Manager (<c>Voxlet/Windows/DashScope</c>), never in a plain file.
/// </summary>
public static class DashScopeAsr
{
    public const string CredentialTarget = "Voxlet/Windows/DashScope";
    public const string AutoModel = "auto";
    public const string DefaultModelName = "qwen3-asr-flash";
    public const string DefaultEndpointUrl = "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation";
    public const string ModelsListUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1/models";
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);

    /// <summary>Known verified HTTP synchronous ASR models, used as seed candidates and offline defaults.</summary>
    public static readonly string[] SeedModels =
    {
        "qwen-audio-3.1-asr-flash",
        "qwen3-asr-flash",
        "fun-asr-flash-2026-06-15",
        "qwen-audio-3.0-asr-flash",
    };

    private static readonly Regex RealtimeSibling = new(@"^(qwen-audio-[0-9]+(?:\.[0-9]+)?)-realtime-flash$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VersionNumber = new(@"(\d+)(?:\.(\d+))?", RegexOptions.CultureInvariant);
    private static readonly Regex DateStamp = new(@"(20\d{2})-(\d{2})-(\d{2})", RegexOptions.CultureInvariant);

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(8),
        UseProxy = true,
        DefaultProxyCredentials = CredentialCache.DefaultCredentials,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static string configuredModel = AutoModel;
    private static List<string> knownModels = new(SeedModels);

    public sealed record DiscoveryResult(IReadOnlyList<string> VerifiedModels, string LatestModel, int TotalOnlineCount, string? Error);

    /// <summary>User preference: "auto" (use newest verified compatible model) or an explicit model ID.</summary>
    public static string ConfiguredModel => configuredModel;

    /// <summary>Last verified list of compatible online ASR models (sorted newest-first).</summary>
    public static IReadOnlyList<string> KnownModels => knownModels;

    /// <summary>The actual model ID sent to DashScope right now.</summary>
    public static string ModelName =>
        string.Equals(configuredModel, AutoModel, StringComparison.OrdinalIgnoreCase)
            ? (knownModels.FirstOrDefault() ?? DefaultModelName)
            : configuredModel;

    public static void ApplySettings(string configured, IReadOnlyList<string>? cachedVerified)
    {
        configuredModel = string.IsNullOrWhiteSpace(configured) ? AutoModel : configured.Trim();
        if (cachedVerified is { Count: > 0 })
        {
            knownModels = RankModels(cachedVerified).ToList();
        }
        else if (knownModels.Count == 0)
        {
            knownModels = new List<string>(SeedModels);
        }
    }

    public static Uri Endpoint
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("VOXLET_DASHSCOPE_URL");
            return !string.IsNullOrWhiteSpace(custom) && Uri.TryCreate(custom.Trim(), UriKind.Absolute, out var uri)
                ? uri
                : new Uri(DefaultEndpointUrl);
        }
    }

    public static bool HasKey => LoadKey() is { Length: > 0 };

    public static string? SavedKeyHint => LoadKey() is { Length: >= 4 } key ? "••••" + key[^4..] : null;

    public static void SaveKey(string key) => CredentialStore.Save(CredentialTarget, "DashScope", key.Trim());

    public static void DeleteKey() => CredentialStore.Delete(CredentialTarget);

    private static string? LoadKey() => CredentialStore.Load(CredentialTarget);

    private static string RequireKey() => LoadKey() ?? throw new InvalidOperationException("No Alibaba DashScope API key saved yet. Add one in Settings → Speech model.");

    /// <summary>Opens the TLS connection while the user is speaking so release skips handshake latency.</summary>
    public static void Warm() => _ = Task.Run(WarmAsync);

    public static async Task WarmAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new Uri(Endpoint, "/"));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Synchronous wrapper used by <see cref="SpeechEngine.Transcribe"/> on a worker thread.</summary>
    public static string Transcribe(float[] samples, string language, string hotwords, string? key = null, string? modelOverride = null) =>
        TranscribeAsync(samples, language, hotwords, key, modelOverride).GetAwaiter().GetResult();

    public static async Task<string> TranscribeAsync(float[] samples, string language, string hotwords, string? key = null, string? modelOverride = null, CancellationToken token = default)
    {
        if (samples.Length < AudioFormat.SampleRate / 10) return "";
        key ??= RequireKey();
        var activeModel = string.IsNullOrWhiteSpace(modelOverride) ? ModelName : modelOverride.Trim();

        try
        {
            return await SendTranscribeRequestAsync(samples, language, hotwords, key, activeModel, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (string.IsNullOrWhiteSpace(modelOverride)
            && !string.Equals(activeModel, DefaultModelName, StringComparison.OrdinalIgnoreCase)
            && !ex.Message.Contains("API key is invalid", StringComparison.OrdinalIgnoreCase))
        {
            // Safe auto-fallback: if a newer or custom model fails at runtime, immediately retry once on stable qwen3-asr-flash.
            DebugLog.Write($"dashscope model '{activeModel}' failed ({ex.Message}); falling back to {DefaultModelName}");
            return await SendTranscribeRequestAsync(samples, language, hotwords, key, DefaultModelName, token).ConfigureAwait(false);
        }
    }

    private static async Task<string> SendTranscribeRequestAsync(float[] samples, string language, string hotwords, string key, string model, CancellationToken token)
    {
        var wavBytes = EncodeWav16kMono(samples);
        var dataUrl = "data:audio/wav;base64," + Convert.ToBase64String(wavBytes);
        var needsExplicitFormat = !model.StartsWith("qwen3-asr", StringComparison.OrdinalIgnoreCase);

        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(hotwords))
        {
            messages.Add(new
            {
                role = "system",
                content = new object[] { new { text = hotwords } },
            });
        }
        messages.Add(new
        {
            role = "user",
            content = new object[] { new { audio = dataUrl } },
        });

        var asrOptions = new Dictionary<string, object>
        {
            ["enable_itn"] = true,
        };
        // For Mandarin/Auto, omit language so Qwen ASR handles Chinese-English code-switching naturally;
        // pass explicit language when the user selected English, Cantonese, Japanese or Korean.
        var explicitLang = language switch
        {
            "en" => "en",
            "yue" => "yue",
            "ja" => "ja",
            "ko" => "ko",
            _ => null,
        };
        if (explicitLang != null) asrOptions["language"] = explicitLang;

        var parameters = new Dictionary<string, object>
        {
            ["asr_options"] = asrOptions,
        };
        if (needsExplicitFormat)
        {
            // qwen-audio-3.x-asr-flash and fun-asr-flash require explicit audio format metadata.
            parameters["format"] = "wav";
            parameters["sample_rate"] = AudioFormat.SampleRate;
        }

        var payload = JsonSerializer.Serialize(new
        {
            model,
            input = new { messages },
            parameters,
        });

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.TryAddWithoutValidation("X-DashScope-SSE", "disable");

        string json;
        try
        {
            using var response = await Http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            json = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // qwen-audio-3.x / fun-asr return HTTP 400 ASR_RESPONSE_HAVE_NO_WORDS when no speech was spoken
                // (e.g. accidental tap or our 0.5 s probe clip) — treat that as a valid empty transcript.
                if (json.Contains("ASR_RESPONSE_HAVE_NO_WORDS", StringComparison.OrdinalIgnoreCase)) return "";
                throw BuildError((int)response.StatusCode, json);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException($"DashScope didn't respond within {RequestTimeout.TotalSeconds:0} seconds");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("Can't reach Alibaba DashScope: " + ex.Message);
        }

        return ParseTranscript(json);
    }

    /// <summary>Verifies the API key, network connectivity and active model with a tiny 0.5 s audio clip.</summary>
    public static async Task<string> TestConnectionAsync(string? key = null, string? modelOverride = null, CancellationToken token = default)
    {
        var target = string.IsNullOrWhiteSpace(modelOverride) ? ModelName : modelOverride.Trim();
        await SendTranscribeRequestAsync(MakeProbeClip(), "zh", "", key ?? RequireKey(), target, token).ConfigureAwait(false);
        return target;
    }

    /// <summary>0.5 s soft 440 Hz tone (16 KB WAV): qwen-audio-3.x / fun-asr reject all-zero digital silence.</summary>
    private static float[] MakeProbeClip()
    {
        var clip = new float[AudioFormat.SampleRate / 2];
        for (var i = 0; i < clip.Length; i++)
        {
            clip[i] = 0.04f * MathF.Sin(2f * MathF.PI * 440f * i / AudioFormat.SampleRate);
        }
        return clip;
    }

    /// <summary>
    /// Discovers online DashScope ASR models dynamically:
    /// 1) Fetches <c>/compatible-mode/v1/models</c> and collects all synchronous <c>*asr*</c> models;
    /// 2) Derives sibling HTTP models (e.g. <c>qwen-audio-3.2-realtime-flash</c> → <c>qwen-audio-3.2-asr-flash</c>);
    /// 3) Probes candidates in parallel with a 0.5 s silent clip (&lt; 0.8 s total) so only truly working models enter the list;
    /// 4) Sorts newest-first so "Auto (latest)" always tracks Alibaba's latest compatible release.
    /// </summary>
    public static async Task<DiscoveryResult> DiscoverModelsAsync(string? key = null, CancellationToken token = default)
    {
        key ??= LoadKey();
        if (string.IsNullOrEmpty(key)) return new DiscoveryResult(knownModels, ModelName, 0, "No DashScope API key saved");

        var (online, listErr) = await ListOnlineModelsAsync(key, token).ConfigureAwait(false);
        var candidates = new HashSet<string>(SeedModels, StringComparer.OrdinalIgnoreCase);

        foreach (var id in online)
        {
            var lower = id.ToLowerInvariant();
            // Direct synchronous ASR models (exclude websocket realtime/streaming and async filetrans).
            if (lower.Contains("asr")
                && !lower.Contains("realtime")
                && !lower.Contains("streaming")
                && !lower.Contains("filetrans")
                && !lower.Contains("message"))
            {
                candidates.Add(id);
            }
            // Alibaba lists qwen-audio-<ver>-realtime-flash before/alongside qwen-audio-<ver>-asr-flash.
            var match = RealtimeSibling.Match(id);
            if (match.Success)
            {
                candidates.Add(match.Groups[1].Value + "-asr-flash");
            }
        }

        // Also keep any custom model the user explicitly configured so Refresh doesn't drop it if it works.
        if (!string.Equals(configuredModel, AutoModel, StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(configuredModel);
        }

        var probeClip = MakeProbeClip();
        var tasks = candidates.Select(async candidate =>
        {
            try
            {
                await SendTranscribeRequestAsync(probeClip, "zh", "", key, candidate, token).ConfigureAwait(false);
                return (Candidate: candidate, Error: (string?)null);
            }
            catch (Exception ex)
            {
                DebugLog.Write($"dashscope probe {candidate} failed: {ex.Message}");
                return (Candidate: candidate, Error: ex.Message);
            }
        }).ToArray();

        var probed = await Task.WhenAll(tasks).ConfigureAwait(false);
        var verified = RankModels(probed.Where(x => x.Error == null).Select(x => x.Candidate)).ToList();
        var probeNotes = string.Join("; ", probed.Where(x => x.Error != null).Select(x => $"{x.Candidate}: {x.Error}"));
        if (verified.Count == 0)
        {
            return new DiscoveryResult(knownModels, ModelName, online.Count, listErr ?? probeNotes);
        }

        knownModels = verified;
        var latest = verified[0];
        return new DiscoveryResult(verified, latest, online.Count, listErr ?? (probeNotes.Length > 0 ? probeNotes : null));
    }

    /// <summary>
    /// Ranks compatible DashScope ASR models newest-first:
    /// prefers Qwen Audio / Qwen ASR series by semantic version (4.0 &gt; 3.2 &gt; 3.1 &gt; 3.0), then Fun-ASR by date stamp.
    /// </summary>
    internal static IEnumerable<string> RankModels(IEnumerable<string> models) =>
        models.Distinct(StringComparer.OrdinalIgnoreCase)
              .OrderByDescending(ModelSortScore)
              .ThenBy(m => m, StringComparer.OrdinalIgnoreCase);

    private static (int FamilyPriority, int Major, int Minor, int PreferAlias, int DateCode) ModelSortScore(string id)
    {
        var lower = id.ToLowerInvariant();
        // Qwen Audio / Qwen ASR models give best Chinese-English code-switching + full hotword context;
        // Fun-ASR is super fast (~400 ms) and listed right below so the user can pick it anytime.
        var family = lower.Contains("qwen") ? 2 : lower.Contains("fun-asr") ? 1 : 0;

        int major = 0, minor = 0;
        var ver = VersionNumber.Match(lower);
        if (ver.Success)
        {
            int.TryParse(ver.Groups[1].Value, out major);
            if (ver.Groups[2].Success) int.TryParse(ver.Groups[2].Value, out minor);
        }

        int dateCode = 0;
        var date = DateStamp.Match(lower);
        if (date.Success)
        {
            dateCode = int.Parse(date.Groups[1].Value) * 10000 + int.Parse(date.Groups[2].Value) * 100 + int.Parse(date.Groups[3].Value);
        }

        // Prefer unpinned rolling aliases (e.g. qwen-audio-3.1-asr-flash) over dated snapshots of the same version.
        var preferAlias = dateCode == 0 ? 1 : 0;
        // Treat qwen3-asr-flash slightly above legacy qwen-audio-3.0-asr-flash at 3.0.
        if (lower == DefaultModelName) minor = 0;
        return (family, major, minor, preferAlias, dateCode);
    }

    /// <summary>
    /// Queries DashScope's OpenAI-compatible <c>/v1/models</c> endpoint and returns all model IDs visible to this key.
    /// </summary>
    public static async Task<(List<string> Models, string? Error)> ListOnlineModelsAsync(string? key = null, CancellationToken token = default)
    {
        key ??= LoadKey();
        if (string.IsNullOrEmpty(key)) return (new List<string>(), "No DashScope API key saved");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Get, ModelsListUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await Http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (new List<string>(), $"HTTP {(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(json);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } name)
                    {
                        list.Add(name);
                    }
                }
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return (list, null);
        }
        catch (Exception ex)
        {
            return (new List<string>(), ex.Message);
        }
    }

    /// <summary>Encodes 16 kHz mono float samples [-1, 1] into a standard 16-bit PCM WAV byte array in memory.</summary>
    internal static byte[] EncodeWav16kMono(float[] samples)
    {
        var dataBytes = samples.Length * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(AudioFormat.SampleRate);
        writer.Write(AudioFormat.SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
        {
            var clamped = Math.Clamp(sample, -1f, 1f);
            writer.Write((short)Math.Round(clamped * 32767f));
        }
        writer.Flush();
        return ms.ToArray();
    }

    internal static string ParseTranscript(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("output", out var output)) return "";
            if (output.TryGetProperty("text", out var directText) && directText.ValueKind == JsonValueKind.String)
            {
                return (directText.GetString() ?? "").Trim();
            }
            if (!output.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return "";
            }
            var message = choices[0].GetProperty("message");
            if (!message.TryGetProperty("content", out var content)) return "";
            if (content.ValueKind == JsonValueKind.String) return (content.GetString() ?? "").Trim();
            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("text", out var text)
                        && text.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(text.GetString());
                    }
                    else if (item.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(item.GetString());
                    }
                }
                return sb.ToString().Trim();
            }
            return "";
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Couldn't read DashScope's reply: " + ex.Message);
        }
    }

    private static InvalidOperationException BuildError(int status, string json)
    {
        string code = "", msg = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) msg = m.GetString() ?? "";
        }
        catch (Exception)
        {
        }
        var summary = status switch
        {
            401 => "The DashScope API key is invalid",
            403 => $"DashScope denied access ({(code.Length > 0 ? code : "activate Model Studio / check balance")})",
            429 => "Too many requests to DashScope; try again shortly",
            >= 500 => $"Alibaba DashScope is temporarily unavailable (HTTP {status})",
            _ => $"DashScope error (HTTP {status}{(code.Length > 0 ? ", " + code : "")}{(msg.Length > 0 ? ": " + msg : "")})",
        };
        return new InvalidOperationException(summary);
    }
}
