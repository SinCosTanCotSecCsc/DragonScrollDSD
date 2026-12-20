using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ScrollDSD.Core.Util;

/// <summary>Shared text helpers used across extraction, dictionary matching and validation.</summary>
public static class TextUtil
{
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CjkRegex = new(@"[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]", RegexOptions.Compiled);
    private static readonly Regex PlaceholderRegex = new(
        @"<[^<>]+>|\{[^{}]*\}|%[A-Za-z0-9_]+%|%[sdif]|\$\w+|\\n",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LatinLetterRegex = new(@"[A-Za-z]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // Any Unicode letter (Latin, Japanese kana/kanji, Chinese, Korean, Cyrillic…). Used to decide whether text has
    // natural-language content at all; Chinese/Japanese text must NOT be skipped as "already Chinese".
    private static readonly Regex AnyLetterRegex = new(@"\p{L}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // Internal script/record identifiers such as "CWSharedInfoStack" or "DB10_QuestName" are not prose and
    // local models usually copy them unchanged; copy them through untouched instead of failing validation.
    private static readonly Regex InternalIdentifierRegex = new(
        @"^(?:[A-Za-z0-9]+_)+[A-Za-z0-9_]+$|^[A-Za-z][a-z0-9]+(?:[A-Z][a-z0-9]+){2,}$|^[A-Z]{2,}(?:[A-Z][a-z0-9]+){2,}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WordTokenRegex = new(@"[A-Za-z0-9]+(?:['’\-][A-Za-z0-9]+)*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<char> InvalidFileChars = new(Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }));

    public static string NormalizeNewlines(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>Key for a strict (full-text) dictionary lookup: newline-normalised and trimmed.</summary>
    public static string NormalizeExactKey(string? value) => NormalizeNewlines(value).Trim();

    /// <summary>Key for a tolerant lookup: whitespace runs collapsed to one space.</summary>
    public static string NormalizeLooseKey(string? value) => WhitespaceRegex.Replace(NormalizeExactKey(value), " ").Trim();

    public static bool HasCjk(string? value) => !string.IsNullOrEmpty(value) && CjkRegex.IsMatch(value);

    public static bool HasLatinLetter(string? value) => !string.IsNullOrEmpty(value) && LatinLetterRegex.IsMatch(value);

    /// <summary>
    /// True when the text contains natural-language letters in any script (English, Japanese, Chinese, Korean…).
    /// Only empty text, numbers, punctuation/symbols, placeholders and identifier-like internal tokens are skipped.
    /// There is deliberately no "already Chinese" detection: Japanese text containing kanji must still be translated.
    /// </summary>
    public static bool NeedsTranslation(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        // Text consisting only of tags/placeholders (for example "<Alias=Player>.") or numbers/symbols has nothing
        // for the model to translate; copying it through avoids false "missing Chinese" validation errors.
        var normalized = NormalizeNewlines(source).Trim();
        var outsidePlaceholders = PlaceholderRegex.Replace(normalized, " ");
        if (!AnyLetterRegex.IsMatch(outsidePlaceholders)) return false;
        // Mod/system names and acronyms (DMCO, CGO, TrueHUD, TrueHUD API) are kept in their original form.
        if (IsNameOrAcronymSequence(outsidePlaceholders.Trim())) return false;
        // Identifier-like single tokens (no whitespace) are internal names, not prose.
        return !InternalIdentifierRegex.IsMatch(normalized);
    }

    private static readonly Regex AsciiWordRegex = new(@"[A-Za-z0-9][A-Za-z0-9+'\-]*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool IsAcronymOrBrandToken(string token)
    {
        if (token.Length == 0) return false;
        var letters = token.Where(char.IsLetter).ToList();
        if (letters.Count == 0) return false;
        // All-caps acronyms such as DMCO, CGO, API, HUD, DWB.
        if (letters.Count >= 2 && letters.All(char.IsUpper)
            && token.All(c => char.IsUpper(c) || char.IsDigit(c) || c is '+' or '-' or '/' or '.'))
            return true;
        // CamelCase product/mod names such as TrueHUD, TrueHud, PO3.
        var upper = letters.Count(char.IsUpper);
        return upper >= 2 && char.IsUpper(token[0])
               && token.All(c => char.IsLetterOrDigit(c) || c is '+' or '-' or '/' or '.');
    }

    /// <summary>True for sequences made only of acronyms/brand-style names and separators, e.g. "DMCO", "TrueHUD API", "CGO/DWB".</summary>
    private static bool IsNameOrAcronymSequence(string text)
    {
        if (text.Length == 0 || text.Length > 40) return false;
        if (!text.Any(char.IsAsciiLetter)) return false;
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) || c is '+' or '-' or '/' or '.' or ':' or '&' or '(' or ')' or '_') continue;
            return false;
        }
        var tokens = AsciiWordRegex.Matches(text);
        if (tokens.Count == 0) return false;
        foreach (Match match in tokens)
        {
            if (!IsAcronymOrBrandToken(match.Value)) return false;
        }
        return true;
    }

    public static IReadOnlyList<string> ExtractTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        var result = new List<string>();
        foreach (Match match in PlaceholderRegex.Matches(text))
        {
            result.Add(match.Value);
        }
        return result;
    }

    /// <summary>Returns a human-readable description of placeholder differences, or null when balanced.</summary>
    public static string? DescribeTokenMismatch(string source, string target)
    {
        var a = ExtractTokens(source).GroupBy(x => x, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var b = ExtractTokens(target).GroupBy(x => x, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var missing = new List<string>();
        var added = new List<string>();
        foreach (var kv in a)
        {
            b.TryGetValue(kv.Key, out var count);
            if (count < kv.Value) missing.Add(kv.Value - count > 1 ? $"{kv.Key} ×{kv.Value - count}" : kv.Key);
        }
        foreach (var kv in b)
        {
            a.TryGetValue(kv.Key, out var count);
            if (count < kv.Value) added.Add(kv.Value - count > 1 ? $"{kv.Key} ×{kv.Value - count}" : kv.Key);
        }
        if (missing.Count == 0 && added.Count == 0) return null;
        var parts = new List<string>();
        if (missing.Count > 0) parts.Add("缺少 " + string.Join("、", missing.Take(5)) + (missing.Count > 5 ? " …" : ""));
        if (added.Count > 0) parts.Add("多出 " + string.Join("、", added.Take(5)) + (added.Count > 5 ? " …" : ""));
        return string.Join("；", parts);
    }

    public static List<string> TokenizeWords(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        foreach (Match m in WordTokenRegex.Matches(text))
        {
            result.Add(m.Value);
        }
        return result;
    }

    public static List<(string Word, int Index)> TokenizeWordPositions(string? text)
    {
        var result = new List<(string, int)>();
        if (string.IsNullOrEmpty(text)) return result;
        foreach (Match m in WordTokenRegex.Matches(text)) result.Add((m.Value, m.Index));
        return result;
    }

    /// <summary>Character ranges occupied by tags / placeholders; glossary matching must ignore text inside them.</summary>
    public static List<(int Start, int Length)> GetPlaceholderSpans(string? text)
    {
        var spans = new List<(int, int)>();
        if (string.IsNullOrEmpty(text)) return spans;
        foreach (Match m in PlaceholderRegex.Matches(text)) spans.Add((m.Index, m.Length));
        return spans;
    }

    public static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var oneLine = value.Replace("\r", " ").Replace("\n", " ⏎ ");
        return oneLine.Length <= maxChars ? oneLine : oneLine[..Math.Max(0, maxChars - 1)] + "…";
    }

    public static string ToHex(uint value, int digits = 6) => "0x" + value.ToString("X" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:0.#} MB";
        return $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB";
    }

    public static string SanitizeFileName(string? name, string fallback = "DSD_Mod")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (ch < 32 || InvalidFileChars.Contains(ch)) sb.Append('_');
            else sb.Append(ch);
        }
        var result = sb.ToString().Trim(' ', '.');
        if (result.Length == 0) result = fallback;
        if (result.Length > 80) result = result[..80].Trim();
        return result;
    }
}
