using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ScrollDSD.Core.Mcm;

public sealed class McmTextEntry
{
    /// <summary>Zero-based line index inside the original translation file.</summary>
    public int LineIndex { get; init; }
    /// <summary>Translation key including the leading '$', e.g. "$SU_PageMain".</summary>
    public string Key { get; init; } = string.Empty;
    /// <summary>English source value (text after the first tab, without the line ending).</summary>
    public string Value { get; init; } = string.Empty;
}

public sealed class McmLine
{
    public int LineIndex { get; init; }
    /// <summary>Original line text without the line ending. Preserved verbatim for non-entry lines.</summary>
    public string Raw { get; init; } = string.Empty;
    public McmTextEntry? Entry { get; init; }
}

/// <summary>
/// Skyrim Interface/Translations text file used by SkyUI MCM (UTF-16 LE with BOM in most mods).
/// Lines are "$KEY&lt;TAB&gt;value"; every other line is preserved verbatim.
/// </summary>
public sealed class McmTranslationFile
{
    private static readonly Regex EntryRegex = new(@"^(\$[^\t]+)\t(.*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private Encoding _writeEncoding = new UnicodeEncoding(false, true, true);
    private byte[] _preamble = { 0xFF, 0xFE };

    public string FilePath { get; private init; } = string.Empty;
    public string FileName { get; private init; } = string.Empty;
    /// <summary>Relative output path in the mod, always using forward slashes: "Interface/Translations/&lt;file&gt;".</summary>
    public string RelativePath { get; private init; } = string.Empty;
    public string EncodingName { get; private init; } = string.Empty;
    public string Sha256 { get; private init; } = string.Empty;
    public string NewLine { get; private init; } = "\r\n";
    public bool EndsWithNewLine { get; private init; }
    public IReadOnlyList<McmLine> Lines { get; private init; } = Array.Empty<McmLine>();
    public IReadOnlyList<McmTextEntry> Entries { get; private init; } = Array.Empty<McmTextEntry>();

    /// <summary>Number of key/tab/value entries (including empty values).</summary>
    public int EntryCount => Entries.Count;

    /// <summary>
    /// Finds "&lt;plugin dir&gt;/Interface/Translations/&lt;plugin stem&gt;_English.txt".
    /// If the plugin sits in a "Data" folder, the parent folder is checked as the mod root as well.
    /// </summary>
    public static McmTranslationFile? Find(string? pluginPath)
    {
        if (string.IsNullOrWhiteSpace(pluginPath)) return null;
        string full;
        try { full = Path.GetFullPath(pluginPath); } catch { return null; }
        var stem = Path.GetFileNameWithoutExtension(full);
        if (string.IsNullOrWhiteSpace(stem)) return null;

        var pluginDir = Path.GetDirectoryName(full);
        var roots = new List<string>();
        if (!string.IsNullOrEmpty(pluginDir))
        {
            roots.Add(pluginDir);
            var leaf = Path.GetFileName(pluginDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (leaf.Equals("Data", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(pluginDir);
                if (!string.IsNullOrEmpty(parent)) roots.Add(parent);
            }
        }

        var wanted = stem + "_English.txt";
        foreach (var root in roots)
        {
            var translationsDir = Path.Combine(root, "Interface", "Translations");
            if (!Directory.Exists(translationsDir)) continue;
            try
            {
                var match = Directory.EnumerateFiles(translationsDir, "*.txt", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => Path.GetFileName(f).Equals(wanted, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    return Load(match, "Interface/Translations/" + Path.GetFileName(match));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Unreadable translation folders are treated as absent; the plugin itself is still usable.
            }
        }
        return null;
    }

    public static McmTranslationFile Load(string filePath, string? relativePath = null)
    {
        var full = Path.GetFullPath(filePath);
        var bytes = File.ReadAllBytes(full);
        var (text, writeEncoding, preamble, encodingName) = DecodeBytes(bytes);
        var (lines, newLine, endsWithNewLine) = ParseLines(text);

        var result = new McmTranslationFile
        {
            FilePath = full,
            FileName = Path.GetFileName(full),
            RelativePath = (relativePath ?? ("Interface/Translations/" + Path.GetFileName(full))).Replace('\\', '/'),
            EncodingName = encodingName,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            NewLine = newLine,
            EndsWithNewLine = endsWithNewLine,
            Lines = lines,
            Entries = lines.Where(l => l.Entry != null).Select(l => l.Entry!).ToList(),
        };
        result._writeEncoding = writeEncoding;
        result._preamble = preamble;
        return result;
    }

    /// <summary>Builds the translated file bytes, preserving encoding (incl. BOM), line endings and non-entry lines.</summary>
    public byte[] BuildTranslatedBytes(IReadOnlyDictionary<int, string> translations)
    {
        foreach (var kv in translations)
        {
            if (kv.Key < 0 || kv.Key >= Lines.Count || Lines[kv.Key].Entry == null)
                throw new InvalidOperationException($"MCM 翻译行号无效：{kv.Key}。");
            if (kv.Value == null) throw new InvalidOperationException($"MCM 译文为空：{Lines[kv.Key].Entry!.Key}。");
            if (kv.Value.Contains('\r') || kv.Value.Contains('\n'))
                throw new InvalidOperationException($"MCM/Interface 译文不能包含实际换行：{Lines[kv.Key].Entry!.Key}（换行请保留字面量 \\n）。");
        }

        var sb = new StringBuilder();
        for (var i = 0; i < Lines.Count; i++)
        {
            if (i > 0) sb.Append(NewLine);
            var line = Lines[i];
            if (line.Entry != null && translations.TryGetValue(line.LineIndex, out var translated))
            {
                sb.Append(line.Entry.Key).Append('\t').Append(translated);
            }
            else
            {
                // Non-entry lines and entries intentionally left untouched stay byte-for-byte identical.
                sb.Append(line.Raw);
            }
        }
        if (EndsWithNewLine && Lines.Count > 0) sb.Append(NewLine);

        var body = _writeEncoding.GetBytes(sb.ToString());
        if (_preamble.Length == 0) return body;
        var output = new byte[_preamble.Length + body.Length];
        Buffer.BlockCopy(_preamble, 0, output, 0, _preamble.Length);
        Buffer.BlockCopy(body, 0, output, _preamble.Length, body.Length);
        return output;
    }

    /// <summary>Re-reads generated bytes and checks structure, keys, raw lines and translated values.</summary>
    public List<string> ValidateTranslatedBytes(byte[] bytes, IReadOnlyDictionary<int, string> translations)
    {
        var errors = new List<string>();
        foreach (var kv in translations)
        {
            if (kv.Key < 0 || kv.Key >= Lines.Count || Lines[kv.Key].Entry == null)
            {
                errors.Add($"译文行号 {kv.Key} 在原翻译文件中不存在");
                continue;
            }
            if (kv.Value == null || kv.Value.Contains('\r') || kv.Value.Contains('\n'))
                errors.Add($"{Lines[kv.Key].Entry!.Key} 的译文为空或包含实际换行");
        }

        string text;
        try
        {
            (text, _, _, _) = DecodeBytes(bytes);
        }
        catch (Exception ex)
        {
            errors.Add("无法解码生成的文件：" + ex.Message);
            return errors;
        }

        var (outLines, _, outEnds) = ParseLines(text);
        if (outLines.Count != Lines.Count)
        {
            errors.Add($"行数不一致：原文件 {Lines.Count} 行，生成文件 {outLines.Count} 行");
            return errors;
        }
        if (outEnds != EndsWithNewLine) errors.Add("文件末尾换行状态与原文件不一致");
        if (Lines.Count > 1 && !text.Contains(NewLine, StringComparison.Ordinal))
            errors.Add("换行符风格与原文件不一致");

        for (var i = 0; i < Lines.Count; i++)
        {
            var src = Lines[i];
            var expected = src.Entry != null && translations.TryGetValue(src.LineIndex, out var translated)
                ? src.Entry.Key + "\t" + translated
                : src.Raw;
            if (!string.Equals(outLines[i].Raw, expected, StringComparison.Ordinal))
                errors.Add($"第 {i + 1} 行与预期不一致");
        }
        return errors;
    }

    private static (string Text, Encoding WriteEncoding, byte[] Preamble, string EncodingName) DecodeBytes(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            return (text, new UnicodeEncoding(false, true, true), new byte[] { 0xFF, 0xFE }, "UTF-16 LE");
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            return (text, new UnicodeEncoding(true, true, true), new byte[] { 0xFE, 0xFF }, "UTF-16 BE");
        }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            return (text, new UTF8Encoding(true, true), new byte[] { 0xEF, 0xBB, 0xBF }, "UTF-8 (BOM)");
        }
        try
        {
            var strict = new UTF8Encoding(false, true);
            var text = strict.GetString(bytes);
            return (text, new UTF8Encoding(false, true), Array.Empty<byte>(), "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            // Legacy ANSI files are readable as Latin-1; the generated Chinese file is written as UTF-16 LE (Skyrim's standard).
            var text = Encoding.Latin1.GetString(bytes);
            return (text, new UnicodeEncoding(false, true, true), new byte[] { 0xFF, 0xFE }, "UTF-16 LE (converted from ANSI)");
        }
    }

    private static (List<McmLine> Lines, string NewLine, bool EndsWithNewLine) ParseLines(string text)
    {
        string newLine;
        if (text.Contains("\r\n", StringComparison.Ordinal)) newLine = "\r\n";
        else if (text.Contains('\n')) newLine = "\n";
        else if (text.Contains('\r')) newLine = "\r";
        else newLine = "\r\n";

        var endsWithNewLine = text.EndsWith("\r\n", StringComparison.Ordinal) || text.EndsWith('\n') || text.EndsWith('\r');
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = new List<string>();
        if (normalized.Length > 0)
        {
            rawLines.AddRange(normalized.Split('\n'));
            if (endsWithNewLine && rawLines.Count > 0 && rawLines[^1].Length == 0) rawLines.RemoveAt(rawLines.Count - 1);
        }

        var lines = new List<McmLine>(rawLines.Count);
        for (var i = 0; i < rawLines.Count; i++)
        {
            var raw = rawLines[i];
            var match = EntryRegex.Match(raw);
            if (match.Success)
            {
                var entry = new McmTextEntry { LineIndex = i, Key = match.Groups[1].Value, Value = match.Groups[2].Value };
                lines.Add(new McmLine { LineIndex = i, Raw = raw, Entry = entry });
            }
            else
            {
                lines.Add(new McmLine { LineIndex = i, Raw = raw, Entry = null });
            }
        }
        return (lines, newLine, endsWithNewLine);
    }
}
