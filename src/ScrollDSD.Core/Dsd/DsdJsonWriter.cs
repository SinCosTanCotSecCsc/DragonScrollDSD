using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ScrollDSD.Core.Models;

namespace ScrollDSD.Core.Dsd;

/// <summary>Creates RFC 8259 DSD JSON with the exact property set DSD expects.</summary>
public static class DsdJsonWriter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static List<DsdEntry> CreateEntries(IReadOnlyList<TranslationItem> items)
    {
        // MCM/Interface text items are written to Interface/Translations, never into DSD JSON.
        items = items.Where(i => !i.IsMcm).ToList();
        var missing = items.Where(i => i.Source == TranslationSource.Pending || i.State == TranslationState.Error || string.IsNullOrEmpty(i.Translation)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"仍有 {missing.Count} 条文本尚未完成翻译，无法生成 DSD JSON。");
        if (items.Count == 0) throw new InvalidOperationException("没有可导出的条目。");

        var entries = new List<DsdEntry>(items.Count);
        foreach (var item in items)
        {
            var entry = new DsdEntry
            {
                FormId = item.FormId,
                Type = item.TypeKey,
                String = item.Translation!,
            };
            if (!string.IsNullOrWhiteSpace(item.EditorId)) entry.EditorId = item.EditorId;
            if (item.TypeKey == "GMST DATA" && string.IsNullOrWhiteSpace(item.EditorId))
                throw new InvalidOperationException($"GMST DATA {item.FormId} 缺少 editor_id，无法生成 DSD 条目。");
            if (DsdSchema.RequiresIndex(item.TypeKey))
            {
                if (!item.Index.HasValue) throw new InvalidOperationException($"{item.TypeKey} {item.FormId} 缺少必需的 index。");
                entry.Index = item.Index.Value;
            }
            entries.Add(entry);
        }
        return entries;
    }

    public static string Serialize(IReadOnlyList<DsdEntry> entries)
    {
        return JsonSerializer.Serialize(entries, Options).Replace("\r\n", "\n") + "\n";
    }

    /// <summary>Serializes and strips any potential BOM by explicitly using new UTF8Encoding(false).</summary>
    public static byte[] SerializeToUtf8Bytes(IReadOnlyList<DsdEntry> entries)
    {
        var json = Serialize(entries);
        return new UTF8Encoding(false).GetBytes(json);
    }
}
