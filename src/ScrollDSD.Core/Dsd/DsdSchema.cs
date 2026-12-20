using System.Text.RegularExpressions;

namespace ScrollDSD.Core.Dsd;

/// <summary>Authoritative list of JSON "type" values parsed by Dynamic String Distributor 1.5 (Manager.cpp / Shared.cpp).</summary>
public static class DsdSchema
{
    public const string DefaultIni =
        "[General]\n; if true: also reload NPC_ FULL or NPC_ SHRT for the player reference which might overwrite the name given by the user.\nbEnablePlayerRef = false\n; Update interval of reference translation reload.\nfUpdateInterval = 5.0\n\n[Debug]\n; Adds more logging during file parsing and logs subtitles (INFO NAM1)\nbEnableDebugLog = false\n; Adds the FormID and plugin as a prefix to all replacement strings in the game.\nbEnableDebugInfo = false\n";

    private static readonly string[] IndexRequiredTypes =
    {
        "QUST CNAM", "QUST NNAM", "INFO NAM1", "MESG ITXT", "PERK EPF2", "PERK EPFD",
    };

    private static readonly string[] AllTypes =
    {
        // Full names (kFullName / kReference / kRuntime1)
        "ACTI FULL", "ALCH FULL", "AMMO FULL", "APPA FULL", "ARMO FULL", "AVIF FULL", "BOOK FULL", "CELL FULL",
        "CONT FULL", "CLAS FULL", "DIAL FULL", "DOOR FULL", "ENCH FULL", "EXPL FULL", "FLOR FULL", "FURN FULL",
        "HAZD FULL", "INGR FULL", "KEYM FULL", "LCTN FULL", "LIGH FULL", "MESG FULL", "MGEF FULL", "MISC FULL",
        "PERK FULL", "PROJ FULL", "QUST FULL", "RACE FULL", "REFR FULL", "SCRL FULL", "SHOU FULL", "SLGM FULL",
        "SPEL FULL", "TACT FULL", "TREE FULL", "WATR FULL", "WEAP FULL", "WOOP FULL", "WRLD FULL", "NPC_ FULL",
        // Descriptions (kRuntime1 / kLoadScreenDescription)
        "AMMO DESC", "ARMO DESC", "AVIF DESC", "BOOK DESC", "LSCR DESC", "MESG DESC", "PERK DESC", "RACE DESC",
        "SCRL DESC", "SHOU DESC", "SPEL DESC", "WEAP DESC",
        // Special fields
        "ACTI RNAM", "FLOR RNAM", "BOOK CNAM", "GMST DATA", "INFO NAM1", "INFO RNAM", "MGEF DNAM", "NPC_ SHRT",
        "WOOP TNAM", "REGN RDMP", "MESG ITXT", "PERK EPF2", "PERK EPFD", "QUST CNAM", "QUST NNAM",
    };

    private static readonly HashSet<string> TypeSet = new(AllTypes, StringComparer.Ordinal);
    private static readonly HashSet<string> IndexSet = new(IndexRequiredTypes, StringComparer.Ordinal);

    public static readonly Regex FormIdRegex = new(
        @"^0[xX][0-9A-Fa-f]{6}\|(?!\.)[^|\\/:*?""<>]+\.(esp|esm|esl)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> SupportedTypes => AllTypes;
    public static IReadOnlySet<string> SupportedTypeSet => TypeSet;
    public static IReadOnlySet<string> IndexRequiredSet => IndexSet;
    public static bool IsSupported(string type) => TypeSet.Contains(type);
    public static bool RequiresIndex(string type) => IndexSet.Contains(type);

    public static string Describe(string type) => type switch
    {
        "GMST DATA" => "游戏设置文本（需要 editor_id）",
        "INFO NAM1" => "对话台词（按 TRDT response number 索引）",
        "INFO RNAM" => "对话提示 / 话题简短提示",
        "DIAL FULL" => "对话主题名称",
        "MESG ITXT" => "消息框按钮文本（列表索引从 0 开始）",
        "PERK EPF2" => "Perk 激活选项文本（EPF3 片段索引）",
        "PERK EPFD" => "Perk 说明文本（仅统计 EPFD 条目，倒序索引）",
        "QUST CNAM" => "任务日志文本（阶段索引 + 日志序号）",
        "QUST NNAM" => "任务目标文本（QOBJ 目标索引）",
        "REGN RDMP" => "区域地图名称（DSD 每个区域只接受一个覆盖值）",
        _ when type.EndsWith(" FULL", StringComparison.Ordinal) => type == "REFR FULL" ? "地图标记名称" : "记录全名 / 物品名称",
        _ when type.EndsWith(" DESC", StringComparison.Ordinal) => "记录描述 / 书籍正文",
        _ when type.EndsWith(" CNAM", StringComparison.Ordinal) => "书籍自定义名称",
        _ when type.EndsWith(" SHRT", StringComparison.Ordinal) => "NPC 短名称",
        _ when type.EndsWith(" RNAM", StringComparison.Ordinal) => "交互提示文本",
        _ when type.EndsWith(" DNAM", StringComparison.Ordinal) => "魔法效果描述",
        _ when type.EndsWith(" TNAM", StringComparison.Ordinal) => "龙吼之声翻译",
        _ => "DSD 支持的文本字段",
    };
}
