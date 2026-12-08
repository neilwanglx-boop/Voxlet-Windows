using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VoiceInput.Core;

public enum HashKind
{
    Sha256,
    /// <summary>Hugging Face lists small non-LFS files by their git blob id.</summary>
    GitBlobSha1,
}

public sealed record ModelFile(string Name, long Size, HashKind Kind, string Hash);

public enum ModelKind
{
    /// <summary>One CTC model file: SenseVoice, and models exported in its format.</summary>
    SenseVoice,
    /// <summary>Encoder + decoder. Decodes at most 30 s at a time and gives no token times.</summary>
    Whisper,
    /// <summary>Audio encoder + Qwen3 0.6B text decoder (a small LLM). Like Whisper: ~30 s at a time, no token times.</summary>
    Qwen3Asr,
    /// <summary>Alibaba Cloud DashScope qwen3-asr-flash API: ~0 MB local ASR RAM, sends trimmed WAV audio to DashScope.</summary>
    Qwen3AsrCloud,
}

public sealed class SpeechModel
{
    public static readonly SpeechModel SenseVoice = new()
    {
        Id = "sense-voice-2024-07-17",
        Title = "SenseVoice Small",
        ShortName = "SenseVoice",
        Tagline = "fast, recommended",
        Detail = "Chinese, English, Cantonese, Japanese and Korean; adds punctuation; shows text as you speak",
        SizeText = "228 MB",
        Repository = "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17",
        Files = new[]
        {
            new ModelFile("model.int8.onnx", 239_233_841, HashKind.Sha256, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51"),
            new ModelFile("tokens.txt", 315_894, HashKind.GitBlobSha1, "2cfc92fc2ff26aaa690b7c01fd96b41109413881"),
        },
    };

    public static readonly SpeechModel WhisperTurbo = new()
    {
        Id = "whisper-turbo",
        Title = "Whisper Turbo",
        ShortName = "Whisper",
        Tagline = "more accurate, slower",
        Detail = "More accurate English terms and capitals. Shows no text while you speak, then takes several seconds after you release; uses 1.3 GB of memory",
        SizeText = "989 MB",
        Repository = "csukuangfj/sherpa-onnx-whisper-turbo",
        Kind = ModelKind.Whisper,
        Files = new[]
        {
            new ModelFile("turbo-encoder.int8.onnx", 674_716_297, HashKind.Sha256, "b02dcdf54f348741e93fe732b67d933c8dcb6735655f710640143081db38878b"),
            new ModelFile("turbo-decoder.int8.onnx", 361_080_764, HashKind.Sha256, "20accd02388482eb3a46bd615631adfdc85e1eb2c7db9ea3f02a40ffe6b81547"),
            new ModelFile("turbo-tokens.txt", 816_730, HashKind.GitBlobSha1, "a4edf0b719c10d28cd83f8c294449f99ff5d5dc0"),
        },
    };

    /// <summary>
    /// Published only as a .tar.bz2 in sherpa-onnx's GitHub "asr-models" release (no per-file download),
    /// so the app can use it once unpacked into <see cref="Directory"/> but can't download it itself yet.
    /// </summary>
    public static readonly SpeechModel Qwen3Asr = new()
    {
        Id = "qwen3-asr-0.6b-int8-2026-03-25",
        Title = "Qwen3-ASR 0.6B",
        ShortName = "Qwen3-ASR",
        Tagline = "accurate, punctuated",
        Detail = "Alibaba's 2026 open model: 30 languages and Chinese dialects, punctuation, strong on Mandarin",
        SizeText = "941 MB",
        Repository = "k2-fsa/sherpa-onnx",
        Kind = ModelKind.Qwen3Asr,
        ArchiveOnly = true,
        Files = new[]
        {
            new ModelFile("conv_frontend.onnx", 44_148_281, HashKind.Sha256, "d22dc4423e0940e49884e903d2ea2f7e5567c14fc1aed97e4e26d6b8f208ef9e"),
            new ModelFile("encoder.int8.onnx", 182_491_662, HashKind.Sha256, "60748d3e6744a57c9c91e1b17424a6c2990567e8adceb0783940c03ed98fa9d9"),
            new ModelFile("decoder.int8.onnx", 755_914_231, HashKind.Sha256, "4f6885be5959ae26af3089d38ee7972c5fafbeeb1cf8d5e76eab6d8b61ca5771"),
            new ModelFile("tokenizer/merges.txt", 1_671_853, HashKind.Sha256, "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5"),
            new ModelFile("tokenizer/tokenizer_config.json", 12_487, HashKind.Sha256, "4942d005604266809309cabc9f4e9cb89ce855d59b14681fdc0e1cc62ea26c4c"),
            new ModelFile("tokenizer/vocab.json", 2_776_833, HashKind.Sha256, "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910"),
        },
    };

    /// <summary>Cloud Qwen3-ASR via Alibaba Cloud Model Studio (DashScope). Keeps Voxlet at ~70 MB RAM.</summary>
    public static readonly SpeechModel Qwen3AsrCloud = new()
    {
        Id = "qwen3-asr-flash-cloud",
        Title = "Qwen3-ASR Cloud (Alibaba DashScope)",
        ShortName = "Qwen3 Cloud",
        Tagline = "cloud, ~70 MB RAM",
        Detail = "Alibaba Cloud qwen3-asr-flash API: stronger Chinese-English mix & full vocabulary context, zero local ASR memory (uploads audio to DashScope)",
        SizeText = "Cloud · 0 MB",
        Repository = "bailian.console.aliyun.com",
        Kind = ModelKind.Qwen3AsrCloud,
        IsCloud = true,
        Files = Array.Empty<ModelFile>(),
    };

    public static readonly SpeechModel[] All = { SenseVoice, WhisperTurbo, Qwen3Asr, Qwen3AsrCloud };

    public static SpeechModel? Find(string? id) => All.FirstOrDefault(m => m.Id == id);

    public required string Id { get; init; }
    public required string Title { get; init; }
    /// <summary>For the status line and the overlay, e.g. "Whisper".</summary>
    public required string ShortName { get; init; }
    /// <summary>A few words for the model picker.</summary>
    public required string Tagline { get; init; }
    public required string Detail { get; init; }
    public required string SizeText { get; init; }
    public required string Repository { get; init; }
    public required ModelFile[] Files { get; init; }
    public ModelKind Kind { get; init; } = ModelKind.SenseVoice;
    /// <summary>Published only inside an archive, so the app can't fetch it file by file.</summary>
    public bool ArchiveOnly { get; init; }
    /// <summary>Runs via a remote API instead of local ONNX files (uses ~0 MB local ASR RAM).</summary>
    public bool IsCloud { get; init; }

    public string Directory => Path.Combine(ModelStore.Root, Id);
    public string ModelPath => Path.Combine(Directory, Files[0].Name);
    /// <summary>Whisper only: the decoder that goes with the encoder in <see cref="ModelPath"/>.</summary>
    public string DecoderPath => Path.Combine(Directory, Files[1].Name);
    public string TokensPath => Path.Combine(Directory, Files[^1].Name);
    public string FilePath(string name) => Path.Combine(Directory, name);

    /// <summary>Cheap check (sizes only); cloud models are ready whenever their API key is saved.</summary>
    public bool IsDownloaded => IsCloud ? DashScopeAsr.HasKey : Files.All(f =>
    {
        var info = new FileInfo(Path.Combine(Directory, f.Name));
        return info.Exists && info.Length == f.Size;
    });

    public string Url(ModelFile file) => $"https://huggingface.co/{Repository}/resolve/main/{file.Name}";
}

/// <summary>Downloads, verifies and deletes the speech model, reporting progress for the settings page.</summary>
public sealed class ModelStore : INotifyPropertyChanged
{
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Voxlet", "Models");

    private CancellationTokenSource? downloadCancel;
    private double? progress;
    private string? error;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the calling thread after a model is downloaded or deleted.</summary>
    public event Action? ModelsChanged;

    /// <summary>0…1 while a download runs, otherwise null.</summary>
    public double? Progress
    {
        get => progress;
        private set { progress = value; Changed(); Changed(nameof(IsDownloading)); }
    }

    public bool IsDownloading => progress != null;

    /// <summary>The model being downloaded, while <see cref="IsDownloading"/>.</summary>
    public SpeechModel? DownloadingModel { get; private set; }

    public string? Error
    {
        get => error;
        private set { error = value; Changed(); }
    }

    public async Task DownloadAsync(SpeechModel model)
    {
        if (IsDownloading) return;
        if (model.ArchiveOnly)
        {
            Error = $"{model.Title} can't be downloaded from the app yet. Unpack it into {model.Directory} (see README).";
            return;
        }
        downloadCancel = new CancellationTokenSource();
        var token = downloadCancel.Token;
        Error = null;
        DownloadingModel = model;
        Progress = 0;
        try
        {
            System.IO.Directory.CreateDirectory(model.Directory);
            var total = model.Files.Sum(f => f.Size);
            long done = 0;
            using var http = CreateClient();
            foreach (var file in model.Files)
            {
                var target = Path.Combine(model.Directory, file.Name);
                if (File.Exists(target) && new FileInfo(target).Length == file.Size)
                {
                    done += file.Size;
                    continue;
                }
                var part = target + ".part";
                var baseline = done;
                await DownloadFileAsync(http, model.Url(file), part, read => Progress = (double)(baseline + read) / total, token);
                if (!Verify(part, file))
                {
                    File.Delete(part);
                    throw new InvalidDataException($"{file.Name} failed verification and may be incomplete. Please try again");
                }
                File.Move(part, target, overwrite: true);
                done += file.Size;
            }
            Progress = null;
            ModelsChanged?.Invoke();
        }
        catch (OperationCanceledException)
        {
            Progress = null;
        }
        catch (Exception ex)
        {
            Progress = null;
            Error = "Download failed: " + ex.Message;
        }
        finally
        {
            downloadCancel = null;
            DownloadingModel = null;
        }
    }

    public void Cancel() => downloadCancel?.Cancel();

    public void Delete(SpeechModel model)
    {
        try
        {
            if (System.IO.Directory.Exists(model.Directory)) System.IO.Directory.Delete(model.Directory, recursive: true);
            Error = null;
        }
        catch (Exception ex)
        {
            Error = "Couldn't delete: " + ex.Message;
        }
        ModelsChanged?.Invoke();
    }

    private static HttpClient CreateClient()
    {
        // Use the Windows proxy settings with the signed-in user's credentials (corporate networks).
        var handler = new HttpClientHandler { UseProxy = true, DefaultProxyCredentials = CredentialCache.DefaultCredentials };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Voxlet-Windows/0.1");
        return client;
    }

    private static async Task DownloadFileAsync(HttpClient http, string url, string path, Action<long> report, CancellationToken token)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 16];
        long read = 0;
        var lastReport = Environment.TickCount64;
        int n;
        while ((n = await input.ReadAsync(buffer, token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, n), token);
            read += n;
            if (Environment.TickCount64 - lastReport > 150)
            {
                report(read);
                lastReport = Environment.TickCount64;
            }
        }
        report(read);
    }

    public static bool Verify(string path, ModelFile file)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != file.Size) return false;
        using var stream = File.OpenRead(path);
        string actual;
        if (file.Kind == HashKind.Sha256)
        {
            actual = Convert.ToHexString(SHA256.HashData(stream));
        }
        else
        {
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            sha1.AppendData(Encoding.ASCII.GetBytes($"blob {info.Length}\0"));
            var buffer = new byte[1 << 16];
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) sha1.AppendData(buffer, 0, n);
            actual = Convert.ToHexString(sha1.GetHashAndReset());
        }
        return string.Equals(actual, file.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
