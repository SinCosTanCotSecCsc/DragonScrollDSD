using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScrollDSD.Core.Models;

namespace ScrollDSD.Core.Dsd;

public sealed class DsdValidationResult
{
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public int EntryCount { get; set; }
}

/// <summary>Strict validator for DSD JSON files (schema, types, indexes, uniqueness and completeness).</summary>
public static class DsdValidator
{
    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "form_id", "editor_id", "type", "index", "string", "original", "conditions",
    };
    private static readonly Regex LocalIdRegex = new(@"^0[xX]([0-9A-Fa-f]{6})\|", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static DsdValidationResult ValidateBytes(byte[] bytes, string? expectedPlugin = null, IReadOnlyCollection<TranslationItem>? expectedItems = null)
    {
        var result = new DsdValidationResult();
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            result.Errors.Add("JSON 文件包含 UTF-8 BOM；DSD 的 JSON 解析器要求无 BOM 的 UTF-8。");
            return result;
        }
        string json;
        try
        {
            json = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            result.Errors.Add("JSON 不是有效的 UTF-8 编码：" + ex.Message);
            return result;
        }
        var parsed = ValidateJson(json, expectedPlugin, expectedItems);
        result.Errors.AddRange(parsed.Errors);
        result.Warnings.AddRange(parsed.Warnings);
        result.EntryCount = parsed.EntryCount;
        return result;
    }

    public static DsdValidationResult ValidateJson(string json, string? expectedPlugin = null, IReadOnlyCollection<TranslationItem>? expectedItems = null)
    {
        var result = new DsdValidationResult();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException ex)
        {
            result.Errors.Add("JSON 语法错误：" + ex.Message);
            return result;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                result.Errors.Add("DSD JSON 根节点必须是数组（[...]）。");
                return result;
            }
            result.EntryCount = root.GetArrayLength();
            if (result.EntryCount == 0)
            {
                result.Errors.Add("DSD JSON 数组为空，没有可用的翻译条目。");
                return result;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var written = new Dictionary<string, string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var element in root.EnumerateArray())
            {
                index++;
                var loc = $"第 {index} 条";
                if (element.ValueKind != JsonValueKind.Object)
                {
                    result.Errors.Add($"{loc}：必须是 JSON 对象。");
                    continue;
                }

                var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!AllowedProperties.Contains(prop.Name))
                        result.Errors.Add($"{loc}：包含 DSD 不支持的属性 \"{prop.Name}\"。");
                    if (!props.TryAdd(prop.Name, prop.Value))
                        result.Errors.Add($"{loc}：属性 \"{prop.Name}\" 重复。");
                }

                string? formId = null;
                if (!props.TryGetValue("form_id", out var fj) || fj.ValueKind != JsonValueKind.String)
                    result.Errors.Add($"{loc}：缺少字符串属性 form_id。");
                else
                {
                    formId = fj.GetString() ?? string.Empty;
                    if (!DsdSchema.FormIdRegex.IsMatch(formId))
                    {
                        result.Errors.Add($"{loc}：form_id \"{formId}\" 不符合 \"0xXXXXXX|Plugin.esp\" 格式。");
                    }
                    else
                    {
                        var m = LocalIdRegex.Match(formId);
                        if (m.Success && uint.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) == 0)
                            result.Errors.Add($"{loc}：form_id 的本地 FormID 不能为 0。");
                        var pluginPart = formId[(formId.IndexOf('|') + 1)..];
                        if (pluginPart.Equals("overwrite", StringComparison.OrdinalIgnoreCase))
                            result.Warnings.Add($"{loc}：form_id 指向保留目录名 overwrite，请确认这是有意的跨插件覆盖。");
                    }
                }

                string? type = null;
                if (!props.TryGetValue("type", out var tj) || tj.ValueKind != JsonValueKind.String)
                    result.Errors.Add($"{loc}：缺少字符串属性 type。");
                else
                {
                    type = tj.GetString() ?? string.Empty;
                    if (!DsdSchema.IsSupported(type)) result.Errors.Add($"{loc}：DSD 不支持字段类型 \"{type}\"。");
                }

                int? entryIndex = null;
                if (props.TryGetValue("index", out var ij))
                {
                    if (ij.ValueKind != JsonValueKind.Number || !ij.TryGetInt32(out var idx) || idx < 0)
                        result.Errors.Add($"{loc}：index 必须是非负整数。");
                    else
                    {
                        entryIndex = idx;
                        if (type != null && !DsdSchema.RequiresIndex(type))
                            result.Errors.Add($"{loc}：类型 {type} 不需要 index，按 DSD 规范不应写入 index。");
                    }
                }
                else if (type != null && DsdSchema.RequiresIndex(type))
                {
                    result.Errors.Add($"{loc}：类型 {type} 必须包含 index。");
                }

                string? editorId = null;
                if (props.TryGetValue("editor_id", out var ej))
                {
                    if (ej.ValueKind == JsonValueKind.String) editorId = ej.GetString();
                    else if (ej.ValueKind != JsonValueKind.Null) result.Errors.Add($"{loc}：editor_id 必须是字符串或 null。");
                }
                if (type == "GMST DATA" && string.IsNullOrWhiteSpace(editorId))
                    result.Errors.Add($"{loc}：GMST DATA 必须提供非空的 editor_id，DSD 依靠它定位游戏设置。");

                string? text = null;
                if (!props.TryGetValue("string", out var sj) || sj.ValueKind != JsonValueKind.String)
                    result.Errors.Add($"{loc}：缺少字符串属性 string。");
                else
                {
                    text = sj.GetString() ?? string.Empty;
                    if (text.Length == 0) result.Errors.Add($"{loc}：译文 string 为空。");
                }

                if (props.TryGetValue("original", out var oj) && oj.ValueKind != JsonValueKind.String)
                    result.Errors.Add($"{loc}：original 必须是字符串（DSD 1.4+ 已弃用，生成器不会写入）。");
                if (props.TryGetValue("conditions", out var cj))
                {
                    if (cj.ValueKind != JsonValueKind.Array || cj.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(c.GetString())))
                        result.Errors.Add($"{loc}：conditions 必须是非空字符串数组。");
                }

                if (formId != null && type != null)
                {
                    var key = MakeKey(formId, type, entryIndex);
                    if (!seen.Add(key)) result.Errors.Add($"{loc}：重复的 form_id + type + index 组合（{formId} / {type} / {entryIndex?.ToString() ?? "无"}），DSD 只会保留其中一个。");
                    if (text != null) written[key] = text;
                }
            }

            if (expectedItems != null)
            {
                var expected = new Dictionary<string, TranslationItem>(StringComparer.Ordinal);
                foreach (var item in expectedItems)
                {
                    // MCM/Interface text items are validated separately against their translation file.
                    if (item.IsMcm) continue;
                    if (item.Source == TranslationSource.Pending || item.State == TranslationState.Error || string.IsNullOrEmpty(item.Translation))
                    {
                        result.Errors.Add($"翻译不完整：{item.FormId} / {item.TypeKey}{(item.Index.HasValue ? " / index " + item.Index.Value : "")} 尚未完成。");
                        continue;
                    }
                    expected[MakeKey(item.FormId, item.TypeKey, item.Index)] = item;
                }
                if (expected.Count != result.EntryCount)
                    result.Errors.Add($"条目数量不一致：应为 {expected.Count} 条，JSON 中实际为 {result.EntryCount} 条。");
                foreach (var kv in expected)
                {
                    if (!written.TryGetValue(kv.Key, out var actual))
                        result.Errors.Add($"缺少条目：{kv.Value.FormId} / {kv.Value.TypeKey}{(kv.Value.Index.HasValue ? " / index " + kv.Value.Index.Value : "")}。");
                    else if (!string.Equals(actual, kv.Value.Translation, StringComparison.Ordinal))
                        result.Errors.Add($"译文不一致：{kv.Value.FormId} / {kv.Value.TypeKey} 的 JSON 文本与当前译文不匹配。");
                }
                foreach (var key in written.Keys)
                {
                    if (!expected.ContainsKey(key)) result.Errors.Add($"JSON 中存在多余的条目：{key}。");
                }
            }
        }

        if (result.Errors.Count > 12) result.Errors.RemoveRange(12, result.Errors.Count - 12);
        return result;
    }

    public static string MakeKey(string formId, string type, int? index)
    {
        var pipe = formId.IndexOf('|');
        var idPart = pipe >= 0 ? formId[..pipe] : formId;
        var plugin = pipe >= 0 ? formId[(pipe + 1)..].ToLowerInvariant() : string.Empty;
        uint numeric = 0;
        if (idPart.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) uint.TryParse(idPart.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out numeric);
        return $"0x{numeric:X6}|{plugin}|{type}|{(index.HasValue ? index.Value.ToString(CultureInfo.InvariantCulture) : "-")}";
    }
}
