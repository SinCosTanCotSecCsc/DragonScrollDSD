using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Translation;

public sealed class ParsedTerm
{
    public string Source { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
}

public sealed class ParsedResponse
{
    public Dictionary<int, string> Translations { get; init; } = new();
    public List<ParsedTerm> Terms { get; init; } = new();
}

/// <summary>Tolerant parser for JSON translation responses from local models.</summary>
public static class ResponseParser
{
    private static readonly Regex ThinkRegex = new(@"<think>.*?</think>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex FenceRegex = new(@"```(?:json)?\s*(.*?)```", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> TermsPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "terms", "term", "terminology", "glossary", "glossaryTerms", "extracted_terms", "extractedTerms",
    };
    private static readonly HashSet<string> WrapperPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "result", "resultObject", "data", "output", "response",
    };

    public static Dictionary<int, string> Parse(string raw, IReadOnlyCollection<int> expectedIds)
        => ParseResponse(raw, expectedIds).Translations;

    public static ParsedResponse ParseResponse(string raw, IReadOnlyCollection<int> expectedIds)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new FormatException("模型返回内容为空。");
        var cleaned = ThinkRegex.Replace(raw, string.Empty).Trim();
        var candidates = new List<string>();
        AddCandidate(candidates, cleaned);
        foreach (Match m in FenceRegex.Matches(cleaned)) AddCandidate(candidates, m.Groups[1].Value);
        var stripped = cleaned.TrimStart('`').Trim();
        if (stripped.StartsWith("json", StringComparison.OrdinalIgnoreCase)) stripped = stripped[4..].TrimStart();
        AddCandidate(candidates, stripped);
        foreach (var bracketCandidate in ExtractBracketCandidates(cleaned)) AddCandidate(candidates, bracketCandidate);

        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var map = Interpret(doc.RootElement, expectedIds);
                if (map.Count > 0)
                {
                    return new ParsedResponse { Translations = map, Terms = InterpretTerms(doc.RootElement) };
                }
            }
            catch (JsonException)
            {
                // Try the next candidate.
            }
        }
        throw new FormatException("模型输出不是有效的翻译 JSON，无法解析出译文。原始输出片段：" + TextUtil.Truncate(raw, 220));
    }

    private static List<ParsedTerm> InterpretTerms(JsonElement root)
    {
        var result = new List<ParsedTerm>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectTerms(root, result, seen, 0);
        return result;
    }

    private static void CollectTerms(JsonElement node, List<ParsedTerm> result, HashSet<string> seen, int depth)
    {
        if (depth > 3 || node.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in node.EnumerateObject())
        {
            if (TermsPropertyNames.Contains(prop.Name))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in prop.Value.EnumerateArray())
                    {
                        if (element.ValueKind != JsonValueKind.Object) continue;
                        var source = GetAnyString(element, "source", "original", "term", "en", "src", "原文");
                        var target = GetAnyString(element, "target", "translation", "zh", "translated", "dst", "译文");
                        AddTerm(result, seen, source, target);
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in prop.Value.EnumerateObject())
                    {
                        if (entry.Value.ValueKind == JsonValueKind.String)
                        {
                            AddTerm(result, seen, entry.Name, entry.Value.GetString());
                        }
                        else if (entry.Value.ValueKind == JsonValueKind.Object)
                        {
                            AddTerm(result, seen, entry.Name, GetAnyString(entry.Value, "target", "translation", "zh", "translated", "dst", "译文"));
                        }
                    }
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object && WrapperPropertyNames.Contains(prop.Name))
            {
                CollectTerms(prop.Value, result, seen, depth + 1);
            }
        }
    }

    private static string? GetAnyString(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String) continue;
            foreach (var name in names)
            {
                if (!prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var value = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
        }
        return null;
    }

    private static void AddTerm(List<ParsedTerm> result, HashSet<string> seen, string? source, string? target)
    {
        source = (source ?? string.Empty).Trim();
        target = (target ?? string.Empty).Trim();
        if (source.Length == 0 || target.Length == 0) return;
        if (!seen.Add(source)) return;
        result.Add(new ParsedTerm { Source = source, Target = target });
    }

    private static void AddCandidate(List<string> candidates, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        candidates.Add(text.Trim());
    }

    private static IEnumerable<string> ExtractBracketCandidates(string text)
    {
        // Try the earliest JSON-looking opener first, using the last matching closer.
        var obj = text.IndexOf('{');
        var arr = text.IndexOf('[');
        var starts = new List<(int index, char open, char close)>();
        if (obj >= 0) starts.Add((obj, '{', '}'));
        if (arr >= 0) starts.Add((arr, '[', ']'));
        foreach (var s in starts.OrderBy(x => x.index))
        {
            var end = text.LastIndexOf(s.close);
            if (end > s.index) yield return text[s.index..(end + 1)];
        }
    }

    private static Dictionary<int, string> Interpret(JsonElement root, IReadOnlyCollection<int> expectedIds)
    {
        var map = new Dictionary<int, string>();
        InterpretInto(root, map, expectedIds);
        return map;
    }

    private static void InterpretInto(JsonElement root, Dictionary<int, string> map, IReadOnlyCollection<int> expectedIds)
    {
        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var ordered = new List<string>();
                foreach (var element in root.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        ordered.Add(element.GetString() ?? string.Empty);
                        continue;
                    }
                    if (element.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetId(element, out var id) && TryGetTranslation(element, out var text))
                    {
                        map[id] = text;
                    }
                    else if (TryGetTranslation(element, out var textOnly))
                    {
                        ordered.Add(textOnly);
                    }
                }
                if (map.Count == 0 && ordered.Count == expectedIds.Count)
                {
                    var ids = expectedIds.ToList();
                    for (var i = 0; i < ids.Count; i++) map[ids[i]] = ordered[i];
                }
                else if (ordered.Count > 0)
                {
                    // Fill missing ids in order when the model omitted only some ids.
                    var missing = expectedIds.Where(id => !map.ContainsKey(id)).ToList();
                    if (ordered.Count == missing.Count)
                    {
                        for (var i = 0; i < missing.Count; i++) map[missing[i]] = ordered[i];
                    }
                }
                break;
            }
            case JsonValueKind.Object:
            {
                // Wrapper object: {"translations":[...]} or {"results":[...]} etc.
                foreach (var wrapper in new[] { "translations", "translation", "results", "result", "data", "items", "output" })
                {
                    if (root.TryGetProperty(wrapper, out var inner))
                    {
                        if (inner.ValueKind == JsonValueKind.Array)
                        {
                            InterpretInto(inner, map, expectedIds);
                            if (map.Count > 0) return;
                        }
                        else if (inner.ValueKind == JsonValueKind.Object)
                        {
                            InterpretInto(inner, map, expectedIds);
                            if (map.Count > 0) return;
                        }
                    }
                }
                if (TryGetId(root, out var singleId) && TryGetTranslation(root, out var singleText))
                {
                    map[singleId] = singleText;
                    return;
                }
                // Object keyed by id: {"1":"译文"} or {"1":{"translation":"译文"}}
                foreach (var prop in root.EnumerateObject())
                {
                    if (!int.TryParse(prop.Name.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) continue;
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        map[id] = prop.Value.GetString() ?? string.Empty;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object && TryGetTranslation(prop.Value, out var text))
                    {
                        map[id] = text;
                    }
                }
                break;
            }
        }
    }

    private static bool TryGetId(JsonElement obj, out int id)
    {
        id = 0;
        foreach (var name in new[] { "id", "Id", "ID", "index", "idx", "key" })
        {
            if (!obj.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out id)) return true;
            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id)) return true;
        }
        return false;
    }

    private static bool TryGetTranslation(JsonElement obj, out string text)
    {
        foreach (var name in new[] { "translation", "Translation", "text", "target", "zh", "result", "translated", "output", "译文" })
        {
            if (!obj.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String)
            {
                text = value.GetString() ?? string.Empty;
                return true;
            }
        }
        text = string.Empty;
        return false;
    }
}
