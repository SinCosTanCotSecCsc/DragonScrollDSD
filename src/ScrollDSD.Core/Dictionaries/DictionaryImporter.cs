using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Dictionaries;

/// <summary>
/// Imports 和光汉化 (With Light) dictionaries as well as common dictionary formats into English→Chinese terms.
/// Content-based detection: EET binary/XML, xTranslator SST, CSV/TSV and JSON.
/// </summary>
public static class DictionaryImporter
{
    private static readonly string[] SourceKeys = { "source", "original", "en", "english", "from", "src", "str", "ssource", "原文", "英文" };
    private static readonly string[] TargetKeys = { "target", "translation", "zh", "chinese", "to", "dst", "strans", "traduit", "string", "trans", "result", "译文", "翻译", "中文" };

    static DictionaryImporter()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch { /* CodePages provider is optional; UTF-8 files still work. */ }
    }

    public static DictionaryImportResult ImportFile(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("找不到词典文件。", path);
        var data = File.ReadAllBytes(path);
        if (data.Length == 0) throw new InvalidDataException("词典文件为空。");
        var result = new DictionaryImportResult
        {
            FilePath = Path.GetFullPath(path),
            FileName = Path.GetFileName(path),
            Sha256 = Convert.ToHexString(SHA256.HashData(data)),
        };

        List<RawPair> raw;
        string format;
        if (data.Length >= 4 && Encoding.ASCII.GetString(data, 0, 4) == "EET_")
        {
            raw = EetParser.ParseBinary(data);
            format = "ESP-ESM Translator EET";
        }
        else if (SstParser.LooksLikeSst(data))
        {
            raw = SstParser.Parse(data);
            format = $"xTranslator SST (v{SstParserVersion(data)})";
        }
        else
        {
            var text = DecodeText(data);
            var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (trimmed.StartsWith('<'))
            {
                raw = EetParser.ParseXml(text);
                format = "EET / XML";
            }
            else if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            {
                raw = ParseJson(text);
                format = "JSON";
            }
            else
            {
                raw = ParseDelimited(text, out var delimiterName);
                format = delimiterName;
            }
        }

        result.TotalRead = raw.Count;
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in raw)
        {
            ct.ThrowIfCancellationRequested();
            var source = TextUtil.NormalizeNewlines(pair.Source).Trim();
            var target = TextUtil.NormalizeNewlines(pair.Target).Trim();
            if (source.Length == 0 || target.Length == 0) { result.Skipped++; continue; }
            if (source == target) { result.Skipped++; continue; }
            if (source.Contains('\0') || target.Contains('\0')) { result.Skipped++; continue; }
            // This tool targets Simplified Chinese localization; reject untranslated or non-Chinese targets.
            if (TextUtil.HasLatinLetter(source) && !TextUtil.HasCjk(target)) { result.Skipped++; continue; }
            if (!accepted.TryAdd(source, target))
            {
                // First occurrence wins inside a single dictionary; identical duplicates are harmless.
                if (accepted[source] != target) result.Skipped++;
                else result.Skipped++;
            }
        }
        if (accepted.Count == 0)
            throw new InvalidDataException($"未能从该文件提取有效的英译中词条（格式：{format}，读取 {raw.Count} 条，全部为空、未翻译、不含中文或无效）。请确认选择和光汉化词典（SST / EET）或包含“原文 / 译文”两列的表格。");
        result.Entries = accepted;
        result.Accepted = accepted.Count;
        result.Format = format;
        return result;
    }

    private static string SstParserVersion(byte[] data)
    {
        var magic = Encoding.ASCII.GetString(data, 0, 4);
        return magic.Length == 4 && magic[3] is >= '2' and <= '9' ? (magic[3] - '1').ToString() : "?";
    }

    private static string DecodeText(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        try
        {
            return new UTF8Encoding(false, true).GetString(data);
        }
        catch (DecoderFallbackException)
        {
            // Chinese Windows text files are often GBK/GB18030 encoded.
            try { return Encoding.GetEncoding("GB18030").GetString(data); }
            catch { return Encoding.Latin1.GetString(data); }
        }
    }

    private static List<RawPair> ParseJson(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var pairs = new List<RawPair>();
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in root.EnumerateArray()) ReadJsonElement(element, pairs);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            // Wrapper objects such as {"entries":[...]} or {"terms":[...]}.
            JsonElement? array = null;
            foreach (var name in new[] { "entries", "terms", "data", "items", "dictionary" })
            {
                if (TryGetPropertyIgnoreCase(root, name, out var candidate) && candidate.ValueKind == JsonValueKind.Array)
                {
                    array = candidate;
                    break;
                }
            }
            if (array.HasValue)
            {
                foreach (var element in array.Value.EnumerateArray()) ReadJsonElement(element, pairs);
            }
            else
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        pairs.Add(new RawPair(prop.Name, prop.Value.GetString() ?? string.Empty));
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object && TryGetTarget(prop.Value, out var target))
                    {
                        pairs.Add(new RawPair(prop.Name, target));
                    }
                }
            }
        }
        return pairs;
    }

    private static void ReadJsonElement(JsonElement element, List<RawPair> pairs)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            var values = element.EnumerateArray().ToArray();
            if (values.Length >= 2 && values[0].ValueKind == JsonValueKind.String && values[1].ValueKind == JsonValueKind.String)
                pairs.Add(new RawPair(values[0].GetString() ?? string.Empty, values[1].GetString() ?? string.Empty));
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        if (!TryGetSource(element, out var source)) return;
        if (TryGetTarget(element, out var target)) pairs.Add(new RawPair(source, target));
    }

    private static bool TryGetSource(JsonElement element, out string source)
    {
        foreach (var key in SourceKeys)
        {
            if (TryGetPropertyIgnoreCase(element, key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                source = value.GetString() ?? string.Empty;
                return true;
            }
        }
        source = string.Empty;
        return false;
    }

    private static bool TryGetTarget(JsonElement element, out string target)
    {
        foreach (var key in TargetKeys)
        {
            if (TryGetPropertyIgnoreCase(element, key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                target = value.GetString() ?? string.Empty;
                return true;
            }
        }
        target = string.Empty;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static List<RawPair> ParseDelimited(string text, out string formatName)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sample = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Take(8).ToArray();
        if (sample.Length == 0) { formatName = "文本"; return new List<RawPair>(); }

        char delimiter = '\0';
        var bestCount = 0;
        foreach (var candidate in new[] { '\t', ',', ';', '|' })
        {
            var count = sample.Sum(line => line.Count(c => c == candidate));
            if (count > bestCount) { bestCount = count; delimiter = candidate; }
        }

        if (delimiter == '\0')
        {
            formatName = "文本 (原文 = 译文)";
            return ParseEqualsText(lines);
        }

        formatName = delimiter == '\t' ? "TSV (原文 / 译文)" : delimiter == ',' ? "CSV (原文 / 译文)" : $"分隔文本 ({delimiter})";
        var rows = ParseCsvRows(text, delimiter);
        var pairs = new List<RawPair>();
        var sourceIndex = -1;
        var targetIndex = -1;
        var startRow = 0;
        if (rows.Count > 0)
        {
            var header = rows[0];
            for (var i = 0; i < header.Count; i++)
            {
                var h = header[i].Trim().TrimStart('\uFEFF').ToLowerInvariant();
                if (sourceIndex < 0 && SourceKeys.Contains(h)) sourceIndex = i;
                if (targetIndex < 0 && TargetKeys.Contains(h)) targetIndex = i;
            }
            if (sourceIndex >= 0 && targetIndex >= 0 && sourceIndex != targetIndex)
            {
                startRow = 1;
            }
            else
            {
                sourceIndex = 0;
                targetIndex = 1;
            }
        }

        for (var r = startRow; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row.Count == 0) continue;
            if (row.Count <= Math.Max(sourceIndex, targetIndex))
            {
                // Some two-column exports use "=" inside a single unquoted field; tolerate that as a fallback.
                if (row.Count == 1 && TrySplitPair(row[0], out var a, out var b)) pairs.Add(new RawPair(a, b));
                continue;
            }
            var source = row[sourceIndex];
            var target = row[targetIndex];
            if (string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(target)) continue;
            pairs.Add(new RawPair(source, target));
        }
        return pairs;
    }

    private static List<RawPair> ParseEqualsText(string[] lines)
    {
        var pairs = new List<RawPair>();
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith("//")) continue;
            if (TrySplitPair(line, out var source, out var target)) pairs.Add(new RawPair(source, target));
        }
        return pairs;
    }

    private static bool TrySplitPair(string line, out string source, out string target)
    {
        source = target = string.Empty;
        foreach (var sep in new[] { "=>", "\t", " = ", "=" })
        {
            var idx = line.IndexOf(sep, StringComparison.Ordinal);
            if (idx <= 0) continue;
            source = line[..idx].Trim();
            target = line[(idx + sep.Length)..].Trim();
            return source.Length > 0 && target.Length > 0;
        }
        return false;
    }

    /// <summary>Small RFC-4180-style row parser that supports quoted delimiters and embedded newlines.</summary>
    private static List<List<string>> ParseCsvRows(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(ch);
            }
            else if (ch == '"' && cell.Length == 0)
            {
                inQuotes = true;
            }
            else if (ch == delimiter)
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString());
                cell.Clear();
                rows.Add(row);
                row = new List<string>();
            }
            else cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
