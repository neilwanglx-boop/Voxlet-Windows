using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace VoiceInput.Core;

/// <summary>A fix worth remembering. An empty <see cref="From"/> means a term to prefer; otherwise a replacement rule.</summary>
public sealed record CorrectionPair(string From, string To)
{
    public string Key => $"{From}→{To}";

    public override string ToString() => From.Length == 0 ? To : $"{From} → {To}";
}

public sealed class CorrectionResult
{
    /// <summary>Why the text as a whole wasn't looked at change by change; null when it was.</summary>
    public string? Overall { get; init; }

    public List<CorrectionPair> Pairs { get; } = new();

    /// <summary>Changes that were looked at and turned down, as "他 → 她: why".</summary>
    public List<string> Skipped { get; } = new();
}

/// <summary>
/// Decides which of the user's edits to pasted text were the recogniser mishearing something, as opposed to rewording.
/// Better to learn too little: a wrong replacement rule goes wrong again in every later dictation.
/// </summary>
public static class CorrectionFinder
{
    private const int MaxTokens = 1500;
    private const int MaxChineseChange = 8;
    private const int MaxEnglishWords = 3;
    private const int MaxChangedFixes = 3;
    private const double MaxRewriteShare = 0.4;
    private const double MaxSpellingDistance = 0.45;

    private const string Numerals = "零〇一二三四五六七八九十百千万亿两幺壹贰叁肆伍陆柒捌玖拾0123456789";

    /// <summary>Characters that sound the same and are told apart by grammar: fixing one says nothing about the recogniser.</summary>
    private static readonly string[] GrammarHomophones =
    {
        "的得地", "他她它祂", "在再", "做作", "那哪", "象像", "已以", "吗嘛", "呀啊", "和合", "须需", "即既", "帐账", "分份", "你妳",
    };

    /// <summary>Not carried along as context: "到博勿馆" would only ever match after 到, and "个层 → 个仓" would hit every 个层.</summary>
    private const string FunctionWords = "的了在从和与及把被向到于给对跟由以为是有要会这那我你他她它们等个些位只条件张次种样地得着过吧吗呢啊也都就还很不没又才但而并或让将";

    private enum Kind
    {
        Han,
        Word,
        Mark,
    }

    private readonly record struct Token(string Text, Kind Kind, int Start, int End);

    private readonly record struct Hunk(int AStart, int AEnd, int BStart, int BEnd)
    {
        public bool IsReplace => AEnd > AStart && BEnd > BStart;
    }

    private sealed record Comparison(string Original, string Edited, List<Token> A, List<Token> B, List<Hunk> Hunks, bool Translated, CorrectionResult Result);

    public static CorrectionResult Find(string original, string edited, bool translated)
    {
        var a = Tokenize(original);
        var b = Tokenize(edited);
        if (a.Select(t => t.Text).SequenceEqual(b.Select(t => t.Text))) return new CorrectionResult { Overall = "No change" };
        if (a.Count > MaxTokens || b.Count > MaxTokens) return new CorrectionResult { Overall = "Too long to compare" };

        var hunks = Diff(a, b);
        if (a.Count >= 4 && hunks.Sum(h => h.AEnd - h.AStart) > a.Count * MaxRewriteShare)
        {
            return new CorrectionResult { Overall = "Too much changed, looks like a rewrite" };
        }
        var replacements = hunks.Where(h => h.IsReplace).ToList();
        if (replacements.Count == 0) return new CorrectionResult { Overall = "Only added or removed text or punctuation" };
        if (replacements.Count > MaxChangedFixes) return new CorrectionResult { Overall = $"{replacements.Count} places changed, looks like a rewrite" };

        var result = new CorrectionResult();
        var comparison = new Comparison(original, edited, a, b, hunks, translated, result);
        foreach (var hunk in replacements) Judge(comparison, hunk);
        return result;
    }

    // ---- Splitting and comparing ----

    private static bool IsHan(char c) => c is (>= '㐀' and <= '鿿') or (>= '豈' and <= '﫿') or '〇';

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) && c < 'ɐ';

    /// <summary>Each Chinese character is a token; a run of Latin letters and digits is a word; each punctuation mark is its own.</summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (IsHan(c))
            {
                tokens.Add(new Token(c.ToString(), Kind.Han, i, i + 1));
                i++;
            }
            else if (IsWordChar(c))
            {
                var start = i++;
                while (i < text.Length && (IsWordChar(text[i]) || (text[i] is '\'' or '-' && i + 1 < text.Length && IsWordChar(text[i + 1])))) i++;
                tokens.Add(new Token(text[start..i], Kind.Word, start, i));
            }
            else
            {
                var length = char.IsHighSurrogate(c) && i + 1 < text.Length ? 2 : 1;
                tokens.Add(new Token(text.Substring(i, length), Kind.Mark, i, i + length));
                i += length;
            }
        }
        return tokens;
    }

    /// <summary>The stretches that differ, from a longest-common-subsequence alignment.</summary>
    private static List<Hunk> Diff(List<Token> a, List<Token> b)
    {
        var prefix = 0;
        while (prefix < a.Count && prefix < b.Count && a[prefix].Text == b[prefix].Text) prefix++;
        var suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[a.Count - 1 - suffix].Text == b[b.Count - 1 - suffix].Text) suffix++;

        var n = a.Count - prefix - suffix;
        var m = b.Count - prefix - suffix;
        var lengths = new ushort[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                lengths[i, j] = a[prefix + i].Text == b[prefix + j].Text
                    ? (ushort)(lengths[i + 1, j + 1] + 1)
                    : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
            }
        }

        var hunks = new List<Hunk>();
        int x = 0, y = 0;
        bool Same() => x < n && y < m && a[prefix + x].Text == b[prefix + y].Text;
        while (x < n || y < m)
        {
            if (Same())
            {
                x++;
                y++;
                continue;
            }
            int fromX = x, fromY = y;
            while ((x < n || y < m) && !Same())
            {
                if (y >= m || (x < n && lengths[x + 1, y] >= lengths[x, y + 1])) x++;
                else y++;
            }
            hunks.Add(new Hunk(prefix + fromX, prefix + x, prefix + fromY, prefix + y));
        }
        return hunks;
    }

    private static void Judge(Comparison c, Hunk hunk)
    {
        int aStart = hunk.AStart, aEnd = hunk.AEnd, bStart = hunk.BStart, bEnd = hunk.BEnd;
        while (aStart < aEnd && c.A[aStart].Kind == Kind.Mark) aStart++;
        while (aEnd > aStart && c.A[aEnd - 1].Kind == Kind.Mark) aEnd--;
        while (bStart < bEnd && c.B[bStart].Kind == Kind.Mark) bStart++;
        while (bEnd > bStart && c.B[bEnd - 1].Kind == Kind.Mark) bEnd--;
        if (aStart == aEnd || bStart == bEnd) return;

        var from = c.A.GetRange(aStart, aEnd - aStart);
        var to = c.B.GetRange(bStart, bEnd - bStart);
        var fromText = c.Original[from[0].Start..from[^1].End];
        var toText = c.Edited[to[0].Start..to[^1].End];
        void Skip(string why) => c.Result.Skipped.Add($"{fromText} → {toText}: {why}");

        if (from.Concat(to).Any(t => t.Kind == Kind.Mark))
        {
            Skip("the change has punctuation in it");
        }
        else if (TouchesSymbol(c.A, aStart, aEnd) || TouchesSymbol(c.B, bStart, bEnd))
        {
            Skip("part of a path, address or code symbol");
        }
        else if (from.All(t => t.Kind == Kind.Han) && to.All(t => t.Kind == Kind.Han))
        {
            if (c.Translated) Skip("not learned in English output");
            else JudgeChinese(c, bStart, bEnd, fromText, toText, Skip);
        }
        else if (from.All(t => t.Kind == Kind.Word) && to.All(t => t.Kind == Kind.Word))
        {
            JudgeEnglish(c, from.Count, to.Count, fromText, toText, Skip);
        }
        else if (c.Translated)
        {
            Skip("not learned in English output");
        }
        else
        {
            JudgeMixed(c, from, to, fromText, toText, Skip);
        }
    }

    /// <summary>foo_bar, a.com, ab@x.com, C:\foo: a word glued to a symbol is a name for a machine, not something misheard.</summary>
    private static bool TouchesSymbol(List<Token> tokens, int start, int end)
    {
        static bool Glued(Token first, Token second) => first.End == second.Start;
        const string AlwaysSymbols = "_/\\@#=~|*";
        if (tokens[start].Kind == Kind.Word && start > 0 && tokens[start - 1].Kind == Kind.Mark && Glued(tokens[start - 1], tokens[start]))
        {
            var mark = tokens[start - 1].Text;
            if (AlwaysSymbols.Contains(mark)) return true;
            if (mark is "." or ":" && start > 1 && tokens[start - 2].Kind != Kind.Mark && Glued(tokens[start - 2], tokens[start - 1])) return true;
        }
        if (tokens[end - 1].Kind == Kind.Word && end < tokens.Count && tokens[end].Kind == Kind.Mark && Glued(tokens[end - 1], tokens[end]))
        {
            var mark = tokens[end].Text;
            if (AlwaysSymbols.Contains(mark)) return true;
            if (mark is "." or ":" && end + 1 < tokens.Count && tokens[end + 1].Kind != Kind.Mark && Glued(tokens[end], tokens[end + 1])) return true;
        }
        return false;
    }

    // ---- Chinese to Chinese ----

    private static void JudgeChinese(Comparison c, int bStart, int bEnd, string from, string to, Action<string> skip)
    {
        if (from.Length > MaxChineseChange || to.Length > MaxChineseChange)
        {
            skip("the change is too long");
            return;
        }
        if (from.Concat(to).Any(ch => Numerals.Contains(ch)))
        {
            skip("a number was changed");
            return;
        }
        if (from.Length == to.Length && Enumerable.Range(0, from.Length).Where(i => from[i] != to[i])
                .All(i => GrammarHomophones.Any(group => group.Contains(from[i]) && group.Contains(to[i]))))
        {
            skip("same-sounding grammar characters");
            return;
        }
        if (!SoundsClose(from, to))
        {
            skip("sounds too different, looks like a change of meaning");
            return;
        }

        var (wideFrom, wideTo) = WithContext(c, bStart, bEnd, from, to);
        if (wideFrom.Length < 2 || wideTo.Length < 2 || wideFrom.Length > MaxChineseChange || wideTo.Length > MaxChineseChange)
        {
            skip("only one character, not safe to replace");
            return;
        }
        c.Result.Pairs.Add(new CorrectionPair(wideFrom, wideTo));
    }

    private static bool SoundsClose(string from, string to)
    {
        var a = from.Select(Pinyin.Fuzzy).ToArray();
        var b = to.Select(Pinyin.Fuzzy).ToArray();
        if (a.Concat(b).Any(s => s == null)) return false;
        if (from.Length == to.Length)
        {
            var changed = Enumerable.Range(0, a.Length).Where(i => from[i] != to[i]).ToList();
            var close = changed.Count(i => a[i] == b[i] || Distance(a[i]!.ToCharArray(), b[i]!.ToCharArray()) <= 1);
            return close * 3 >= changed.Count * 2;
        }
        return Math.Abs(from.Length - to.Length) == 1 && Distance(a, b) <= 1;
    }

    /// <summary>Replacing a lone character everywhere goes wrong ("达 → 大"), so widen it into the word around it: 加拿达 → 加拿大.</summary>
    private static (string From, string To) WithContext(Comparison c, int bStart, int bEnd, string from, string to)
    {
        bool Free(int index) => c.B[index].Kind == Kind.Han && !c.Hunks.Any(h => index >= h.BStart && index < h.BEnd);
        var left = bStart;
        while (left > 0 && Free(left - 1)) left--;
        var right = bEnd;
        while (right < c.B.Count && Free(right)) right++;

        var run = string.Concat(c.B.GetRange(left, right - left).Select(t => t.Text));
        var changeStart = bStart - left;
        var changeEnd = bEnd - left;
        var (start, end) = Words.Cover(run, changeStart, changeEnd);
        if (changeEnd - changeStart == 1 && end - start < 3)
        {
            if (start > 0 && !FunctionWords.Contains(run[start - 1])) start--;
            if (end < run.Length && !FunctionWords.Contains(run[end])) end++;
        }
        if (end - start > MaxChineseChange)
        {
            start = changeStart;
            end = changeEnd;
        }
        var before = run[start..changeStart];
        var after = run[changeEnd..end];
        return (before + from + after, before + to + after);
    }

    // ---- English to English ----

    private static void JudgeEnglish(Comparison c, int fromWords, int toWords, string from, string to, Action<string> skip)
    {
        if (fromWords > MaxEnglishWords || toWords > MaxEnglishWords)
        {
            skip("the change is too long");
            return;
        }
        if (LooksLikeNumberOrId(to))
        {
            skip("looks like a number or an ID");
            return;
        }
        if (Vocabulary.IsCode(from.Replace(" ", "")) && Vocabulary.IsCode(to.Replace(" ", ""))
            && from.Where(char.IsLetter).SequenceEqual(to.Where(char.IsLetter)))
        {
            skip("only the digits in a code changed");
            return;
        }

        if (string.Equals(from.Replace(" ", ""), to.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            {
                var inChinese = c.Original.Any(IsHan);
                if (to.Any(char.IsUpper) && (HasInnerCapital(to) || inChinese || !EnglishWords.AreCommon(to))) c.Result.Pairs.Add(new CorrectionPair("", to));
                else skip("only the capitals changed");
                return;
            }
            c.Result.Pairs.Add(new CorrectionPair(c.Translated ? "" : from, to));
            return;
        }

        var a = Letters(from);
        var b = Letters(to);
        if (Distance(a.ToCharArray(), b.ToCharArray()) / (double)Math.Max(a.Length, b.Length) > MaxSpellingDistance)
        {
            skip("spelled too differently");
            return;
        }
        if (!LooksLikeName(to))
        {
            skip("changed to an ordinary word");
            return;
        }
        // A real word can't be replaced everywhere, and the replacement rules only ever run on Chinese recognition.
        c.Result.Pairs.Add(new CorrectionPair(EnglishWords.AreCommon(from) || c.Translated ? "" : from, to));
    }

    // ---- Chinese to English, and the rest ----

    private static void JudgeMixed(Comparison c, List<Token> from, List<Token> to, string fromText, string toText, Action<string> skip)
    {
        // Handle real edits like "卖纸 → match的" where the speaker also appended a trailing Chinese particle.
        var trimmedTo = to;
        var trimmedToText = toText;
        if (to.Count >= 2 && to[^1].Kind == Kind.Han && to[^1].Text is "的" or "了"
            && to.Take(to.Count - 1).All(t => t.Kind == Kind.Word)
            && !(from.Count > 0 && from[^1].Text == to[^1].Text))
        {
            trimmedTo = to.GetRange(0, to.Count - 1);
            trimmedToText = c.Edited[trimmedTo[0].Start..trimmedTo[^1].End];
        }

        if (trimmedTo.All(t => t.Kind == Kind.Word))
        {
            var han = string.Concat(from.Where(t => t.Kind == Kind.Han).Select(t => t.Text));
            if (LooksLikeNumberOrId(trimmedToText))
            {
                skip("looks like a number or an ID");
            }
            else if (Vocabulary.IsCode(trimmedToText.Replace(" ", "")))
            {
                // Vocabulary already matches a code however it is read aloud (TW一, T W one), so no rule is needed.
                c.Result.Pairs.Add(new CorrectionPair("", trimmedToText));
            }
            else if (trimmedTo.Count <= MaxEnglishWords && LooksLikeName(trimmedToText))
            {
                if (from.Count > MaxChineseChange || (han.Length < 2 && from.Count < 2)) skip("the original is too short to replace safely");
                else if (han.Any(ch => Numerals.Contains(ch))) skip("a number was changed");
                else c.Result.Pairs.Add(new CorrectionPair(fromText, trimmedToText));
            }
            else if (trimmedTo.Count <= 2 && han.Length >= 2 && from.Count <= MaxChineseChange
                && !han.Any(ch => Numerals.Contains(ch)) && SoundsLikeEnglish(han, trimmedToText))
            {
                // Ordinary lowercase English terms misheard as near-homophone Chinese (e.g. "漏的 → load", "卖纸 → match").
                c.Result.Pairs.Add(new CorrectionPair(fromText, trimmedToText));
            }
            else
            {
                skip("doesn't look like a misheard word");
            }
            return;
        }
        skip(from.All(t => t.Kind == Kind.Word) ? "English changed to Chinese, looks like rewording" : "doesn't look like a misheard word");
    }

    /// <summary>True when a Chinese string sounds phonetically close to an English word/phrase (not a meaning translation).</summary>
    internal static bool SoundsLikeEnglish(string han, string english)
    {
        var a = Pinyin.PhoneticKey(han);
        var b = Pinyin.PhoneticKey(english);
        if (a.Length < 3 || b.Length < 3) return false;
        var minLen = Math.Min(a.Length, b.Length);
        var maxLen = Math.Max(a.Length, b.Length);
        if (maxLen > minLen * 2 + 1) return false;
        var keySim = 1.0 - Pinyin.EditDistance(a, b) / (double)maxLen;
        if (keySim >= 0.55) return true;
        var ca = Pinyin.ConsonantSkeleton(a);
        var cb = Pinyin.ConsonantSkeleton(b);
        if (ca.Length < 2 || cb.Length < 2) return false;
        var consSim = 1.0 - Pinyin.EditDistance(ca, cb) / (double)Math.Max(ca.Length, cb.Length);
        return consSim >= 0.75 && keySim >= 0.40;
    }

    /// <summary>
    /// Proper nouns, identifiers and English terms (e.g. JSON, X4B, Swift, Nora, 漏的→load) rarely collide with
    /// ordinary Chinese and often get misheard with slightly different characters each time, so 1 edit is enough to learn.
    /// </summary>
    public static bool IsHighConfidenceTerm(CorrectionPair pair)
    {
        if (string.IsNullOrWhiteSpace(pair.To)) return false;
        if (Vocabulary.IsCode(pair.To.Replace(" ", ""))) return true;
        return pair.To.Any(char.IsAsciiLetter) && !pair.To.Any(Pinyin.IsHan);
    }

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static bool HasInnerCapital(string text) => text.Split(' ').Any(word => word.Skip(1).Any(char.IsUpper));

    private static bool LooksLikeName(string text) => text.Any(ch => char.IsUpper(ch) || char.IsDigit(ch)) || !EnglishWords.AreCommon(text);

    /// <summary>Dates and plain numbers, and long letter-and-digit strings such as hashes or tracking IDs: one-offs, not words.</summary>
    private static bool LooksLikeNumberOrId(string text)
    {
        if (text.All(ch => char.IsDigit(ch) || ch is '-' or ' ')) return true;
        var compact = text.Replace(" ", "");
        return compact.Length >= 9 && compact.All(char.IsLetterOrDigit) && compact.Any(char.IsDigit) && compact.Any(char.IsLetter);
    }

    private static int Distance<T>(T[] a, T[] b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (EqualityComparer<T>.Default.Equals(a[i - 1], b[j - 1]) ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    // ---- "Remember a word" ----

    /// <summary>
    /// The stretch of <paramref name="dictated"/> that <paramref name="word"/> most likely corrects, or null if nothing is
    /// close enough. Comparison is by sound for Chinese, by spelling for English, and pinyin against letters across the two.
    /// </summary>
    public static string? FindSource(string word, string dictated)
    {
        var tokens = Tokenize(dictated);
        var wordIsHan = word.All(IsHan);
        var wordIsLatin = word.All(ch => IsWordChar(ch) || ch is ' ' or '\'' or '-');
        string? best = null;
        var bestScore = 0.0;
        for (var i = 0; i < tokens.Count; i++)
        {
            for (var length = 1; length <= MaxChineseChange && i + length <= tokens.Count; length++)
            {
                if (tokens[i + length - 1].Kind == Kind.Mark) break;
                var window = tokens.GetRange(i, length);
                var isHan = window.All(t => t.Kind == Kind.Han);
                var isLatin = window.All(t => t.Kind == Kind.Word);
                if (isLatin && length > MaxEnglishWords) continue;
                if (wordIsHan && isHan && Math.Abs(length - word.Length) > 1) continue;

                var text = dictated[window[0].Start..window[^1].End];
                if (text == word) continue;
                var sameScript = (wordIsHan && isHan) || (wordIsLatin && isLatin);
                var score = wordIsHan && isHan ? SoundSimilarity(word, text)
                    : wordIsLatin && isLatin ? Similarity(Letters(word), Letters(text))
                    : Similarity(Romanized(word), Romanized(text));
                if (score < (sameScript ? 0.6 : 0.4) || score <= bestScore) continue;
                bestScore = score;
                best = text;
            }
        }
        return best;
    }

    private static double SoundSimilarity(string a, string b)
    {
        var x = a.Select(Pinyin.Fuzzy).ToArray();
        var y = b.Select(Pinyin.Fuzzy).ToArray();
        if (x.Concat(y).Any(s => s == null)) return 0;
        return 1 - Distance(x, y) / (double)Math.Max(x.Length, y.Length);
    }

    private static double Similarity(string a, string b) =>
        a.Length == 0 || b.Length == 0 ? 0 : 1 - Distance(a.ToCharArray(), b.ToCharArray()) / (double)Math.Max(a.Length, b.Length);

    private static string Romanized(string text)
    {
        var builder = new StringBuilder();
        foreach (var ch in text)
        {
            if (IsHan(ch)) builder.Append(Pinyin.Of(ch));
            else if (char.IsLetterOrDigit(ch)) builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    // ---- What Windows knows about words ----
    // Pinyin lives in Core/Pinyin.cs so Vocabulary's local fuzzy hotwords share the same ICU transliterator.

    /// <summary>Chinese word boundaries, also from the ICU in Windows.</summary>
    private static unsafe class Words
    {
        [DllImport("icu.dll", CharSet = CharSet.Ansi)]
        private static extern IntPtr ubrk_open(int type, string locale, char* text, int length, out int status);

        [DllImport("icu.dll")]
        private static extern int ubrk_next(IntPtr breaker);

        [DllImport("icu.dll")]
        private static extern void ubrk_close(IntPtr breaker);

        /// <summary>The whole words that cover start..end of <paramref name="run"/>; start..end itself if segmentation isn't available.</summary>
        public static (int Start, int End) Cover(string run, int start, int end)
        {
            try
            {
                fixed (char* text = run)
                {
                    var breaker = ubrk_open(1, "zh", text, run.Length, out var status);
                    if (status > 0 || breaker == IntPtr.Zero) return (start, end);
                    var coverStart = 0;
                    var coverEnd = run.Length;
                    for (var next = ubrk_next(breaker); next != -1; next = ubrk_next(breaker))
                    {
                        if (next <= start) coverStart = next;
                        if (next >= end)
                        {
                            coverEnd = next;
                            break;
                        }
                    }
                    ubrk_close(breaker);
                    return (coverStart, coverEnd);
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return (start, end);
            }
        }
    }

    /// <summary>Uses the Windows spell checker on the lower-case form to distinguish ordinary words from names.</summary>
    private static class EnglishWords
    {
        private static readonly Lazy<ISpellChecker?> Checker = new(Create);

        public static bool AreCommon(string text)
        {
            // Without a dictionary, assume a word is ordinary: that learns less, not more.
            if (Checker.Value is not { } checker) return true;
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (checker.Check(word.ToLowerInvariant(), out var errors) != 0 || errors.Next(out _) == 0) return false;
            }
            return true;
        }

        private static ISpellChecker? Create()
        {
            try
            {
                var factory = (ISpellCheckerFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC"))!)!;
                return factory.CreateSpellChecker("en-US", out var checker) == 0 ? checker : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISpellCheckerFactory
        {
            [PreserveSig] int get_SupportedLanguages(out IntPtr value);
            [PreserveSig] int IsSupported([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out int value);
            [PreserveSig] int CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out ISpellChecker value);
        }

        [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISpellChecker
        {
            [PreserveSig] int get_LanguageTag(out IntPtr value);
            [PreserveSig] int Check([MarshalAs(UnmanagedType.LPWStr)] string text, out IEnumSpellingError value);
        }

        [ComImport, Guid("803E3BD4-2828-4410-8290-418D1D73C762"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumSpellingError
        {
            [PreserveSig] int Next(out IntPtr value);
        }
    }
}
