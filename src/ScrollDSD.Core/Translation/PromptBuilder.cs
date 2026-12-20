using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Plugin;
using ScrollDSD.Core.Termbase;

namespace ScrollDSD.Core.Translation;

public sealed class TranslationRequestItem
{
    [JsonPropertyName("id")] public int Id { get; init; }
    [JsonPropertyName("type")] public string Type { get; init; } = string.Empty;
    [JsonPropertyName("editor_id")] public string? EditorId { get; init; }
    [JsonPropertyName("text")] public string Text { get; init; } = string.Empty;
    /// <summary>Optional per-item role hint so the model knows what this text is in the UI (page title, help paragraph, option label…).</summary>
    [JsonPropertyName("hint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Hint { get; init; }
}

/// <summary>Builds the system/user prompts sent to the local LLM.</summary>
public static class PromptBuilder
{
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static string BuildSystemPrompt(LlmOptions options)
    {
        // Keep the system prompt short and context-oriented: the model needs to understand what each text is
        // (mod background, field type, terminology) more than it needs a long list of rigid rules. Only the
        // requirements the program actually parses/validates are spelled out.
        var sb = new StringBuilder();
        sb.AppendLine("你是《上古卷轴 V：天际》Mod 本地化译者，请把用户给出的文本翻译成自然、准确的简体中文。");
        sb.AppendLine();
        sb.AppendLine("翻译前请先看用户消息中的当前插件、Mod 背景、字段类型提示与术语参考，理解每段文字是什么（例如 NPC 对话、书籍、物品/法术名称、任务提示或 MCM 菜单项）以及它出现的语境，再选择贴合场景、人物身份与原作风格的中文表达。");
        sb.AppendLine();
        sb.AppendLine("程序解析所需的输出格式：");
        sb.AppendLine("- 只输出一个 JSON 对象，不要输出解释或 Markdown 代码块：{\"translations\":[{\"id\":整数,\"translation\":\"简体中文译文\"}],\"terms\":[{\"source\":\"原文专有名词\",\"target\":\"本批采用的简体中文译名\"}]}。terms 可省略；如需记录本批新出现的专有名词/名称译名，便于后续保持一致，可列入 terms，没有就返回 []。");
        sb.AppendLine("- 为输入中的每个 id 返回且仅返回一条译文，保持 id 不变。");
        sb.AppendLine("- 保留原文中的标签、变量、占位符（如 <font>、<Alias=...>、<mag>、%s、%d、{0}、$VAR、\\n 等）以及原有的换行与段落结构，只翻译文字本身。");
        sb.AppendLine("- 原文中的 \\n 在 MCM/界面文本中是字面字符（反斜杠加 n），需要原样保留；{}、{}{} 等也是占位符，MCM 译文保持单行。");
        sb.AppendLine("- 只使用简体中文，不要使用繁体字或日文假名；原文是日文（即使含汉字）或其他语言时翻译为简体中文；纯数字或纯符号保持原样。");
        sb.AppendLine("- 【术语参考】和【已确定译名】用于保持专有名词一致，请优先采用；如与当前语境明显不符，可以按更自然的方式翻译。");
        if (!string.IsNullOrWhiteSpace(options.ExtraSystemPrompt))
        {
            sb.AppendLine();
            sb.AppendLine("【额外风格要求】");
            sb.AppendLine(options.ExtraSystemPrompt.Trim());
        }
        return sb.ToString().Replace("\r\n", "\n");
    }

    public static string BuildUserPrompt(IReadOnlyList<TranslationRequestItem> items, IReadOnlyList<GlossaryMatch> glossary, string? modContext = null,
        IReadOnlyList<GlossaryMatch>? memoryTerms = null, string? pluginName = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("请结合下面的语境，把待翻译文本翻译成简体中文，并按 JSON 格式返回。");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(pluginName))
        {
            sb.AppendLine($"【当前插件】{pluginName.Trim()}");
            sb.AppendLine();
        }
        var context = ModContextLoader.CleanContextText(modContext, ModContextLimits.MaxChars);
        if (context.Length > 0)
        {
            sb.AppendLine("【Mod 背景（帮助理解语境，不要翻译或复述）】");
            sb.AppendLine(context);
            sb.AppendLine();
        }
        sb.AppendLine("【字段类型提示】");
        var types = items.Select(i => i.Type).Distinct(StringComparer.Ordinal).ToList();
        foreach (var type in types)
        {
            sb.AppendLine($"- {type}：{DescribeFieldType(type)}");
        }
        sb.AppendLine();
        if (glossary.Count > 0)
        {
            sb.AppendLine("【术语参考（优先保持一致）】");
            foreach (var g in glossary.Take(32))
            {
                sb.AppendLine($"- {g.Source} => {g.Target}");
            }
            sb.AppendLine();
        }
        if (memoryTerms != null && memoryTerms.Count > 0)
        {
            sb.AppendLine("【已确定译名（前文已采用，尽量保持一致）】");
            foreach (var g in memoryTerms.Take(TranslationMemoryService.MaxRelevantTerms))
            {
                sb.AppendLine($"- {g.Source} => {g.Target}");
            }
            sb.AppendLine();
        }
        sb.AppendLine("【待翻译文本】");
        sb.AppendLine(JsonSerializer.Serialize(items, JsonOut));
        return sb.ToString().Replace("\r\n", "\n");
    }

    /// <summary>Per-item context hint. MCM keys carry the menu role in their suffix (Page_Text, Header_Text, Help, OptionText…).</summary>
    public static string? DescribeItemHint(string typeKey, string? editorId, bool isMcm)
    {
        if (!isMcm && !typeKey.StartsWith("MCM", StringComparison.Ordinal)) return null;
        var key = (editorId ?? string.Empty).Trim();
        if (key.EndsWith("_Key_help", StringComparison.OrdinalIgnoreCase))
            return "MCM 按键绑定说明（完整句子，解释该热键用途）";
        if (key.Contains("Help", StringComparison.OrdinalIgnoreCase))
            return "MCM 悬停帮助说明（完整自然句，解释机制；请与页面标题、选项短标签中的术语保持一致）";
        if (key.EndsWith("_ValueText", StringComparison.OrdinalIgnoreCase))
            return "MCM 当前状态/数值显示（短文本，保留颜色等标签）";
        if (key.EndsWith("_InfoText", StringComparison.OrdinalIgnoreCase))
            return "MCM 状态补充说明（完整句子）";
        if (key.EndsWith("_Key_text", StringComparison.OrdinalIgnoreCase))
            return "MCM 按键绑定名称（短标签）";
        if (key.EndsWith("_Page_Text", StringComparison.OrdinalIgnoreCase) || key.Contains("_Page", StringComparison.OrdinalIgnoreCase))
            return "MCM 页面标题（2–8 字短名词，例如 Timed Block）";
        if (key.EndsWith("_Header_Text", StringComparison.OrdinalIgnoreCase) || key.Contains("Header", StringComparison.OrdinalIgnoreCase))
            return "MCM 设置分组标题（短名词）";
        if (key.EndsWith("_OptionText", StringComparison.OrdinalIgnoreCase))
            return "MCM 补丁/兼容功能名称（多为专有名词或 Mod 名，尽量保留英文原名或统一译名）";
        if (key.EndsWith("_Text", StringComparison.OrdinalIgnoreCase))
            return "MCM 选项/开关短标签（Mod 名、缩写与系统名如 TrueHUD/CGO/DMCO 等尽量保留英文原名）";
        return "MCM 菜单/界面文本（结合键名理解它在菜单中的角色）";
    }

    public static string DescribeFieldType(string type)
    {
        if (type.StartsWith("MCM ", StringComparison.Ordinal)) return "SkyUI MCM / Interface 菜单与界面文本：结合每条 item 的 hint 字段理解它在菜单中的角色（页面标题/分组标题/选项短标签/帮助说明/状态值等），简洁自然；\\n 是字面字符需原样保留，保持 {} 占位符与标点，单行输出";
        if (type.StartsWith("INFO NAM1", StringComparison.Ordinal)) return "NPC 对话台词/字幕，口语化，贴合语境";
        if (type.StartsWith("INFO RNAM", StringComparison.Ordinal)) return "对话选项提示/简短标题";
        if (type.StartsWith("DIAL FULL", StringComparison.Ordinal)) return "对话主题名称";
        if (type.StartsWith("NPC_ FULL", StringComparison.Ordinal) || type.StartsWith("NPC_ SHRT", StringComparison.Ordinal)) return "人物姓名/短名，使用通行译名";
        if (type.StartsWith("REFR FULL", StringComparison.Ordinal)) return "地图标记/地点名称";
        if (type.StartsWith("BOOK DESC", StringComparison.Ordinal)) return "书籍、信件或笔记正文，保持文学性与排版";
        if (type.StartsWith("BOOK CNAM", StringComparison.Ordinal)) return "书籍自定义标题";
        if (type.StartsWith("QUST CNAM", StringComparison.Ordinal)) return "任务日志文本，简洁连贯";
        if (type.StartsWith("QUST NNAM", StringComparison.Ordinal)) return "任务目标，简练明确";
        if (type.StartsWith("MESG ", StringComparison.Ordinal)) return "游戏消息/提示文本";
        if (type.StartsWith("GMST DATA", StringComparison.Ordinal)) return "游戏设置/界面文本";
        if (type.StartsWith("REGN RDMP", StringComparison.Ordinal)) return "区域地图名称";
        if (type.StartsWith("WOOP TNAM", StringComparison.Ordinal)) return "龙吼之声的翻译";
        if (type.StartsWith("PERK ", StringComparison.Ordinal)) return "Perk 名称、说明或选项";
        if (type.StartsWith("MGEF ", StringComparison.Ordinal)) return "魔法效果名称或描述";
        if (type.StartsWith("LSCR DESC", StringComparison.Ordinal)) return "载入画面说明";
        if (type.EndsWith(" FULL", StringComparison.Ordinal)) return "物品/地点/效果名称";
        if (type.EndsWith(" DESC", StringComparison.Ordinal)) return "描述文本";
        if (type.EndsWith(" RNAM", StringComparison.Ordinal)) return "交互提示";
        return "游戏内文本";
    }
}
