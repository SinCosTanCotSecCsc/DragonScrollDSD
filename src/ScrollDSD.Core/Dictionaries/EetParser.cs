using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;

namespace ScrollDSD.Core.Dictionaries;

internal readonly record struct RawPair(string Source, string Target);

/// <summary>Parsers for ESP-ESM Translator (EET) binary v3 and XML dictionary files.</summary>
internal static class EetParser
{
    public static List<RawPair> ParseBinary(byte[] data)
    {
        if (data.Length < 24 || Encoding.ASCII.GetString(data, 0, 4) != "EET_")
            throw new InvalidDataException("不是有效的 EET 词典文件（缺少 EET_ 文件头）。");

        var pos = 4;
        var typeDt = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
        if (typeDt is not (1 or 2))
            throw new InvalidDataException($"不支持的 EET 文件类型 {typeDt}（仅支持 Classique / BDD）。");
        var version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
        if (version != 3)
            throw new InvalidDataException($"不支持的 EET 版本 {version}（当前仅验证并支持 EET v3）。");
        Expect(data, ref pos, "GAME");
        var game = ReadString(data, ref pos, 2);
        _ = game;
        Expect(data, ref pos, "LINE");
        var count = ReadU32(data, ref pos);
        if (count > (data.Length - pos) / 62) throw new InvalidDataException("EET 记录数量超出文件范围。");

        var pairs = new List<RawPair>((int)Math.Min(count, 1_000_000));
        for (var i = 0u; i < count; i++)
        {
            if (pos + 4 > data.Length) throw new InvalidDataException($"EET 第 {i + 1} 条记录被截断。");
            var size = ReadU32(data, ref pos);
            if (size < 62 || pos + (long)size > data.Length) throw new InvalidDataException($"EET 第 {i + 1} 条记录长度无效。");
            var recordStart = pos;
            var limit = pos + (int)size;
            try
            {
                var group = ReadString(data, ref pos, 4, limit);
                var formId = ReadString(data, ref pos, 4, limit);
                var editorId = ReadString(data, ref pos, 4, limit);
                var field = ReadString(data, ref pos, 4, limit);
                var original = ReadString(data, ref pos, 4, limit);
                var translation = ReadString(data, ref pos, 4, limit);
                var personal = ReadString(data, ref pos, 4, limit);
                _ = (group, formId, editorId, field, personal);
                pos += 4; // index (int32)
                pos += 2; // status (int16)
                pos += 4; // text id (int32)
                _ = ReadString(data, ref pos, 4, limit); // comment
                pos += 4; // original hash
                _ = ReadString(data, ref pos, 4, limit); // normalized original
                pos += 4; // normalized hash
                SkipBlob(data, ref pos, limit); // number cache (original)
                SkipBlob(data, ref pos, limit); // number cache (translation)
                if (pos + 4 <= limit) pos += 4; // optional icon
                pairs.Add(new RawPair(original, translation));
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidDataException or DecoderFallbackException)
            {
                throw new InvalidDataException($"EET 第 {i + 1} 条记录解析失败：{ex.Message}", ex);
            }
            pos = limit;
            if (pos < recordStart) throw new InvalidDataException("EET 记录游标异常。");
        }
        return pairs;
    }

    public static List<RawPair> ParseXml(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("EET XML 解析失败：" + ex.Message, ex);
        }

        var pairs = new List<RawPair>();
        var nodes = doc.Descendants().Where(e => e.Name.LocalName.Equals("ESP", StringComparison.OrdinalIgnoreCase));
        foreach (var node in nodes)
        {
            var original = node.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("ORIGINAL", StringComparison.OrdinalIgnoreCase))?.Value;
            var translation = node.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("TRADUIT", StringComparison.OrdinalIgnoreCase))?.Value;
            if (original != null && translation != null) pairs.Add(new RawPair(original, translation));
        }
        return pairs;
    }

    private static void Expect(byte[] data, ref int pos, string magic)
    {
        if (pos + magic.Length > data.Length || Encoding.ASCII.GetString(data, pos, magic.Length) != magic)
            throw new InvalidDataException($"EET 文件在偏移 {pos} 处缺少 {magic} 标记。");
        pos += magic.Length;
    }

    private static uint ReadU32(byte[] data, ref int pos)
    {
        if (pos + 4 > data.Length) throw new InvalidDataException("EET 文件意外结束。");
        var value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        return value;
    }

    private static string ReadString(byte[] data, ref int pos, int width, int? limit = null)
    {
        var max = limit ?? data.Length;
        if (pos + width > max) throw new InvalidDataException("字符串长度字段越界。");
        long len = width == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2)) : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += width;
        if (len < 0 || pos + len > max) throw new InvalidDataException("字符串内容越界。");
        var value = Encoding.UTF8.GetString(data, pos, (int)len);
        pos += (int)len;
        return value;
    }

    private static void SkipBlob(byte[] data, ref int pos, int limit)
    {
        if (pos + 4 > limit) throw new InvalidDataException("数据块长度字段越界。");
        var len = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        if (pos + (long)len > limit) throw new InvalidDataException("数据块内容越界。");
        pos += (int)len;
    }
}
