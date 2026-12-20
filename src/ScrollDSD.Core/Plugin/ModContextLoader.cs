using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Plugin;

public static class ModContextLimits
{
    /// <summary>Upper bound for the mod background text sent with each model request.</summary>
    public const int MaxChars = 5000;
}

public sealed class ModContextResult
{
    public string Text { get; init; } = string.Empty;
    public List<string> Sources { get; init; } = new();
    public bool HasPluginDescription { get; init; }
}

/// <summary>
/// Collects optional "what is this mod about" background for the LLM: the TES4 SNAM description plus
/// README / description files shipped next to the plugin. The text is context only; it is never exported.
/// </summary>
public static class ModContextLoader
{
    private static readonly Regex HtmlComment = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex HtmlScriptStyle = new(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlLineBreak = new(@"<\s*(br|/p|/div|/li|/tr|/h[1-6])\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ExcessBlankLines = new(@"\n[ \t]*\n(?:[ \t]*\n)+", RegexOptions.Compiled);
    private static readonly Regex TrailingSpaces = new(@"[ \t]+(?=\n)", RegexOptions.Compiled);
    private static readonly string[] IntroPrefixes = { "readme", "说明", "介绍", "简介", "description", "about", "modinfo", "info.txt" };
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".md", ".markdown", ".html", ".htm" };

    static ModContextLoader()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    public static ModContextResult BuildAutoContext(PluginInfo plugin, int maxChars = ModContextLimits.MaxChars)
    {
        if (maxChars < 50) maxChars = 50;
        var sections = new List<(string Title, string Body)>();
        var sources = new List<string>();
        var seenBodies = new HashSet<string>(StringComparer.Ordinal);

        var desc = CleanContextText(plugin.Description, maxChars);
        var hasDesc = false;
        if (desc.Length > 0)
        {
            sections.Add(("插件内嵌介绍（TES4 SNAM）", desc));
            sources.Add("插件内嵌介绍");
            seenBodies.Add(desc);
            hasDesc = true;
        }

        if (!string.IsNullOrWhiteSpace(plugin.FilePath))
        {
            var remaining = Math.Max(300, maxChars - Math.Min(maxChars, desc.Length + 40));
            foreach (var file in FindIntroFiles(plugin.FilePath))
            {
                if (sources.Count >= 4) break;
                try
                {
                    var perFileLimit = Math.Max(200, Math.Min(2600, remaining));
                    var body = ReadContextFile(file, perFileLimit);
                    if (body.Length < 2 || seenBodies.Contains(body)) continue;
                    sections.Add(($"说明文件：{Path.GetFileName(file)}", body));
                    sources.Add(Path.GetFileName(file));
                    seenBodies.Add(body);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // A broken or locked optional README must never block plugin selection/extraction.
                }
            }
        }

        if (sections.Count == 0) return new ModContextResult { HasPluginDescription = false };
        var sb = new StringBuilder();
        foreach (var (title, body) in sections)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("【").Append(title).Append("】\n").Append(body);
        }
        return new ModContextResult
        {
            Text = CleanContextText(sb.ToString(), maxChars),
            Sources = sources,
            HasPluginDescription = hasDesc,
        };
    }

    /// <summary>File names that are likely to describe the mod itself (not config or changelogs).</summary>
    public static List<string> FindIntroFiles(string pluginPath)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(pluginPath)) return result;
        var fullPath = Path.GetFullPath(pluginPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return result;

        var dirs = new List<string> { dir };
        // MO2/FOMOD mods often keep the plugin in a Data subfolder while the README sits one level up.
        if (Path.GetFileName(dir).Equals("Data", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Directory.GetParent(dir)?.FullName;
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) dirs.Add(parent);
        }

        foreach (var d in dirs)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(d, "*", SearchOption.TopDirectoryOnly); }
            catch { continue; }
            foreach (var file in files.OrderBy(f => FilePriority(Path.GetFileName(f))).ThenBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(file);
                var ext = Path.GetExtension(file);
                if (!TextExtensions.Contains(ext)) continue;
                var lower = name.ToLowerInvariant();
                var matches = IntroPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal)) ||
                              name.Contains("说明", StringComparison.Ordinal) || name.Contains("介绍", StringComparison.Ordinal) || name.Contains("简介", StringComparison.Ordinal);
                if (!matches) continue;
                try { if (new FileInfo(file).Length is 0 or > 512 * 1024) continue; } catch { continue; }
                if (!result.Contains(file, StringComparer.OrdinalIgnoreCase)) result.Add(file);
                if (result.Count >= 6) break;
            }
            if (result.Count >= 6) break;
        }

        // FOMOD metadata often contains a concise, human-written module description.
        foreach (var d in dirs)
        {
            var info = Path.Combine(d, "fomod", "info.xml");
            if (File.Exists(info) && !result.Contains(info, StringComparer.OrdinalIgnoreCase)) result.Add(info);
        }
        return result;
    }

    private static int FilePriority(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith("readme")) return 0;
        if (lower.StartsWith("description") || lower.StartsWith("about") || lower.StartsWith("modinfo")) return 1;
        if (name.StartsWith("说明") || name.StartsWith("介绍") || name.StartsWith("简介")) return 2;
        return 3;
    }

    /// <summary>Reads a text/markdown/HTML/FOMOD XML file into clean, size-limited context text.</summary>
    public static string ReadContextFile(string path, int maxChars = ModContextLimits.MaxChars)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("找不到说明文件。", path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var toRead = (int)Math.Min(fi.Length, 512 * 1024);
        var buffer = new byte[toRead];
        var read = 0;
        while (read < toRead)
        {
            var n = stream.Read(buffer, read, toRead - read);
            if (n <= 0) break;
            read += n;
        }
        var raw = DecodeBytes(buffer.AsSpan(0, read).ToArray());
        var ext = fi.Extension.ToLowerInvariant();
        string text;
        if (ext is ".html" or ".htm")
        {
            text = StripHtml(raw);
        }
        else if (ext == ".xml")
        {
            text = ExtractXmlDescriptions(raw) ?? StripHtml(raw);
        }
        else
        {
            text = raw;
        }
        return CleanContextText(text, maxChars);
    }

    public static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var text = HtmlComment.Replace(html, " ");
        text = HtmlScriptStyle.Replace(text, " ");
        text = HtmlLineBreak.Replace(text, "\n");
        text = HtmlTag.Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        return text.Replace('\u00A0', ' ');
    }

    public static string CleanContextText(string? raw, int maxChars = ModContextLimits.MaxChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = TextUtil.NormalizeNewlines(raw).Replace('\0', ' ');
        var lines = text.Split('\n').Select(l => l.TrimEnd()).ToArray();
        text = string.Join("\n", lines);
        text = TrailingSpaces.Replace(text, string.Empty);
        text = ExcessBlankLines.Replace(text, "\n\n");
        text = text.Trim();
        if (text.Length <= maxChars) return text;
        var cut = maxChars - 1;
        if (cut < 1) return text[..Math.Min(text.Length, maxChars)];
        return text[..cut].TrimEnd() + "…";
    }

    private static string DecodeBytes(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(data); }
        catch (DecoderFallbackException)
        {
            try { return Encoding.GetEncoding("GB18030").GetString(data); }
            catch { return Encoding.Latin1.GetString(data); }
        }
    }

    private static string? ExtractXmlDescriptions(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var values = doc.Descendants()
                .Where(e => e.Name.LocalName.Equals("description", StringComparison.OrdinalIgnoreCase))
                .Select(e => WebUtility.HtmlDecode(StripHtml(e.Value)).Trim())
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return values.Count == 0 ? null : string.Join("\n", values);
        }
        catch
        {
            return null;
        }
    }
}
