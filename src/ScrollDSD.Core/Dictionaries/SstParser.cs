using System.Buffers.Binary;
using System.Text;

namespace ScrollDSD.Core.Dictionaries;

/// <summary>Reader for xTranslator SST dictionaries (magic SSU2..SSU9, versions 1..8).</summary>
internal static class SstParser
{
    private static readonly Dictionary<string, int> MagicToVersion = new(StringComparer.Ordinal)
    {
        ["SSU2"] = 1, ["SSU3"] = 2, ["SSU4"] = 3, ["SSU5"] = 4, ["SSU6"] = 5, ["SSU7"] = 6, ["SSU8"] = 7, ["SSU9"] = 8,
    };

    public static bool LooksLikeSst(byte[] data) => data.Length >= 4 && MagicToVersion.ContainsKey(Encoding.ASCII.GetString(data, 0, 4));

    public static List<RawPair> Parse(byte[] data)
    {
        if (!LooksLikeSst(data)) throw new InvalidDataException("不是有效的 xTranslator SST 词典（缺少 SSU2–SSU9 文件头）。");
        var version = MagicToVersion[Encoding.ASCII.GetString(data, 0, 4)];
        var pos = 4;
        try
        {
            if (version > 3) pos += 1; // v4 placeholder flag

            if (version > 7)
            {
                var masterCount = ReadI32(data, ref pos);
                if (masterCount is < 0 or > 10_000) throw new InvalidDataException("SST 主文件列表数量异常。");
                for (var i = 0; i < masterCount; i++) _ = ReadUtf16String(data, ref pos);
            }

            if (version > 6)
            {
                var colabCount = ReadI32(data, ref pos);
                if (colabCount is < 0 or > 1_000_000) throw new InvalidDataException("SST 协作标签数量异常。");
                for (var i = 0; i < colabCount; i++)
                {
                    _ = ReadI32(data, ref pos);
                    _ = ReadUtf16String(data, ref pos);
                }
            }

            var pairs = new List<RawPair>();
            while (pos < data.Length)
            {
                var start = pos;
                _ = data[pos++]; // list index (0 strings / 1 dlstrings / 2 ilstrings)
                if (version > 1)
                {
                    _ = ReadI32(data, ref pos);       // strID
                    _ = ReadU32(data, ref pos);       // formID
                    if (version > 4) pos += 4;        // record signature
                    pos += 4;                         // field signature
                    if (version > 2) pos += 2;        // index
                    if (version > 3)
                    {
                        pos += 2;                     // indexMax
                        pos += 4;                     // record hash
                    }
                    if (version > 5) pos += 1;        // colabId
                    if (pos > data.Length) throw new InvalidDataException("SST 记录头被截断。");
                }

                var parameters = data[pos++];
                var source = ReadUtf16String(data, ref pos);
                var translation = ReadUtf16String(data, ref pos);
                // Bit 7 (0x80) is the "pending" flag: untranslated placeholder entries are not useful as terms.
                if ((parameters & 0x80) == 0) pairs.Add(new RawPair(source, translation));
                if (pos <= start) throw new InvalidDataException("SST 记录游标未前进。");
            }
            return pairs;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or DecoderFallbackException)
        {
            throw new InvalidDataException($"SST v{version} 词典数据损坏（偏移 {pos}）：{ex.Message}", ex);
        }
    }

    private static int ReadI32(byte[] data, ref int pos)
    {
        if (pos + 4 > data.Length) throw new InvalidDataException("SST 文件意外结束。");
        var value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        return value;
    }

    private static uint ReadU32(byte[] data, ref int pos)
    {
        if (pos + 4 > data.Length) throw new InvalidDataException("SST 文件意外结束。");
        var value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        return value;
    }

    private static string ReadUtf16String(byte[] data, ref int pos)
    {
        var size = ReadI32(data, ref pos);
        if (size < 0 || (size & 1) != 0 || pos + size > data.Length)
            throw new InvalidDataException($"SST UTF-16 字符串长度无效（{size}）。");
        var value = Encoding.Unicode.GetString(data, pos, size);
        pos += size;
        return value;
    }
}
