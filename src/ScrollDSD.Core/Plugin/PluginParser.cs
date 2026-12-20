using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ScrollDSD.Core.Dsd;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Plugin;

/// <summary>
/// Clean-room Skyrim SE/AE TES4 plugin reader that extracts every text field supported by
/// Dynamic String Distributor (DSD) 1.5. The original plugin is only ever read.
/// </summary>
public static class PluginParser
{
    private const uint FlagDeleted = 0x00000020;
    private const uint FlagCompressed = 0x00040000;
    private const uint FlagLocalized = 0x00000080;
    private const uint FlagMaster = 0x00000001;
    private const uint FlagLight = 0x00000200;

    private static readonly HashSet<string> FullNameRecords = new(StringComparer.Ordinal)
    {
        "ACTI", "ALCH", "AMMO", "APPA", "ARMO", "AVIF", "BOOK", "CELL", "CONT", "CLAS", "DOOR", "ENCH", "EXPL",
        "FLOR", "FURN", "HAZD", "INGR", "KEYM", "LCTN", "LIGH", "MESG", "MGEF", "MISC", "PERK", "PROJ", "QUST",
        "RACE", "SCRL", "SHOU", "SLGM", "SPEL", "TACT", "TREE", "WATR", "WEAP", "WOOP", "WRLD", "NPC_",
    };

    private static readonly HashSet<string> DescRecords = new(StringComparer.Ordinal)
    {
        "LSCR", "AMMO", "ARMO", "AVIF", "BOOK", "MESG", "PERK", "RACE", "SCRL", "SHOU", "SPEL", "WEAP",
    };

    public static ExtractResult Extract(string pluginPath, IProgressSink? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginPath)) throw new ArgumentException("插件路径为空。", nameof(pluginPath));
        var fullPath = Path.GetFullPath(pluginPath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("找不到插件文件。", fullPath);
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext is not (".esp" or ".esm" or ".esl"))
            throw new InvalidDataException("仅支持 .esp / .esm / .esl 插件文件。");

        byte[] data;
        try
        {
            data = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("无法读取插件文件：" + ex.Message, ex);
        }

        if (data.Length < 24) throw new InvalidDataException("文件过短，不是有效的 TES4 插件。");
        if (Encoding.ASCII.GetString(data, 0, 4) != "TES4")
            throw new InvalidDataException("缺少 TES4 文件头，这不是 Skyrim 的 ESP/ESM/ESL 插件。");

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (headerSize > (uint)(data.Length - 24)) throw new InvalidDataException("TES4 文件头长度超出文件范围，插件可能已损坏。");
        var headerFlags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));

        var info = new PluginInfo
        {
            FilePath = fullPath,
            FileName = Path.GetFileName(fullPath),
            Stem = Path.GetFileNameWithoutExtension(fullPath),
            IsEsm = (headerFlags & FlagMaster) != 0 || ext == ".esm",
            IsLight = (headerFlags & FlagLight) != 0 || ext == ".esl",
            IsLocalized = (headerFlags & FlagLocalized) != 0,
            HeaderFlags = headerFlags,
            FileSize = data.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(data)),
        };

        // Parse TES4 subrecords (MAST / DATA / CNAM / SNAM / HEDR).
        float hedrVersion = 0;
        string? author = null;
        string? description = null;
        var headerSubrecords = ParseSubrecords(data.AsSpan(24, (int)headerSize).ToArray());
        foreach (var sr in headerSubrecords)
        {
            switch (sr.Type)
            {
                case "MAST":
                    info.Masters.Add(DecodeEmbedded(sr.Data).TrimEnd('\0'));
                    break;
                case "HEDR" when sr.Data.Length >= 4:
                    hedrVersion = BinaryPrimitives.ReadSingleLittleEndian(sr.Data.AsSpan(0, 4));
                    break;
                case "CNAM":
                    author = DecodeEmbedded(sr.Data);
                    break;
                case "SNAM":
                    description = DecodeEmbedded(sr.Data);
                    break;
            }
        }
        info.HeaderVersion = hedrVersion;
        info.Author = string.IsNullOrWhiteSpace(author) ? null : author;
        info.Description = string.IsNullOrWhiteSpace(description) ? null : description;

        var result = new ExtractResult { Plugin = info };
        var tables = info.IsLocalized ? PluginStringTables.Discover(fullPath, result.Warnings) : null;
        if (info.IsLocalized && tables is { HasAny: false })
        {
            result.Warnings.Add("插件标记为本地化（Localized），但未找到 Strings/<插件名>_english.strings / .dlstrings / .ilstrings，所有本地化字符串均已跳过。");
        }

        var ctx = new ExtractContext(result, info, tables);
        progress?.Report($"正在解析 {info.FileName} …", 0);

        long pos = 24 + headerSize;
        var groups = 0;
        while (pos + 4 <= data.Length)
        {
            ct.ThrowIfCancellationRequested();
            var sig = Encoding.ASCII.GetString(data, (int)pos, 4);
            if (sig == "GRUP")
            {
                ParseGroup(data, pos, data.Length, 0, ctx, ct);
                groups++;
                var gsize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos + 4, 4));
                if (gsize < 24) throw new InvalidDataException($"偏移 0x{pos:X} 处的 GRUP 大小无效。");
                pos += gsize;
            }
            else
            {
                // Tolerate stray top-level records (some tools emit them), though TES4 files normally wrap records in groups.
                var recSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos + 4, 4));
                ParseRecord(data, pos, pos + 24 + recSize, ctx);
                pos += 24 + recSize;
            }
        }

        info.RecordCount = ctx.RecordsScanned;
        info.GroupCount = groups;
        result.RecordsScanned = ctx.RecordsScanned;
        progress?.Report($"提取完成：扫描 {ctx.RecordsScanned} 条记录，得到 {result.Items.Count} 个 DSD 文本字段。", 1);
        return result;
    }

    private static void ParseGroup(byte[] data, long groupStart, long limit, int depth, ExtractContext ctx, CancellationToken ct)
    {
        if (depth > 32) throw new InvalidDataException("GRUP 嵌套层级异常，插件可能已损坏。");
        if (groupStart + 24 > limit) throw new InvalidDataException($"偏移 0x{groupStart:X} 处的 GRUP 不完整。");
        var size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)groupStart + 4, 4));
        if (size < 24) throw new InvalidDataException($"偏移 0x{groupStart:X} 处的 GRUP 大小无效（{size}）。");
        var groupEnd = groupStart + size;
        if (groupEnd > limit) throw new InvalidDataException($"偏移 0x{groupStart:X} 处的 GRUP 超出文件范围，插件可能已损坏。");

        var pos = groupStart + 24;
        while (pos + 4 <= groupEnd)
        {
            ct.ThrowIfCancellationRequested();
            var sig = Encoding.ASCII.GetString(data, (int)pos, 4);
            if (sig == "GRUP")
            {
                ParseGroup(data, pos, groupEnd, depth + 1, ctx, ct);
                var childSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos + 4, 4));
                if (childSize < 24) throw new InvalidDataException($"偏移 0x{pos:X} 处的 GRUP 大小无效。");
                pos += childSize;
            }
            else
            {
                if (pos + 24 > groupEnd) throw new InvalidDataException($"偏移 0x{pos:X} 处的记录头不完整。");
                var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos + 4, 4));
                var recordEnd = pos + 24L + dataSize;
                if (recordEnd > groupEnd) throw new InvalidDataException($"记录 {sig}（偏移 0x{pos:X}）数据超出 GRUP 范围，插件可能已损坏。");
                ParseRecord(data, pos, recordEnd, ctx);
                pos = recordEnd;
            }
        }
    }

    private static void ParseRecord(byte[] data, long recordStart, long recordEnd, ExtractContext ctx)
    {
        if (recordStart + 24 > recordEnd) return;
        var recType = Encoding.ASCII.GetString(data, (int)recordStart, 4);
        var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)recordStart + 4, 4));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)recordStart + 8, 4));
        var formId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)recordStart + 12, 4));
        var payloadStart = recordStart + 24;
        if (payloadStart + dataSize > recordEnd) return;

        ctx.RecordsScanned++;
        if ((flags & FlagDeleted) != 0) return;
        if (recType == "TES4") return;

        byte[] payload;
        try
        {
            if ((flags & FlagCompressed) != 0)
            {
                if (dataSize < 4) throw new InvalidDataException("压缩记录缺少解压长度。");
                var originalSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)payloadStart, 4));
                if (originalSize > 256u * 1024 * 1024) throw new InvalidDataException("压缩记录声明的解压体积异常。");
                using var input = new MemoryStream(data, (int)payloadStart + 4, (int)dataSize - 4, writable: false);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream((int)Math.Min(originalSize, 16u * 1024 * 1024));
                zlib.CopyTo(output);
                payload = output.ToArray();
                if (payload.Length != originalSize) throw new InvalidDataException($"压缩记录解压长度不符（{payload.Length} != {originalSize}）。");
            }
            else
            {
                payload = data.AsSpan((int)payloadStart, (int)dataSize).ToArray();
            }
        }
        catch (InvalidDataException ex)
        {
            ctx.Warnings.Add($"跳过损坏的压缩记录 {recType} / 0x{formId:X8}：{ex.Message}");
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ctx.Warnings.Add($"跳过无法解压的记录 {recType} / 0x{formId:X8}：{ex.Message}");
            return;
        }

        if (!TryResolveOwner(formId, ctx.Plugin, out var owner, out var localId, out var ownerWarning))
        {
            if (ownerWarning != null) ctx.AddRecordWarning(ownerWarning);
            return;
        }

        List<Subrecord> subs;
        try
        {
            subs = ParseSubrecords(payload);
        }
        catch (InvalidDataException ex)
        {
            ctx.Warnings.Add($"跳过损坏的记录 {recType} / {TextUtil.ToHex(localId)}|{owner}：{ex.Message}");
            return;
        }

        ctx.CurrentRecordType = recType;
        ctx.CurrentOwner = owner;
        ctx.CurrentLocalId = localId;
        ctx.CurrentFormId = $"0x{localId.ToString("X6", CultureInfo.InvariantCulture)}|{owner}";
        ctx.CurrentEditorId = null;
        foreach (var sr in subs)
        {
            if (sr.Type == "EDID")
            {
                var edid = DecodeEmbedded(sr.Data);
                if (!string.IsNullOrEmpty(edid))
                {
                    ctx.CurrentEditorId = edid;
                    break;
                }
            }
        }

        try
        {
            ExtractFields(ctx, subs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ctx.Warnings.Add($"记录 {recType} / {ctx.CurrentFormId} 的字段解析失败，已跳过：{ex.Message}");
        }
    }

    private static bool TryResolveOwner(uint formId, PluginInfo plugin, out string owner, out uint localId, out string? warning)
    {
        owner = plugin.FileName;
        localId = 0;
        warning = null;
        var index = (byte)(formId >> 24);
        if (index == 0xFE)
        {
            // FE FormIDs are addressed by load-order dependent ESL indices. A single plugin file alone
            // cannot tell which light master it overrides, so such overrides are skipped with a warning.
            warning = $"跳过一条 ESL 主记录覆盖（FormID 0x{formId:X8}）：归属光插件依赖加载顺序，无法仅凭插件文件确定。";
            return false;
        }

        if (index < plugin.Masters.Count)
        {
            owner = plugin.Masters[index];
            localId = formId & 0x00FFFFFFu;
        }
        else
        {
            owner = plugin.FileName;
            localId = plugin.IsLight ? formId & 0x00000FFFu : formId & 0x00FFFFFFu;
            if (index > plugin.Masters.Count) warning = $"记录 0x{formId:X8} 的主索引 {index} 超出主文件列表，已按本插件记录处理。";
        }

        if (localId == 0)
        {
            warning ??= $"跳过 FormID 为 0x{formId:X8} 的无效记录。";
            return false;
        }
        return true;
    }

    internal static List<Subrecord> ParseSubrecords(byte[] payload)
    {
        var list = new List<Subrecord>();
        var pos = 0;
        while (pos + 6 <= payload.Length)
        {
            var type = Encoding.ASCII.GetString(payload, pos, 4);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(pos + 4, 2));
            if (type == "XXXX")
            {
                if (size != 4) throw new InvalidDataException("XXXX 子记录长度不是 4。");
                if (pos + 16 > payload.Length) throw new InvalidDataException("XXXX 子记录之后数据不完整。");
                var bigSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(pos + 6, 4));
                var realType = Encoding.ASCII.GetString(payload, pos + 10, 4);
                var dataStart = pos + 16;
                if (bigSize > int.MaxValue || dataStart + (long)bigSize > payload.Length)
                    throw new InvalidDataException($"XXXX 声明的子记录长度 {bigSize} 超出记录范围。");
                list.Add(new Subrecord(realType, payload.AsSpan(dataStart, (int)bigSize).ToArray()));
                pos = dataStart + (int)bigSize;
            }
            else
            {
                var dataStart = pos + 6;
                if (dataStart + size > payload.Length) throw new InvalidDataException($"子记录 {type} 的数据超出记录范围。");
                list.Add(new Subrecord(type, payload.AsSpan(dataStart, size).ToArray()));
                pos = dataStart + size;
            }
        }
        if (pos != payload.Length)
            throw new InvalidDataException($"记录末尾存在 {payload.Length - pos} 字节无法解析的残余数据。");
        return list;
    }

    internal static string DecodeEmbedded(byte[] data)
    {
        if (data.Length == 0) return string.Empty;
        var end = Array.IndexOf(data, (byte)0);
        if (end < 0) end = data.Length;
        if (end == 0) return string.Empty;
        ReadOnlySpan<byte> bytes = data.AsSpan(0, end);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Older or non-UTF-8 plugins occasionally contain Windows-1252 text.
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static void ExtractFields(ExtractContext ctx, List<Subrecord> subs)
    {
        var rec = ctx.CurrentRecordType;
        var firstFull = true;
        var firstDesc = true;

        if (rec == "GMST")
        {
            // String game settings use the conventional "s" EditorID prefix and store a zstring in DATA.
            if (!string.IsNullOrEmpty(ctx.CurrentEditorId) && ctx.CurrentEditorId![0] is 's' or 'S')
            {
                var data = subs.Where(s => s.Type == "DATA").Select(s => (byte[]?)s.Data).FirstOrDefault();
                if (data != null) ctx.AddLocalizedOrEmbedded("DATA", data, localized: ctx.Plugin.IsLocalized, index: null, allowEmpty: false);
            }
            return;
        }

        var allowFull = FullNameRecords.Contains(rec) || rec == "REFR" || rec == "DIAL";
        var allowDesc = rec == "LSCR" || DescRecords.Contains(rec);

        foreach (var sr in subs)
        {
            if (sr.Type == "FULL" && allowFull && firstFull)
            {
                if (ctx.AddLocalizedOrEmbedded("FULL", sr.Data, ctx.Plugin.IsLocalized, null, false)) firstFull = false;
            }
            else if (sr.Type == "DESC" && allowDesc && firstDesc)
            {
                if (ctx.AddLocalizedOrEmbedded("DESC", sr.Data, ctx.Plugin.IsLocalized, null, false)) firstDesc = false;
            }
        }

        switch (rec)
        {
            case "ACTI":
            case "FLOR":
                AddFirst(ctx, subs, "RNAM", localized: ctx.Plugin.IsLocalized);
                break;
            case "BOOK":
                AddFirst(ctx, subs, "CNAM", localized: ctx.Plugin.IsLocalized);
                break;
            case "MGEF":
                AddFirst(ctx, subs, "DNAM", localized: ctx.Plugin.IsLocalized);
                break;
            case "NPC_":
                AddFirst(ctx, subs, "SHRT", localized: ctx.Plugin.IsLocalized);
                break;
            case "WOOP":
                AddFirst(ctx, subs, "TNAM", localized: ctx.Plugin.IsLocalized);
                break;
            case "REGN":
                ExtractRegion(ctx, subs);
                break;
            case "INFO":
                ExtractInfo(ctx, subs);
                break;
            case "MESG":
                ExtractMessage(ctx, subs);
                break;
            case "PERK":
                ExtractPerk(ctx, subs);
                break;
            case "QUST":
                ExtractQuest(ctx, subs);
                break;
        }
    }

    private static void AddFirst(ExtractContext ctx, List<Subrecord> subs, string field, bool localized)
    {
        foreach (var sr in subs)
        {
            if (sr.Type == field)
            {
                if (ctx.AddLocalizedOrEmbedded(field, sr.Data, localized, null, false)) return;
            }
        }
    }

    private static void ExtractRegion(ExtractContext ctx, List<Subrecord> subs)
    {
        var names = new List<string>();
        foreach (var sr in subs)
        {
            if (sr.Type != "RDMP") continue;
            var text = ctx.DecodeField("RDMP", sr.Data, ctx.Plugin.IsLocalized);
            if (!string.IsNullOrEmpty(text)) names.Add(text!);
        }
        if (names.Count == 0) return;
        ctx.AddRaw("REGN", "RDMP", names[0], null);
        if (names.Count > 1)
        {
            ctx.AddRecordWarning($"REGN {ctx.CurrentFormId} 含 {names.Count} 个地图名称（RDMP）；DSD 的 REGN RDMP 会同时替换该区域所有地图名称且只接受一个覆盖值，已采用第一个，其余 {names.Count - 1} 个未导出。");
        }
    }

    private static void ExtractInfo(ExtractContext ctx, List<Subrecord> subs)
    {
        int? responseNumber = null;
        var rnamAdded = false;
        foreach (var sr in subs)
        {
            if (sr.Type == "TRDT")
            {
                if (sr.Data.Length >= 13) responseNumber = sr.Data[12];
                else ctx.AddRecordWarning($"INFO {ctx.CurrentFormId} 的 TRDT 子记录过短，后续 NAM1 无法确定 response number。");
            }
            else if (sr.Type == "NAM1")
            {
                if (responseNumber.HasValue)
                {
                    ctx.AddLocalizedOrEmbedded("NAM1", sr.Data, ctx.Plugin.IsLocalized, responseNumber.Value, false);
                }
            }
            else if (sr.Type == "RNAM" && !rnamAdded)
            {
                // RNAM may appear before or after the response blocks; never stop scanning responses because of it.
                if (ctx.AddLocalizedOrEmbedded("RNAM", sr.Data, ctx.Plugin.IsLocalized, null, false)) rnamAdded = true;
            }
        }
    }

    private static void ExtractMessage(ExtractContext ctx, List<Subrecord> subs)
    {
        var index = 0;
        foreach (var sr in subs)
        {
            if (sr.Type != "ITXT") continue;
            ctx.AddLocalizedOrEmbedded("ITXT", sr.Data, ctx.Plugin.IsLocalized, index, false);
            index++;
        }
    }

    private static void ExtractPerk(ExtractContext ctx, List<Subrecord> subs)
    {
        byte? perkType = null;
        var epfdTexts = new List<string>();
        for (var i = 0; i < subs.Count; i++)
        {
            var sr = subs[i];
            if (sr.Type == "EPFT")
            {
                perkType = sr.Data.Length >= 1 ? sr.Data[0] : null;
            }
            else if (sr.Type == "EPF2" && perkType == 4)
            {
                var text = ctx.DecodeField("EPF2", sr.Data, ctx.Plugin.IsLocalized);
                if (i + 1 >= subs.Count || subs[i + 1].Type != "EPF3" || subs[i + 1].Data.Length < 4)
                {
                    ctx.AddRecordWarning($"PERK {ctx.CurrentFormId} 的 EPF2 缺少 EPF3 片段索引，已跳过。");
                    continue;
                }
                var fragmentIndex = BinaryPrimitives.ReadUInt16LittleEndian(subs[i + 1].Data.AsSpan(2, 2));
                if (!string.IsNullOrEmpty(text)) ctx.AddRaw("PERK", "EPF2", text!, fragmentIndex);
            }
            else if (sr.Type == "EPFD" && perkType == 7)
            {
                var text = ctx.DecodeField("EPFD", sr.Data, ctx.Plugin.IsLocalized);
                epfdTexts.Add(text ?? string.Empty);
            }
        }

        // DSD iterates entry points in reverse and counts only EPFD entries, so index 0 is the last
        // text entry in the record. Reverse the forward record order to match DSD's lookup table.
        for (var i = 0; i < epfdTexts.Count; i++)
        {
            if (string.IsNullOrEmpty(epfdTexts[i])) continue;
            ctx.AddRaw("PERK", "EPFD", epfdTexts[i], epfdTexts.Count - 1 - i);
        }
    }

    private static void ExtractQuest(ExtractContext ctx, List<Subrecord> subs)
    {
        int? stageIndex = null;
        var logOrdinal = 0;
        int? objectiveIndex = null;

        foreach (var sr in subs)
        {
            switch (sr.Type)
            {
                case "INDX" when sr.Data.Length >= 2:
                    // A new quest stage section begins. Log entries following it belong to this INDX.
                    stageIndex = BinaryPrimitives.ReadUInt16LittleEndian(sr.Data.AsSpan(0, 2));
                    logOrdinal = 0;
                    objectiveIndex = null;
                    break;
                case "CNAM" when stageIndex.HasValue:
                {
                    var text = ctx.DecodeField("CNAM", sr.Data, ctx.Plugin.IsLocalized);
                    var index = stageIndex.Value + logOrdinal;
                    logOrdinal++;
                    if (!string.IsNullOrEmpty(text)) ctx.AddRaw("QUST", "CNAM", text!, index);
                    break;
                }
                case "QOBJ" when sr.Data.Length >= 2:
                    objectiveIndex = BinaryPrimitives.ReadInt16LittleEndian(sr.Data.AsSpan(0, 2));
                    if (objectiveIndex < 0)
                    {
                        ctx.AddRecordWarning($"QUST {ctx.CurrentFormId} 含有负数的任务目标索引（QOBJ={objectiveIndex}），DSD 不支持负索引，已跳过该目标。");
                        objectiveIndex = null;
                    }
                    break;
                case "NNAM" when objectiveIndex.HasValue:
                {
                    var text = ctx.DecodeField("NNAM", sr.Data, ctx.Plugin.IsLocalized);
                    if (!string.IsNullOrEmpty(text)) ctx.AddRaw("QUST", "NNAM", text!, objectiveIndex.Value);
                    objectiveIndex = null;
                    break;
                }
            }
        }
    }

    private sealed class ExtractContext
    {
        private readonly ExtractResult _result;
        private readonly PluginInfo _plugin;
        private readonly PluginStringTables? _tables;
        private readonly HashSet<string> _recordWarnings = new(StringComparer.Ordinal);
        private int _order;

        public ExtractContext(ExtractResult result, PluginInfo plugin, PluginStringTables? tables)
        {
            _result = result;
            _plugin = plugin;
            _tables = tables;
        }

        public ExtractResult Result => _result;
        public PluginInfo Plugin => _plugin;
        public List<string> Warnings => _result.Warnings;
        public int RecordsScanned { get; set; }
        public string CurrentRecordType { get; set; } = string.Empty;
        public string CurrentOwner { get; set; } = string.Empty;
        public uint CurrentLocalId { get; set; }
        public string CurrentFormId { get; set; } = string.Empty;
        public string? CurrentEditorId { get; set; }

        public void AddRecordWarning(string message)
        {
            if (_recordWarnings.Add(message)) Warnings.Add(message);
        }

        public string? DecodeField(string field, byte[] data, bool localized)
        {
            if (localized)
            {
                if (data.Length < 4)
                {
                    FieldsSkippedEmpty++;
                    return null;
                }
                var id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
                var value = _tables?.Lookup(id, field);
                if (value == null)
                {
                    FieldsSkippedEmpty++;
                    return null;
                }
                return value;
            }
            return DecodeEmbedded(data);
        }

        private int FieldsSkippedEmpty;

        public bool AddLocalizedOrEmbedded(string field, byte[] data, bool localized, int? index, bool allowEmpty)
        {
            var text = DecodeField(field, data, localized);
            if (text == null) return false;
            if (text.Length == 0 && !allowEmpty)
            {
                FieldsSkippedEmpty++;
                return false;
            }
            AddRaw(CurrentRecordType, field, text, index);
            return true;
        }

        public void AddRaw(string recordType, string field, string text, int? index)
        {
            if (string.IsNullOrEmpty(text)) return;
            var typeKey = $"{recordType} {field}";
            if (!DsdSchema.IsSupported(typeKey)) return;
            var item = new TranslationItem
            {
                Id = _result.Items.Count,
                FormId = CurrentFormId,
                OwnerPlugin = CurrentOwner,
                LocalFormId = CurrentLocalId,
                RecordType = recordType,
                FieldType = field,
                TypeKey = typeKey,
                EditorId = CurrentEditorId,
                Index = DsdSchema.RequiresIndex(typeKey) ? index : null,
                Original = text,
                RecordOrder = _order++,
            };
            _result.Items.Add(item);
        }
    }

    internal readonly record struct Subrecord(string Type, byte[] Data);
}

/// <summary>Loads loose Skyrim string tables (.STRINGS/.DLSTRINGS/.ILSTRINGS) next to a localized plugin.</summary>
internal sealed class PluginStringTables
{
    private readonly Dictionary<uint, string> _strings = new();
    private readonly Dictionary<uint, string> _dlstrings = new();
    private readonly Dictionary<uint, string> _ilstrings = new();
    public bool HasAny { get; private set; }
    public List<string> LoadedFiles { get; } = new();

    public static PluginStringTables Discover(string pluginPath, List<string> warnings)
    {
        var tables = new PluginStringTables();
        var dir = Path.GetDirectoryName(pluginPath)!;
        var stem = Path.GetFileNameWithoutExtension(pluginPath);
        foreach (var suffix in new[] { ".strings", ".dlstrings", ".ilstrings" })
        {
            var path = FindTable(dir, stem, suffix);
            if (path == null) continue;
            try
            {
                tables.Load(path, suffix);
                tables.LoadedFiles.Add(Path.GetFileName(path));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                warnings.Add($"字符串表 {Path.GetFileName(path)} 读取失败：{ex.Message}");
            }
        }
        return tables;
    }

    private static string? FindTable(string pluginDir, string stem, string suffix)
    {
        var candidates = new List<string>();
        foreach (var folder in new[] { pluginDir, Path.Combine(pluginDir, "Strings") })
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder); }
            catch { continue; }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(file);
                }
            }
        }
        if (candidates.Count == 0) return null;
        // Prefer English, then Chinese, then any other language table.
        return candidates.OrderBy(p => LanguageRank(Path.GetFileName(p), stem, suffix)).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).First();
    }

    private static int LanguageRank(string name, string stem, string suffix)
    {
        var lang = name[(stem.Length + 1)..^suffix.Length];
        if (lang.Equals("english", StringComparison.OrdinalIgnoreCase)) return 0;
        if (lang.Equals("chinese", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private void Load(string path, string suffix)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 8) throw new InvalidDataException("文件过短。");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        if (count > (uint)((data.Length - 4) / 8)) throw new InvalidDataException("字符串表目录项数量异常。");
        var target = suffix == ".strings" ? _strings : suffix == ".dlstrings" ? _dlstrings : _ilstrings;
        // Layout: uint32 count, count × (uint32 id, uint32 offset), then data. Offsets are relative to dataStart.
        var dataStart = 4 + count * 8;
        for (var i = 0u; i < count; i++)
        {
            var entry = 4 + (int)i * 8;
            var id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry, 4));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry + 4, 4));
            var pos = dataStart + (long)offset;
            string text;
            if (suffix == ".strings")
            {
                if (pos >= data.Length) continue;
                var end = Array.IndexOf(data, (byte)0, (int)pos);
                if (end < 0) end = data.Length;
                text = Encoding.UTF8.GetString(data, (int)pos, end - (int)pos);
            }
            else
            {
                if (pos + 4 > data.Length) continue;
                var len = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos, 4));
                if (pos + 4 + len > data.Length) continue;
                text = Encoding.UTF8.GetString(data, (int)pos + 4, (int)len);
            }
            target[id] = text;
        }
        HasAny = true;
    }

    public string? Lookup(uint id, string field)
    {
        // Long fields conventionally live in .DLSTRINGS / .ILSTRINGS; try the expected table first.
        Dictionary<uint, string>[] order = field switch
        {
            "DESC" or "CNAM" or "DNAM" or "EPF2" or "EPFD" or "ITXT" or "RDMP" or "TNAM" => new[] { _dlstrings, _strings, _ilstrings },
            "NAM1" or "RNAM" => new[] { _ilstrings, _dlstrings, _strings },
            _ => new[] { _strings, _dlstrings, _ilstrings },
        };
        foreach (var table in order)
        {
            if (table.TryGetValue(id, out var value)) return value;
        }
        return null;
    }
}
