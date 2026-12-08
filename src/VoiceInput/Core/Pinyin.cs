using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace VoiceInput.Core;

/// <summary>
/// Toneless Mandarin pinyin and phonetic helpers backed by Windows' built-in ICU (Windows 10 1903+),
/// with zero bundled dictionary tables. Shared by local fuzzy hotword matching and correction learning.
/// </summary>
internal static class Pinyin
{
    private static readonly object Gate = new();
    private static readonly Dictionary<char, string?> Known = new();
    private static IntPtr transliterator;
    private static bool opened;

    [DllImport("icu.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr utrans_openU(string id, int idLength, int direction, string? rules, int rulesLength, IntPtr parseError, out int status);

    [DllImport("icu.dll", CharSet = CharSet.Unicode)]
    private static extern void utrans_transUChars(IntPtr transliterator, [In, Out] char[] text, ref int textLength, int capacity, int start, ref int limit, out int status);

    public static bool IsHan(char c) => c is (>= '㐀' and <= '鿿') or (>= '豈' and <= '﫿') or '〇';

    /// <summary>Toneless ASCII pinyin for a single Han character (e.g. "马" → "ma"), or null if unavailable.</summary>
    public static string? Of(char han)
    {
        lock (Gate)
        {
            if (Known.TryGetValue(han, out var known)) return known;
            return Known[han] = Transliterate(han);
        }
    }

    /// <summary>Folded the way accents blur sounds: zh/z, ch/c, sh/s, n/l at the start, -ng/-n at the end.</summary>
    public static string? Fuzzy(char han)
    {
        var syllable = Of(han);
        if (syllable == null) return null;
        if (syllable.StartsWith("zh", StringComparison.Ordinal) || syllable.StartsWith("ch", StringComparison.Ordinal) || syllable.StartsWith("sh", StringComparison.Ordinal))
        {
            syllable = syllable[0] + syllable[2..];
        }
        else if (syllable[0] == 'n' && !syllable.StartsWith("ng", StringComparison.Ordinal))
        {
            syllable = "l" + syllable[1..];
        }
        return syllable.EndsWith("ng", StringComparison.Ordinal) ? syllable[..^1] : syllable;
    }

    /// <summary>Fuzzy pinyin sequence for an all-Han string, or null if any character can't be transliterated.</summary>
    public static string[]? FuzzySequence(string han)
    {
        var result = new string[han.Length];
        for (var i = 0; i < han.Length; i++)
        {
            if (Fuzzy(han[i]) is not { } s) return null;
            result[i] = s;
        }
        return result;
    }

    /// <summary>
    /// Rough Latin phonetic normalization so Mandarin transliterations ("漏的" → "lode", "波托内克" → "botonek")
    /// can be compared directly against English words ("load" → "lod", "bottleneck" → "botlnek").
    /// </summary>
    public static string PhoneticKey(string text)
    {
        var raw = new StringBuilder();
        foreach (var ch in text)
        {
            if (IsHan(ch))
            {
                if (Of(ch) is { } p) raw.Append(p);
            }
            else if (char.IsAsciiLetter(ch))
            {
                raw.Append(char.ToLowerInvariant(ch));
            }
        }
        var s = raw.ToString();
        if (s.Length == 0) return "";
        // Fold common English/pinyin orthographic equivalents to a shared coarse alphabet.
        // Handle multi-letter affricates before collapsing standalone 'c' → 'k'.
        s = s.Replace("tch", "C").Replace("ch", "C").Replace("zh", "z").Replace("sh", "s")
             .Replace("ph", "f").Replace("ck", "k").Replace("qu", "kw").Replace("gh", "")
             .Replace("dge", "j").Replace("tion", "sn").Replace("sion", "sn")
             .Replace("oo", "u").Replace("ou", "o").Replace("oa", "o").Replace("ow", "o")
             .Replace("ee", "i").Replace("ea", "i").Replace("ie", "i").Replace("ei", "i").Replace("ai", "a").Replace("ay", "a")
             .Replace("ng", "n").Replace("q", "k").Replace("x", "s").Replace("c", "k").Replace("C", "c").Replace("y", "i").Replace("w", "u");
        // Drop consecutive duplicate letters.
        var compact = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (compact.Length == 0 || compact[^1] != ch) compact.Append(ch);
        }
        // English silent trailing 'e' ("make", "scale", "move") vs pinyin epenthetic final vowel ("漏的" → "lode").
        if (compact.Length > 2 && compact[^1] == 'e') compact.Length--;
        return compact.ToString();
    }

    /// <summary>Consonant skeleton of a phonetic key (e.g. "lode" / "load" → "ld", "botonek" / "bottleneck" → "btnk").</summary>
    public static string ConsonantSkeleton(string phoneticKey)
    {
        var sb = new StringBuilder(phoneticKey.Length);
        foreach (var ch in phoneticKey)
        {
            if (ch is 'a' or 'e' or 'i' or 'o' or 'u') continue;
            // Fold voiced/unvoiced and accent-blurred pairs so "思维复/Swift", "卖纸/match", "迪卡普/decouple" align.
            var folded = ch switch
            {
                'v' or 'f' => 'f',
                'z' or 's' or 'j' or 'c' => 's',
                'l' or 'r' => 'l',
                'g' => 'k',
                'd' => 't',
                'b' => 'p',
                _ => ch,
            };
            if (sb.Length == 0 || sb[^1] != folded) sb.Append(folded);
        }
        return sb.ToString();
    }

    /// <summary>Edit distance between two character sequences (small strings).</summary>
    public static int EditDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var row = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) row[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var diag = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diag + (a[i - 1] == b[j - 1] ? 0 : 1));
                diag = above;
            }
        }
        return row[b.Length];
    }

    private static string? Transliterate(char han)
    {
        try
        {
            if (!opened)
            {
                opened = true;
                transliterator = utrans_openU("Han-Latin", -1, 0, null, 0, IntPtr.Zero, out _);
            }
            if (transliterator == IntPtr.Zero) return null;
            var buffer = new char[32];
            buffer[0] = han;
            int length = 1, limit = 1;
            utrans_transUChars(transliterator, buffer, ref length, buffer.Length, 0, ref limit, out var status);
            if (status > 0) return null;
            var plain = string.Concat(new string(buffer, 0, length).Normalize(NormalizationForm.FormD)
                .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant().Trim();
            return plain.Length > 0 && plain.All(char.IsAsciiLetter) ? plain : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
