using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceInput.Core;

/// <summary>Rule-based cleanup that always runs locally and instantly.</summary>
public static class TextCleaner
{
    // .NET has no \p{Han}; these are the CJK ideograph blocks that matter for dictation.
    private const string Han = @"[㐀-䶿一-鿿豈-﫿]";

    private static readonly (Regex Pattern, string Replacement)[] FillerRules =
    {
        // 嗯 / 呃 are virtually always fillers in dictated Chinese.
        (new Regex(@"[嗯呃]+[，,、]?\s*"), ""),
        // Other interjections only when they stand alone at the start of a clause.
        (new Regex(@"(^|[，。！？、；,.!?;]\s*)(?:额|唔|啊|哦|那个)+[，,、]\s*"), "$1"),
        (new Regex(@"\b(?:um+|uh+|uhm+|erm+)\b,?\s*", RegexOptions.IgnoreCase), ""),
        // Tidy punctuation left behind.
        (new Regex(@"^[，,、。\s]+"), ""),
        (new Regex(@"([，,、])[，,、]+"), "$1"),
        (new Regex(@"[，,、]+([。！？.!?])"), "$1"),
    };

    private static readonly (Regex Pattern, string Replacement)[] ChineseTimeRules =
    {
        // "三点" often comes back as "3:00"; spell it the way people type it.
        (new Regex(@"(?<![\d:])(\d{1,2}):00(?![\d:])"), "$1点"),
        (new Regex(@"(?<![\d:])(\d{1,2}):30(?![\d:])"), "$1点半"),
    };

    /// <summary>ASCII punctuation next to Han characters becomes full-width; full stops only after Han so decimals and URLs survive.</summary>
    private static readonly (Regex Pattern, string Replacement)[] FullWidthRules = BuildFullWidthRules();

    private static (Regex, string)[] BuildFullWidthRules()
    {
        var rules = new List<(Regex, string)>();
        foreach (var (ascii, wide) in new[] { (",", "，"), (@"\?", "？"), ("!", "！"), (":", "："), (";", "；") })
        {
            rules.Add((new Regex($@"(?<={Han})\s*{ascii}\s*"), wide));
            rules.Add((new Regex($@"\s*{ascii}\s*(?={Han})"), wide));
        }
        rules.Add((new Regex($@"(?<={Han})\.(?!\d)\s*"), "。"));
        return rules.ToArray();
    }

    private static readonly Regex HanCharacter = new(Han);

    /// <summary>Always-on fixes for the selected language.</summary>
    public static string Normalize(string text, string language)
    {
        var chinese = Languages.IsChinese(language) || (language == Languages.Auto && HanCharacter.IsMatch(text));
        if (!chinese) return text.Trim();
        var result = Apply(ChineseTimeRules, text);
        result = Apply(FullWidthRules, result);
        if (language == "zh-TW") result = ChineseScript.ToTraditional(result);
        else if (language is "zh" or Languages.Auto) result = ChineseScript.ToSimplified(result);
        return result.Trim();
    }

    /// <summary>All local cleanup in order: language fixes, the user's replacement rules, then fillers.</summary>
    public static string Tidy(string text, string language, Vocabulary vocabulary, bool removeFillers)
    {
        var result = vocabulary.Apply(Normalize(text, language));
        return removeFillers ? RemoveFillers(result) : result;
    }

    /// <summary>
    /// A segment cut mid-sentence ends with a comma or nothing; proofread on its own, it comes back "finished" with a full stop.
    /// The recogniser chose the boundary punctuation with the following words in view, so keep that ending.
    /// </summary>
    public static string KeepEnding(string proofread, string original)
    {
        const string stops = "。.！!？?";
        var result = proofread.TrimEnd();
        var source = original.TrimEnd();
        if (result.Length == 0 || source.Length == 0 || stops.IndexOf(result[^1]) < 0) return result;
        var ending = source[^1];
        if (stops.IndexOf(ending) >= 0) return result;
        var body = result[..^1];
        return "，,、；;：:".IndexOf(ending) >= 0 ? body + ending : body;
    }

    public static string RemoveFillers(string text)
    {
        var result = Apply(FillerRules, text).Trim();
        if (text.Length > 0 && char.IsUpper(text[0]) && result.Length > 0 && char.IsLower(result[0]))
        {
            result = char.ToUpperInvariant(result[0]) + result[1..];
        }
        return result;
    }

    private static string Apply((Regex Pattern, string Replacement)[] rules, string text)
    {
        var result = text;
        foreach (var (pattern, replacement) in rules) result = pattern.Replace(result, replacement);
        return result;
    }
}

public static class TextStats
{
    /// <summary>Counts each CJK character as one, and each run of Latin letters/digits as one word.</summary>
    public static int WordCount(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCjk(rune.Value))
            {
                count++;
                inWord = false;
            }
            else if (Rune.IsLetterOrDigit(rune))
            {
                if (!inWord) count++;
                inWord = true;
            }
            else
            {
                inWord = false;
            }
        }
        return count;
    }

    /// <summary>1 − normalised edit distance: 1 for identical text, near 0 for unrelated text.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return a.Length == 0 && b.Length == 0 ? 1 : 0;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            (previous, current) = (current, previous);
        }
        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }

    /// <summary>
    /// How much of <paramref name="output"/> is <paramref name="input"/>'s own text, ignoring punctuation, spacing and case:
    /// the longest common subsequence over the output's length. Deleting words keeps it at 1; adding new words lowers it.
    /// </summary>
    public static double Containment(string output, string input)
    {
        var a = Letters(output);
        var b = Letters(input);
        if (a.Length == 0) return b.Length == 0 ? 1 : 0;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = a[i - 1] == b[j - 1] ? previous[j - 1] + 1 : Math.Max(previous[j], current[j - 1]);
            }
            (previous, current) = (current, previous);
        }
        return (double)previous[b.Length] / a.Length;
    }

    /// <summary>Letters and digits only, lower-cased.</summary>
    public static string Letters(string text) =>
        new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static bool IsCjk(int value) =>
        value is (>= 0x3040 and <= 0x30FF) or (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF)
            or (>= 0xAC00 and <= 0xD7AF) or (>= 0x20000 and <= 0x2A6DF) or (>= 0xF900 and <= 0xFAFF);
}

/// <summary>Simplified ↔ traditional conversion built into Windows (no dictionary to ship).</summary>
public static class ChineseScript
{
    public static string ToSimplified(string text) => Map(text, Native.LCMAP_SIMPLIFIED_CHINESE);

    public static string ToTraditional(string text) => Map(text, Native.LCMAP_TRADITIONAL_CHINESE);

    private static string Map(string text, uint flags)
    {
        if (text.Length == 0) return text;
        var size = Native.LCMapStringEx("zh-CN", flags, text, text.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (size <= 0) return text;
        var buffer = new StringBuilder(size);
        var written = Native.LCMapStringEx("zh-CN", flags, text, text.Length, buffer, size, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return written > 0 ? buffer.ToString(0, written) : text;
    }
}

/// <summary>
/// The user's word list. A line is either a term to prefer ("Swift")
/// or a fix-up rule ("swt, 思维复 → Swift") applied to every transcript.
/// </summary>
public sealed class Vocabulary
{
    private static readonly string[] Arrows = { "→", "=>", "->", "=" };
    private static readonly char[] TrailingRuleMarks = { '。', '，', ',', '.', '！', '!', '？', '?' };
    private readonly List<(Regex Pattern, string Replacement, int SourceLength)> rules = new();
    private readonly List<(Regex Pattern, string Replacement)> codeRules = new();
    private readonly List<FuzzyRule> fuzzyRules = new();

    private sealed record FuzzyRule(string[] Syllables, string Target, bool AllowOneNearMiss);

    public IReadOnlyList<string> Terms { get; }

    /// <summary>Every term once, as a comma-separated list.</summary>
    public string Hotwords => string.Join(",", Terms.Select(t => t.Replace(',', ' ')).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Slimmed hotword list for Qwen3-ASR: keeps English, mixed-script and code terms where acoustic biasing helps most,
    /// while offloading pure Chinese terms to millisecond local pinyin fuzzy matching and AI proofreading.
    /// </summary>
    public string AsrHotwords => string.Join(",",
        Terms.Where(t => t.Any(char.IsAsciiLetter))
            .Select(t => t.Replace(',', ' '))
            .Distinct(StringComparer.OrdinalIgnoreCase));

    public Vocabulary(IEnumerable<string> lines)
    {
        var terms = new List<string>();
        var fuzzySeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var (from, target) = Split(line);
            if (target.Length == 0) continue;
            terms.Add(target);
            var sources = from.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var rawSource in sources)
            {
                // Users sometimes paste/capture a trailing full stop ("迪卡普。 → decouple"): match both with and without it.
                var trimmed = rawSource.TrimEnd(TrailingRuleMarks);
                var source = trimmed.Length >= 2 ? trimmed : rawSource;
                rules.Add((PatternFor(source), target.Replace("$", "$$"), source.Length));
                TryAddFuzzy(source, target, allowNearMiss: true, fuzzySeen);
            }
            // Pure Chinese targets of 3+ chars (e.g. 图书馆, 录音笔, 上下文) safely get homophone protection without manual aliases.
            if (target.Length >= 3 && target.All(Pinyin.IsHan))
            {
                TryAddFuzzy(target, target, allowNearMiss: false, fuzzySeen);
            }
        }
        Terms = terms;
        // Longer exact rules run first so "思维复 → Swift" beats shorter prefixes like "思维 → Swift".
        rules.Sort((a, b) => b.SourceLength.CompareTo(a.SourceLength));
        // Prefer longer phonetic spans first so 4-char aliases win over 3-char sub-matches.
        fuzzyRules.Sort((a, b) => b.Syllables.Length.CompareTo(a.Syllables.Length));
        // Codes come out as "A零九", "T W一" or "X四B"; one entry for the code covers those spellings without a rule each.
        // They go last, so the user's own rules win.
        foreach (var code in terms.Where(IsCode).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            codeRules.Add((CodePattern(code), code.Replace("$", "$$")));
        }
    }

    private void TryAddFuzzy(string hanSource, string target, bool allowNearMiss, HashSet<string> seen)
    {
        if (hanSource.Length < 3 || !hanSource.All(Pinyin.IsHan)) return;
        var syllables = Pinyin.FuzzySequence(hanSource);
        if (syllables == null) return;
        var key = string.Join(" ", syllables) + "→" + target;
        if (seen.Add(key)) fuzzyRules.Add(new FuzzyRule(syllables, target, allowNearMiss));
    }

    /// <summary>"X09", "ZX1", "JSON": only letters and digits, and either a digit or all capitals.</summary>
    internal static bool IsCode(string term) =>
        term.Length is >= 2 and <= 8 && term.All(char.IsAsciiLetterOrDigit)
        && (term.Any(char.IsAsciiDigit) || !term.Any(char.IsAsciiLetterLower));

    private const string Separator = @"[\s.·\-]*";
    private const string ChineseDigits = "零一二三四五六七八九";

    private static readonly string[] DigitReadings =
    {
        "0|零|〇|zero", "1|一|幺|one", "2|二|两|two", "3|三|three", "4|四|four",
        "5|五|five", "6|六|six", "7|七|seven", "8|八|eight", "9|九|nine",
    };

    /// <summary>
    /// "A14" matches "A14", "a 14", "A.一四", "A幺四", "A one four" and "A十四": letters one at a time, optionally spaced
    /// or dotted; digits as written, read one by one in Chinese or English, or read as a Chinese number.
    /// </summary>
    private static Regex CodePattern(string code)
    {
        var parts = new List<string>();
        foreach (Match run in Regex.Matches(code, "[A-Za-z]|[0-9]+"))
        {
            var value = run.Value;
            if (!char.IsAsciiDigit(value[0]))
            {
                parts.Add(Regex.Escape(value));
                continue;
            }
            var readings = string.Join(Separator, value.Select(d => $"(?:{DigitReadings[d - '0']})"));
            if (ChineseNumber(value) is { } number) readings += "|" + number;
            parts.Add($"(?:{readings})");
        }
        var pattern = $"(?<![A-Za-z0-9]){string.Join(Separator, parts)}(?![A-Za-z0-9{ChineseDigits}〇两十幺])";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>"14" → "一?十四", "20" → "二十"; null where a number isn't read that way (one digit, a leading zero, 100+).</summary>
    private static string? ChineseNumber(string digits)
    {
        if (digits.Length != 2 || digits[0] == '0') return null;
        var tens = digits[0] == '1' ? "一?" : ChineseDigits[digits[0] - '0'].ToString();
        var units = digits[1] == '0' ? "" : ChineseDigits[digits[1] - '0'].ToString();
        return tens + "十" + units;
    }

    /// <summary>"swt, 思维复 → Swift" → ("swt, 思维复", "Swift"); a plain term has an empty left side.</summary>
    public static (string From, string To) Split(string line)
    {
        foreach (var arrow in Arrows)
        {
            var index = line.IndexOf(arrow, StringComparison.Ordinal);
            if (index >= 0) return (line[..index].Trim(), line[(index + arrow.Length)..].Trim());
        }
        return ("", line.Trim());
    }

    public string Apply(string text)
    {
        var result = text;
        // 1. Long exact rules (3+ chars) first
        foreach (var (pattern, replacement, len) in rules)
        {
            if (len >= 3) result = pattern.Replace(result, replacement);
        }
        // 2. Local pinyin fuzzy rules (3+ Han chars) before 2-char prefix rules (so "思维复" → "Swift", not "Swift复")
        if (fuzzyRules.Count > 0 && result.Length >= 3) result = ApplyFuzzyPinyin(result);
        // 3. Short exact rules (<= 2 chars)
        foreach (var (pattern, replacement, len) in rules)
        {
            if (len < 3) result = pattern.Replace(result, replacement);
        }
        // 4. Short identifier patterns (X09, ZX1, JSON...)
        foreach (var (pattern, replacement) in codeRules) result = pattern.Replace(result, replacement);
        return result;
    }

    /// <summary>
    /// CapsWriter-style local pinyin fuzzy matching over contiguous Han runs: catches homophone/accent variants
    /// of 3+ char Chinese terms and aliases in under a millisecond, with zero API calls.
    /// </summary>
    private string ApplyFuzzyPinyin(string text)
    {
        var output = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (!Pinyin.IsHan(text[i]))
            {
                output.Append(text[i++]);
                continue;
            }
            var runStart = i;
            while (i < text.Length && Pinyin.IsHan(text[i])) i++;
            var runLen = i - runStart;
            if (runLen < 3)
            {
                output.Append(text, runStart, runLen);
                continue;
            }
            var run = text.Substring(runStart, runLen);
            var syllables = new string?[runLen];
            for (var k = 0; k < runLen; k++) syllables[k] = Pinyin.Fuzzy(run[k]);

            var pos = 0;
            while (pos < runLen)
            {
                FuzzyRule? hit = null;
                foreach (var rule in fuzzyRules)
                {
                    var len = rule.Syllables.Length;
                    if (pos + len > runLen) continue;
                    if (MatchesFuzzy(syllables, pos, rule))
                    {
                        hit = rule;
                        break;
                    }
                }
                if (hit != null)
                {
                    output.Append(hit.Target);
                    pos += hit.Syllables.Length;
                }
                else
                {
                    output.Append(run[pos++]);
                }
            }
        }
        return output.ToString();
    }

    private static bool MatchesFuzzy(string?[] textSyllables, int pos, FuzzyRule rule)
    {
        var nearMisses = 0;
        for (var k = 0; k < rule.Syllables.Length; k++)
        {
            var actual = textSyllables[pos + k];
            if (actual == null) return false;
            var expected = rule.Syllables[k];
            if (actual == expected) continue;
            if (!rule.AllowOneNearMiss || nearMisses >= 1 || Pinyin.EditDistance(actual, expected) > 1) return false;
            // For 3-char explicit aliases (e.g. 迪卡普 vs 地卡普/的卡普), also require the same initial consonant to stay ultra-safe.
            if (rule.Syllables.Length == 3 && (actual.Length == 0 || expected.Length == 0 || actual[0] != expected[0])) return false;
            nearMisses++;
        }
        return true;
    }

    /// <summary>Latin words only match whole words ("swt" but not "swtich"); Chinese matches anywhere.</summary>
    private static Regex PatternFor(string source)
    {
        var pattern = Regex.Escape(source);
        if (source.All(c => c < 128)) pattern = $"(?<![A-Za-z0-9]){pattern}(?![A-Za-z0-9])";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>Joins transcripts of consecutive audio segments.</summary>
public static class TranscriptJoin
{
    public static string Join(string first, string second)
    {
        if (first.Length == 0) return second;
        if (second.Length == 0) return first;
        var last = first[^1];
        var next = second[0];
        bool cjkBoundary = TextStats.IsCjk(last) || TextStats.IsCjk(next) || "，。！？、；：”）".IndexOf(last) >= 0;
        return cjkBoundary || char.IsWhiteSpace(last) ? first + second : first + " " + second;
    }
}
