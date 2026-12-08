using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VoiceInput.Core;

namespace VoiceInput;

/// <summary>Developer commands for testing without a microphone or a visible window.</summary>
internal static class CommandLine
{
    public static readonly string[] Commands =
    {
        "--transcribe", "--simulate", "--clean", "--record", "--translate", "--proofread", "--punctuate", "--deepseek-status", "--dashscope-status", "--dashscope-probe", "--proofread-guard",
        "--models", "--learn-test", "--learn-fix", "--learn-store-test", "--make-icon", "--snapshot", "--help",
    };

    /// <summary>--provider names (see <see cref="UseProvider"/>): the app's two proofreading services.</summary>
    private static readonly Dictionary<string, DeepSeek.Backend> Providers = new()
    {
        ["deepseek"] = DeepSeek.DeepSeekChat,
        ["xai"] = DeepSeek.Grok,
    };

    public static bool IsCommand(string[] args) => args.Length > 0 && Commands.Contains(args[0]);

    public static int Run(string[] args, Func<string[], int>? uiCommand)
    {
        AttachOutput();
        try
        {
            return args[0] switch
            {
                "--transcribe" => Transcribe(args),
                // Off the UI thread: blocking it while awaiting would deadlock on the dispatcher.
                "--simulate" => Task.Run(() => Simulate(args)).GetAwaiter().GetResult(),
                "--clean" => Clean(args),
                "--record" => Record(args),
                "--translate" => Task.Run(() => Translate(args)).GetAwaiter().GetResult(),
                "--proofread" => Task.Run(() => Proofread(args)).GetAwaiter().GetResult(),
                "--punctuate" => Task.Run(() => Punctuate(args)).GetAwaiter().GetResult(),
                "--deepseek-status" => DeepSeekStatus(),
                "--dashscope-status" => DashScopeStatus(),
                "--dashscope-probe" => Task.Run(() => DashScopeProbe(args)).GetAwaiter().GetResult(),
                "--proofread-guard" => ProofreadGuard(args),
                "--models" => Task.Run(() => Models(args)).GetAwaiter().GetResult(),
                "--learn-test" => LearnTest(args),
                "--learn-fix" => LearnFix(args),
                "--learn-store-test" => LearnStoreTest(args),
                "--help" => Help(),
                _ => uiCommand?.Invoke(args) ?? 2,
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误：" + ex.Message);
            return 1;
        }
        finally
        {
            Console.Out.Flush();
            Console.Error.Flush();
        }
    }

    private static int Help()
    {
        Console.WriteLine("""
            Voxlet.exe --transcribe <录音.wav> [--lang zh] [--threads 4] [--repeat 3] [--tokens] [--reload]
                [--hotwords "a,b"|vocab]   预先告诉 Qwen3-ASR 要听的词；vocab = 用 Vocabulary 页的词条
            Voxlet.exe --simulate <录音.wav> [--lang zh] [--speed 1]     按真实速度模拟一次按住说话
              以上两个命令都可以加 --model sensevoice|whisper-turbo|qwen3-asr（默认 sensevoice）
            Voxlet.exe --clean "<文字>" [--lang zh] [--vocab "swt, 思维复 → Swift|macOS"]
            Voxlet.exe --record <秒数> <输出.wav>                          用麦克风录一段，检查采集是否正常
            Voxlet.exe --translate "<中文>" [--tone auto|workplace|formal] [--app "Microsoft Outlook"]
            Voxlet.exe --proofread "<文字>"
            Voxlet.exe --punctuate "<文字>"                               只重新判断逗号和句号（长段落最后一步）
            Voxlet.exe --simulate <录音.wav> --proofread                  模拟说话，长段落边说边校对
            Voxlet.exe --deepseek-status                                  用的是哪个 AI 服务、有没有保存密钥（不显示密钥）
              以上 AI 命令默认用 Settings 里选的服务，都可以加：
                --key-env <环境变量名>                                       用那个变量里的密钥代替已保存的（测试用）
                --provider deepseek|xai [--model <模型>] [--effort minimal|none|low]
                    改发给别的服务做对比；密钥在凭据 Voxlet/Windows/DeepSeek、Voxlet/Windows/xAI
                --warm                                                       先连好再计时，和 app 里一样不算握手
            Voxlet.exe --models xai|deepseek                       列出那个密钥能用的模型
            Voxlet.exe --learn-test "<粘贴的原文>" "<用户改后>" [--translated]   从改动中学习：这处改动学不学、为什么
            Voxlet.exe --learn-fix "<正确的词>" "<那次听写的文字>"          History 页的 Remember a word 会替换哪一段
            Voxlet.exe --learn-store-test [--reload]                      计数、拒绝、合并词条的规则（必须设 VOXLET_DATA_DIR）
            Voxlet.exe --make-icon <AppIcon.ico> [--png <预览.png>]
            Voxlet.exe --snapshot <目录> [--light|--dark]                 把主窗口各页面和浮窗画成图片
            """);
        return 0;
    }

    private static int LearnTest(string[] args)
    {
        var result = CorrectionFinder.Find(args[1], args[2], args.Contains("--translated"));
        if (result.Overall != null) Console.WriteLine("整体：" + result.Overall);
        foreach (var pair in result.Pairs) Console.WriteLine(pair.From.Length == 0 ? $"学：{pair.To}（参考词）" : $"学：{pair}");
        foreach (var skipped in result.Skipped) Console.WriteLine("不学：" + skipped);
        return 0;
    }

    private static int LearnFix(string[] args)
    {
        var source = CorrectionFinder.FindSource(args[1], args[2]);
        Console.WriteLine(source != null ? $"规则：{source} → {args[1]}" : $"只加参考词：{args[1]}");
        return 0;
    }

    /// <summary>Walks the learner through its rules in the folder VOXLET_DATA_DIR names. --reload checks what the first run saved.</summary>
    private static int LearnStoreTest(string[] args)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VOXLET_DATA_DIR"))) throw new InvalidOperationException("必须设 VOXLET_DATA_DIR，这个测试不能碰真实数据");
        var failures = 0;
        void Check(string name, bool passed)
        {
            failures += passed ? 0 : 1;
            Console.WriteLine($"{(passed ? "ok  " : "FAIL")} {name}");
        }

        var learner = CorrectionLearner.Shared;
        var settings = Settings.Shared;
        if (args.Contains("--reload"))
        {
            Check("待定列表存盘后读得回来", learner.Pending.Any(p => p.To == "博物馆" && p.Count == 2));
            Check("已学到的词存盘后读得回来", learner.IsLearned("洪堡 → 汉堡"));
            learner.Apply("Test", Pair("图书管", "图书馆"));
            Check("拒绝列表存盘后仍然生效", !settings.Vocabulary.Any(l => l.Contains("图书馆")));
            return failures == 0 ? 0 : 1;
        }

        var learned = new List<CorrectionPair>();
        learner.WordsLearned += learned.AddRange;
        CorrectionResult Fix() => Pair("图书管", "图书馆");

        learner.Apply("Test", Fix());
        Check("第 1 次只进待定", settings.Vocabulary.Count == 0 && learner.Pending.Single().Count == 1 && learned.Count == 0);
        learner.Apply("Test", Fix());
        Check("第 2 次加入词汇", settings.Vocabulary.SequenceEqual(new[] { "图书管 → 图书馆" }) && learner.Pending.Count == 0);
        Check("加入时发通知", learned.Count == 1);
        Check("标记为学到的", learner.IsLearned("图书管 → 图书馆"));
        learner.Apply("Test", Fix());
        Check("已有的不重复加", settings.Vocabulary.Count == 1 && learner.Pending.Count == 0 && learned.Count == 1);

        learner.Apply("Test", Pair("图书官", "图书馆"));
        learner.Apply("Test", Pair("图书官", "图书馆"));
        Check("同一个词的新来源并进一行", settings.Vocabulary.SequenceEqual(new[] { "图书管, 图书官 → 图书馆" }));

        var line = settings.Vocabulary[0];
        learner.LineRemoved(line);
        settings.Vocabulary = Array.Empty<string>();
        learner.Apply("Test", Fix());
        learner.Apply("Test", Fix());
        Check("删掉的不再学", settings.Vocabulary.Count == 0 && learner.Pending.Count == 0);
        Check("删掉后不再算学到的", !learner.IsLearned(line));

        var message = learner.Remember("Swift", new HistoryEntry { Text = "我在学思维复编程" });
        Check("手动记词找到被替换的那段", settings.Vocabulary.Contains("思维复 → Swift") && message.Contains("思维复"));
        Check("手动记词不算学到的", !learner.IsLearned("思维复 → Swift"));
        Check("手动记词不发通知", learned.Count == 2);
        Check("太短的词不收", learner.Remember("书", new HistoryEntry { Text = "图书管" }).Contains("too short") && settings.Vocabulary.Count == 1);
        learner.Remember("图书馆", new HistoryEntry { Text = "我们下午去图书管看书" });
        Check("手动记词可以恢复删掉的", settings.Vocabulary.Contains("图书管 → 图书馆"));

        settings.LearningMode = LearningMode.RecordOnly;
        learner.Apply("Test", Pair("博勿馆", "博物馆"));
        learner.Apply("Test", Pair("博勿馆", "博物馆"));
        Check("只记录模式不加词", !settings.Vocabulary.Any(l => l.Contains("博物馆")) && learner.Pending.Single().Count == 2);
        learner.IgnorePending(learner.Pending.Single());
        settings.LearningMode = LearningMode.Automatic;
        settings.LearningThreshold = 2;
        learner.Apply("Test", Pair("", "JSON"));
        Check("高置信缩写或英文词 1 次即入词", settings.Vocabulary.Contains("JSON") && learner.LastAutoLearned.Any(p => p.To == "JSON"));
        var undone = learner.UndoLearned(learner.LastAutoLearned);
        Check("一键撤销移除词条并加入拒绝列表", undone && !settings.Vocabulary.Contains("JSON"));
        learner.Apply("Test", Pair("", "JSON"));
        Check("撤销后不再自动学回", !settings.Vocabulary.Contains("JSON"));

        settings.LearningThreshold = 1;
        learner.Apply("Test", Pair("博勿馆", "博物馆"));
        Check("忽略过的不再学", !settings.Vocabulary.Any(l => l.Contains("博物馆")));
        learner.Apply("Test", Pair("洪堡", "汉堡"));
        Check("次数设成 1 时第一次就加", settings.Vocabulary.Contains("洪堡 → 汉堡"));

        // Left behind for --reload: one pending fix, and 图书馆 turned down while automatic adding (at 1 time) is on.
        settings.Vocabulary = settings.Vocabulary.Where(l => !l.Contains("图书馆")).ToList();
        settings.LearningMode = LearningMode.RecordOnly;
        learner.Apply("Test", Pair("博物管", "博物馆"));
        learner.Apply("Test", Pair("博物管", "博物馆"));
        learner.Apply("Test", Pair("图书管", "图书馆"));
        learner.IgnorePending(learner.Pending.Single(p => p.To == "图书馆"));
        settings.LearningMode = LearningMode.Automatic;
        Check("日志有记录", learner.Log.Count > 0);
        return failures == 0 ? 0 : 1;

        static CorrectionResult Pair(string from, string to)
        {
            var result = new CorrectionResult();
            result.Pairs.Add(new CorrectionPair(from, to));
            return result;
        }
    }

    /// <summary>GUI apps have no console; write UTF-8 to whatever stdout we inherited, or attach to the parent's console.</summary>
    private static void AttachOutput()
    {
        if (!Console.IsOutputRedirected) Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
        var utf8 = new UTF8Encoding(false);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
    }

    internal static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>--model sensevoice | whisper-turbo | qwen3-asr | qwen3-asr-cloud (or a model id); SenseVoice by default.</summary>
    private static SpeechModel ModelOption(string[] args) => Option(args, "--model") switch
    {
        null or "sensevoice" => SpeechModel.SenseVoice,
        "qwen3-asr" => SpeechModel.Qwen3Asr,
        "qwen3-asr-cloud" or "qwen3-cloud" => SpeechModel.Qwen3AsrCloud,
        var name => SpeechModel.Find(name) ?? throw new ArgumentException($"不认识的模型：{name}（可选 sensevoice / whisper-turbo / qwen3-asr / qwen3-asr-cloud）"),
    };

    private static SpeechEngine LoadEngine(SpeechModel model, string language, int? threads)
    {
        if (!model.IsDownloaded)
        {
            throw new InvalidOperationException(model.IsCloud
                ? "还没保存阿里百炼 API 密钥（凭据 Voxlet/Windows/DashScope），请先在 Settings → Speech model 里保存"
                : $"识别模型还没下载：{model.Directory}");
        }
        var engine = new SpeechEngine();
        if (threads != null) engine.Threads = threads.Value;
        var clock = Stopwatch.StartNew();
        engine.Load(model, language);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"{model.Title} 加载 {clock.ElapsedMilliseconds} ms（{(model.IsCloud ? "云端 API" : $"{engine.Threads} 线程")}，VAD={(engine.HasVad ? "Silero" : "Energy")}），内存 {process.PrivateMemorySize64 >> 20} MB");
        return engine;
    }

    private static long PrivateMegabytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64 >> 20;
    }

    private static string PostProcess(string raw, string language, Vocabulary vocabulary, bool removeFillers) =>
        TextCleaner.Tidy(raw, language, vocabulary, removeFillers);

    private static int Transcribe(string[] args)
    {
        // Several files share one model load: --transcribe a.wav b.wav … [options]
        var paths = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).ToArray();
        if (paths.Length == 0) throw new ArgumentException("缺少音频文件");
        var language = Option(args, "--lang") ?? "zh";
        var threads = Option(args, "--threads") is { } t ? int.Parse(t) : (int?)null;
        var repeat = Option(args, "--repeat") is { } r ? int.Parse(r) : 1;
        using var engine = LoadEngine(ModelOption(args), language, threads);
        var vocabulary = new Vocabulary(Settings.Shared.Vocabulary);
        // --hotwords "a,b" or --hotwords vocab (slimmed ASR hotwords, as the app passes them) or vocab-all (legacy full list).
        if (Option(args, "--hotwords") is { } hotwords)
        {
            engine.Hotwords = hotwords switch
            {
                "vocab" => engine.LoadedModel?.IsCloud == true ? vocabulary.Hotwords : vocabulary.AsrHotwords,
                "vocab-all" => vocabulary.Hotwords,
                _ => hotwords,
            };
        }
        if (engine.LoadedModel?.IsCloud == true)
        {
            DashScopeAsr.ApplySettings(Settings.Shared.DashScopeModel, Settings.Shared.DashScopeKnownModels);
            if (args.Contains("--warm")) DashScopeAsr.WarmAsync().GetAwaiter().GetResult();
        }
        foreach (var path in paths)
        {
            if (paths.Length > 1) Console.WriteLine("== " + Path.GetFileName(path));
            var samples = WaveFile.Read(path);
            string raw = "";
            var times = new List<long>();
            for (var i = 0; i < repeat; i++)
            {
                var clock = Stopwatch.StartNew();
                raw = engine.Transcribe(samples);
                times.Add(clock.ElapsedMilliseconds);
            }
            var seconds = samples.Length / (double)AudioFormat.SampleRate;
            Console.WriteLine($"音频 {seconds:0.0} 秒，识别 {string.Join(" / ", times)} ms");
            if (args.Contains("--tokens"))
            {
                var detail = engine.TranscribeDetailed(samples, 0, samples.Length);
                // Whisper gives tokens without times.
                Console.WriteLine(string.Join(" ", detail.Tokens.Select((t, i) => i < detail.Times.Length ? $"{t}@{detail.Times[i]:0.00}" : t)));
            }
            Console.WriteLine("原始：" + raw);
            Console.WriteLine("整理：" + PostProcess(raw, language, vocabulary, removeFillers: true));
        }
        if (args.Contains("--reload"))
        {
            // What the app does after an idle minute: recreate the model to give back the memory decodes took.
            var before = PrivateMegabytes();
            var clock = Stopwatch.StartNew();
            engine.Reload();
            Console.WriteLine($"重新加载 {clock.ElapsedMilliseconds} ms，内存 {before} MB → {PrivateMegabytes()} MB");
        }
        return 0;
    }

    /// <summary>Feeds a WAV file through a full dictation session in real time, like holding the hotkey while it plays.</summary>
    private static async Task<int> Simulate(string[] args)
    {
        var path = args.Length > 1 ? args[1] : throw new ArgumentException("缺少音频文件");
        var language = Option(args, "--lang") ?? "zh";
        var speed = Option(args, "--speed") is { } s ? double.Parse(s) : 1;
        using var engine = LoadEngine(ModelOption(args), language, null);
        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var source = new FileAudioSource(path, speed);
        using var session = new DictationSession(engine, source);
        if (Option(args, "--preview") is { } preview) session.LivePreview = preview == "on";
        var vocabulary = new Vocabulary(Settings.Shared.Vocabulary);
        if (Option(args, "--hotwords") is { } hotwords)
        {
            engine.Hotwords = hotwords == "vocab"
                ? (engine.LoadedModel?.IsCloud == true ? vocabulary.Hotwords : vocabulary.AsrHotwords)
                : hotwords == "vocab-all" ? vocabulary.Hotwords : hotwords;
        }
        if (engine.LoadedModel?.IsCloud == true)
        {
            DashScopeAsr.ApplySettings(Settings.Shared.DashScopeModel, Settings.Shared.DashScopeKnownModels);
            if (args.Contains("--warm")) await DashScopeAsr.WarmAsync();
        }
        var proofread = args.Contains("--proofread");
        var key = proofread ? await UseProvider(args) : null;
        var segmentClock = new List<string>();
        var clock = Stopwatch.StartNew();
        if (proofread)
        {
            // The same per-segment proofreading + merged finalizer the app uses.
            session.SegmentProcessor = async (raw, isLast) =>
            {
                var started = clock.Elapsed;
                var result = await DeepSeek.ProofreadSegmentAsync(raw, isLast, language, vocabulary, removeFillers: true, key);
                lock (segmentClock)
                {
                    segmentClock.Add($"  校对 {started.TotalSeconds:0.0}s 起，{(clock.Elapsed - started).TotalMilliseconds:0} ms{(isLast ? "（最后一段）" : "")}：{result}");
                }
                return result;
            };
            session.FinalProcessor = async (prior, tail) =>
            {
                var started = clock.Elapsed;
                var result = await DeepSeek.ProofreadFinalWithContextAsync(prior, tail, language, vocabulary, removeFillers: true, key);
                lock (segmentClock)
                {
                    segmentClock.Add($"  合并校对+标点 {started.TotalSeconds:0.0}s 起，{(clock.Elapsed - started).TotalMilliseconds:0} ms：{result}");
                }
                return result;
            };
        }
        var updates = 0;
        session.Partial += text =>
        {
            updates++;
            Console.WriteLine($"  [{clock.Elapsed.TotalSeconds,5:0.0}s] {text}");
        };
        session.Start();
        while (!source.Finished) await Task.Delay(20);
        // Hold a little longer, then release (using the same adaptive trailing pad as the app).
        var padMs = Math.Max(0, 250 - session.TrailingSilenceMs);
        if (padMs > 0) await Task.Delay((int)(padMs / speed));
        var released = clock.Elapsed;
        var text = await session.FinishAsync();
        var latency = clock.Elapsed - released;
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
        Console.WriteLine($"音频 {source.DurationSeconds:0.0} 秒，实时预览 {updates} 次，后台分段 {session.Segments} 段，CPU 时间 {cpu.TotalSeconds:0.0} 秒");
        Console.WriteLine($"松开后出字：{latency.TotalMilliseconds:0} ms（最后一次识别 {session.FinalDecodeTime.TotalMilliseconds:0} ms{(session.ReusedLiveResult ? "，直接沿用实时结果" : "")}" +
                          (proofread ? $"，之后校对等了 {session.ProcessingTime.TotalMilliseconds:0} ms" : "") + "）");
        foreach (var line in segmentClock) Console.WriteLine(line);
        Console.WriteLine("原始：" + session.RawText);
        Console.WriteLine((proofread ? "校对：" : "整理：") + (proofread ? text : PostProcess(text, language, vocabulary, removeFillers: true)));
        return 0;
    }

    /// <summary>Records from the default microphone and reports loudness, to check capture works on this machine.</summary>
    private static int Record(string[] args)
    {
        var seconds = args.Length > 1 ? double.Parse(args[1]) : 3;
        var path = args.Length > 2 && !args[2].StartsWith("--") ? args[2] : null;
        Console.WriteLine($"麦克风权限：{(MicrophonePrivacy.Allowed ? "允许" : "未允许")}，设备数：{Native.waveInGetNumDevs()}");
        if (Option(args, "--opens") is { } opens)
        {
            // How long Start() takes, and how long until the first audio arrives, over several opens in one process.
            for (var i = 0; i < int.Parse(opens); i++)
            {
                using var probe = new MicrophoneSource();
                var first = new System.Threading.ManualResetEventSlim();
                long firstAt = -1;
                var watch = Stopwatch.StartNew();
                probe.Data += _ => { if (firstAt < 0) { firstAt = watch.ElapsedMilliseconds; first.Set(); } };
                probe.Start();
                var started = watch.ElapsedMilliseconds;
                first.Wait(2000);
                probe.Stop();
                Console.WriteLine($"第 {i + 1} 次：Start() {started} ms，第一块音频 {firstAt} ms");
                System.Threading.Thread.Sleep(300);
            }
        }
        var samples = new List<float>();
        var chunks = 0;
        using var mic = new MicrophoneSource();
        mic.Data += chunk =>
        {
            lock (samples) samples.AddRange(chunk);
            chunks++;
        };
        var clock = Stopwatch.StartNew();
        mic.Start();
        var opened = clock.ElapsedMilliseconds;
        System.Threading.Thread.Sleep(TimeSpan.FromSeconds(seconds));
        mic.Stop();
        float[] all;
        lock (samples) all = samples.ToArray();
        var peak = all.Length == 0 ? 0 : all.Max(Math.Abs);
        var nonZero = all.Count(s => s != 0);
        Console.WriteLine($"打开麦克风 {opened} ms，收到 {chunks} 块、{all.Length / (double)AudioFormat.SampleRate:0.00} 秒音频");
        Console.WriteLine($"音量 RMS {20 * Math.Log10(AudioFormat.Rms(all) + 1e-9):0.0} dBFS，峰值 {20 * Math.Log10(peak + 1e-9):0.0} dBFS，非零采样 {nonZero * 100.0 / Math.Max(1, all.Length):0.0}%");
        if (path != null)
        {
            WaveFile.Write(path, all);
            Console.WriteLine($"已保存 {path}");
        }
        return 0;
    }

    /// <summary>A key from the named environment variable instead of the saved one; lets tests try e.g. an invalid key.</summary>
    private static string? KeyOverride(string[] args) =>
        Option(args, "--key-env") is { } name ? Environment.GetEnvironmentVariable(name) ?? "" : null;

    /// <summary>
    /// Points <see cref="DeepSeek"/> at the service picked in Settings, or the one named by --provider, and returns the
    /// --key-env key if any; with --warm, opens the connection first, as the app does while the user is still talking.
    /// </summary>
    private static async Task<string?> UseProvider(string[] args)
    {
        var backend = Option(args, "--provider") is { } name ? Provider(name) : AiServices.Backend(Settings.Shared.AiService);
        // Avoid colliding with --model qwen3-asr|sensevoice on --simulate: use --ai-model there, or --model on AI-only commands.
        var aiModel = Option(args, "--ai-model") ?? (args[0] is "--simulate" or "--transcribe" ? null : Option(args, "--model"));
        if (aiModel is { } model) backend = backend with { Model = model };
        if (Option(args, "--effort") is { } effort) backend = backend with { ReasoningEffort = effort };
        if (backend.Model.Length == 0) throw new ArgumentException($"--provider {Option(args, "--provider")} 需要 --model");
        DeepSeek.Current = backend;
        if (args.Contains("--warm")) await DeepSeek.WarmAsync();
        return KeyOverride(args);
    }

    private static DeepSeek.Backend Provider(string name) =>
        Providers.TryGetValue(name, out var provider) ? provider : throw new ArgumentException("没有这个服务：" + name + "（可用 " + string.Join("、", Providers.Keys) + "）");

    private static async Task<int> Models(string[] args)
    {
        var provider = Provider(args.Length > 1 ? args[1] : "xai");
        var key = CredentialStore.Load(provider.CredentialTarget) ?? throw new ArgumentException($"凭据管理器里没有 {provider.CredentialTarget}");
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
        {
            UseProxy = true,
            DefaultProxyCredentials = System.Net.CredentialCache.DefaultCredentials,
        });
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, new Uri(provider.Endpoint, "/v1/models"));
        request.Headers.Authorization = new("Bearer", key);
        using var response = await http.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Console.WriteLine($"失败：HTTP {(int)response.StatusCode} {DeepSeek.ErrorCode(json)}");
            return 3;
        }
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var ids = document.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()).Order();
        Console.WriteLine(string.Join("\n", ids));
        return 0;
    }

    private static int DeepSeekStatus()
    {
        var settings = Settings.Shared;
        DeepSeek.Current = AiServices.Backend(settings.AiService);
        Console.WriteLine($"AI 服务：{DeepSeek.Current.Name}，{(DeepSeek.HasKey ? "已保存密钥" : "没有保存密钥")}");
        Console.WriteLine($"AI 校对：{(settings.AiProofread ? "开" : "关")}，输出英文：{(settings.TranslateToEnglish ? "开" : "关")}，语气：{EnglishTones.Title(settings.EnglishTone)}");
        return 0;
    }

    private static int DashScopeStatus()
    {
        DashScopeAsr.ApplySettings(Settings.Shared.DashScopeModel, Settings.Shared.DashScopeKnownModels);
        Console.WriteLine($"阿里百炼配置：{DashScopeAsr.ConfiguredModel} → 当前生效：{DashScopeAsr.ModelName}（{DashScopeAsr.Endpoint}），{(DashScopeAsr.HasKey ? "已保存密钥" : "没有保存密钥")}");
        Console.WriteLine("已缓存可用模型：" + string.Join(", ", DashScopeAsr.KnownModels));
        return 0;
    }

    private static async Task<int> DashScopeProbe(string[] args)
    {
        var wavPath = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
        Console.WriteLine("=== 1. 测试自动发现与最新排序（DiscoverModelsAsync） ===");
        var sw = Stopwatch.StartNew();
        var discovered = await DashScopeAsr.DiscoverModelsAsync();
        Console.WriteLine($"探测耗时：{sw.ElapsedMilliseconds} ms | 在线总数：{discovered.TotalOnlineCount} | 验证可用：{discovered.VerifiedModels.Count} 个 | Auto 自动选中最新：{discovered.LatestModel}");
        Console.WriteLine("排序列表：" + string.Join(" > ", discovered.VerifiedModels));
        if (!string.IsNullOrEmpty(discovered.Error)) Console.WriteLine("探测备注：" + discovered.Error);

        if (wavPath != null && File.Exists(wavPath))
        {
            var samples = WaveFile.Read(wavPath);
            var vocab = new Vocabulary(Settings.Shared.Vocabulary).Hotwords;
            Console.WriteLine($"\n=== 2. 实测全部验证通过模型（音频 {samples.Length / (double)AudioFormat.SampleRate:0.0}s） ===");
            foreach (var name in discovered.VerifiedModels)
            {
                var t = Stopwatch.StartNew();
                var text = await DashScopeAsr.TranscribeAsync(samples, "zh", vocab, modelOverride: name);
                Console.WriteLine($"  [OK] {name,-28} {t.ElapsedMilliseconds,4} ms | {text}");
            }
        }
        return 0;
    }

    /// <summary>Offline check of the "is this really a proofread?" guard: --proofread-guard "<结果>" "<原文>".</summary>
    private static int ProofreadGuard(string[] args)
    {
        if (args.Length < 3) throw new ArgumentException("用法：--proofread-guard \"<校对结果>\" \"<原文>\"");
        var (result, original) = (args[1], args[2]);
        var kept = TextStats.Letters(result).Length / (double)Math.Max(1, TextStats.Letters(original).Length);
        Console.WriteLine($"{(DeepSeek.LooksProofread(result, original, new Vocabulary(Settings.Shared.Vocabulary).Terms) ? "放行" : "拦截")}  相似度 {TextStats.Similarity(result, original):0.00}  " +
                          $"原文占比 {TextStats.Containment(result, original):0.00}  保留 {kept:0.00}  {result}");
        return 0;
    }

    private static async Task<int> Translate(string[] args)
    {
        var text = args.Length > 1 ? args[1] : throw new ArgumentException("缺少文字");
        var tone = Option(args, "--tone") switch
        {
            "workplace" => EnglishTone.Workplace,
            "formal" => EnglishTone.Formal,
            _ => EnglishTone.Auto,
        };
        var key = await UseProvider(args);
        var clock = Stopwatch.StartNew();
        try
        {
            var english = await DeepSeek.TranslateAsync(text, tone, Option(args, "--app"), new Vocabulary(Settings.Shared.Vocabulary).Terms, key);
            Console.WriteLine($"[{clock.ElapsedMilliseconds} ms，{EnglishTones.Title(tone)}] {english}");
            return 0;
        }
        catch (DeepSeekException ex)
        {
            Console.WriteLine($"[{clock.ElapsedMilliseconds} ms] 失败：{ex.Message}");
            return 3;
        }
    }

    private static async Task<int> Proofread(string[] args)
    {
        var text = args.Length > 1 ? args[1] : throw new ArgumentException("缺少文字");
        var key = await UseProvider(args);
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await DeepSeek.ProofreadAsync(text, new Vocabulary(Settings.Shared.Vocabulary).Terms, key);
            Console.WriteLine($"[{clock.ElapsedMilliseconds} ms] {result}");
            return 0;
        }
        catch (DeepSeekException ex)
        {
            Console.WriteLine($"[{clock.ElapsedMilliseconds} ms] 失败：{ex.Message}");
            return 3;
        }
    }

    private static async Task<int> Punctuate(string[] args)
    {
        var text = args.Length > 1 ? args[1] : throw new ArgumentException("缺少文字");
        var key = await UseProvider(args);
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await DeepSeek.RepunctuateAsync(text, key);
            Console.WriteLine($"[{clock.ElapsedMilliseconds} ms] {result}");
            return 0;
        }
        catch (DeepSeekException ex)
        {
            Console.WriteLine($"[{clock.ElapsedMilliseconds} ms] 失败：{ex.Message}");
            return 3;
        }
    }

    private static int Clean(string[] args)
    {
        var text = args.Length > 1 ? args[1] : throw new ArgumentException("缺少文字");
        var language = Option(args, "--lang") ?? "zh";
        var vocab = Option(args, "--vocab")?.Split('|') ?? Array.Empty<string>();
        Console.WriteLine(PostProcess(text, language, new Vocabulary(vocab), removeFillers: true));
        return 0;
    }
}
