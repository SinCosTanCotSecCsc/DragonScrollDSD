using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ScrollDSD.Core.Models;

public enum TranslationSource
{
    Pending,
    Dictionary,
    Model,
    Manual,
    NoText,
}

public enum TranslationState
{
    Pending,
    Matched,
    Translating,
    Translated,
    Skipped,
    Warning,
    Error,
}

public sealed class GlossaryHit
{
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;

    [JsonIgnore]
    public string Display => $"{Source} → {Target}";
}

/// <summary>One DSD-targetable string extracted from a plugin, enriched through the translation pipeline.</summary>
public sealed class TranslationItem : INotifyPropertyChanged
{
    private string? _translation;
    private TranslationSource _source;
    private TranslationState _state = TranslationState.Pending;
    private string? _error;
    private List<string> _warnings = new();
    private string? _matchDetail;
    private List<GlossaryHit> _glossary = new();
    private string? _modelNote;
    private string? _translatorLabel;

    public int Id { get; set; }

    /// <summary>DSD form_id, e.g. "0x000800|MyMod.esp".</summary>
    public string FormId { get; set; } = string.Empty;
    public string OwnerPlugin { get; set; } = string.Empty;
    public uint LocalFormId { get; set; }
    public string RecordType { get; set; } = string.Empty;
    public string FieldType { get; set; } = string.Empty;
    public string TypeKey { get; set; } = string.Empty;
    public string? EditorId { get; set; }
    public int? Index { get; set; }
    public string Original { get; set; } = string.Empty;
    public int RecordOrder { get; set; }

    /// <summary>True when this item comes from an Interface/Translations MCM text file instead of a plugin record.</summary>
    public bool IsMcm { get; set; }
    /// <summary>Translation key (e.g. "$SU_PageMain") for MCM items.</summary>
    public string? McmKey { get; set; }
    /// <summary>Relative path of the source translation file, e.g. "Interface/Translations/MyMod_English.txt".</summary>
    public string? McmRelativePath { get; set; }
    /// <summary>Zero-based line index in the source translation file; used to write translations back in place.</summary>
    public int? McmLineIndex { get; set; }

    public string? Translation
    {
        get => _translation;
        set { if (_translation != value) { _translation = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayTranslation)); } }
    }

    public TranslationSource Source
    {
        get => _source;
        set { if (_source != value) { _source = value; OnPropertyChanged(); OnPropertyChanged(nameof(SourceLabel)); OnPropertyChanged(nameof(OriginDetail)); } }
    }

    public TranslationState State
    {
        get => _state;
        set { if (_state != value) { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(StateLabel)); OnPropertyChanged(nameof(HasIssue)); } }
    }

    public string? Error
    {
        get => _error;
        set { if (_error != value) { _error = value; OnPropertyChanged(); OnPropertyChanged(nameof(StateLabel)); OnPropertyChanged(nameof(HasIssue)); OnPropertyChanged(nameof(MessageSummary)); } }
    }

    public List<string> Warnings
    {
        get => _warnings;
        set { _warnings = value ?? new(); OnPropertyChanged(); OnPropertyChanged(nameof(HasIssue)); OnPropertyChanged(nameof(MessageSummary)); }
    }

    public string? MatchDetail
    {
        get => _matchDetail;
        set { if (_matchDetail != value) { _matchDetail = value; OnPropertyChanged(); OnPropertyChanged(nameof(OriginDetail)); } }
    }

    public List<GlossaryHit> Glossary
    {
        get => _glossary;
        set { _glossary = value ?? new(); OnPropertyChanged(); OnPropertyChanged(nameof(GlossarySummary)); }
    }

    public string? ModelNote
    {
        get => _modelNote;
        set { if (_modelNote != value) { _modelNote = value; OnPropertyChanged(); OnPropertyChanged(nameof(OriginDetail)); } }
    }

    public string? TranslatorLabel
    {
        get => _translatorLabel;
        set { if (_translatorLabel != value) { _translatorLabel = value; OnPropertyChanged(); OnPropertyChanged(nameof(OriginDetail)); OnPropertyChanged(nameof(SourceLabel)); } }
    }

    [JsonIgnore] public string Key => IsMcm
        ? $"mcm|{(McmRelativePath ?? FormId).ToLowerInvariant()}|{McmLineIndex?.ToString() ?? "-"}"
        : $"{FormId.ToLowerInvariant()}|{TypeKey}|{(Index.HasValue ? Index.Value.ToString() : "-")}";
    [JsonIgnore] public string FormIdDisplay => IsMcm ? (McmRelativePath ?? FormId) : FormId;
    [JsonIgnore] public string IndexDisplay => Index.HasValue ? Index.Value.ToString() : "—";
    [JsonIgnore] public string EditorIdDisplay => string.IsNullOrEmpty(EditorId) ? "—" : EditorId!;
    [JsonIgnore] public string OriginalPreview => Util.TextUtil.Truncate(Original, 180);
    [JsonIgnore] public string DisplayTranslation => string.IsNullOrEmpty(Translation) ? "—" : Util.TextUtil.Truncate(Translation, 180);
    [JsonIgnore] public bool IsFilled => !string.IsNullOrEmpty(Translation);
    [JsonIgnore] public bool HasIssue => State == TranslationState.Error || State == TranslationState.Warning || !string.IsNullOrEmpty(Error) || Warnings.Count > 0;
    [JsonIgnore] public string MessageSummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Error)) parts.Add(Error!);
            parts.AddRange(Warnings);
            return string.Join("\n", parts);
        }
    }

    [JsonIgnore]
    public string SourceLabel => Source switch
    {
        TranslationSource.Dictionary => "和光词典",
        TranslationSource.Model => string.IsNullOrEmpty(TranslatorLabel) ? "本地模型" : TranslatorLabel!,
        TranslationSource.Manual => "人工校对",
        TranslationSource.NoText => "无需翻译",
        _ => "待翻译",
    };

    [JsonIgnore]
    public string OriginDetail
    {
        get
        {
            return Source switch
            {
                TranslationSource.Dictionary => MatchDetail ?? "和光词典匹配",
                TranslationSource.Model => string.IsNullOrEmpty(MatchDetail) ? (ModelNote ?? "本地模型翻译") : MatchDetail!,
                TranslationSource.Manual => "人工校对",
                TranslationSource.NoText => "原文不含可翻译的文本内容（仅数字、符号、占位符或内部标识符），保持原样",
                _ => "等待翻译",
            };
        }
    }

    [JsonIgnore] public string StateLabel => State switch
    {
        TranslationState.Error => "失败",
        TranslationState.Translating => "翻译中",
        TranslationState.Warning => "需复核",
        TranslationState.Translated => "已完成",
        TranslationState.Matched => "已匹配",
        TranslationState.Skipped => "已跳过",
        _ => "待处理",
    };

    [JsonIgnore] public string GlossarySummary => Glossary.Count == 0 ? "未命中专有名词术语" : string.Join("　", Glossary.Select(g => g.Display));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void RefreshComputed()
    {
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(HasIssue));
        OnPropertyChanged(nameof(MessageSummary));
        OnPropertyChanged(nameof(OriginDetail));
        OnPropertyChanged(nameof(GlossarySummary));
        OnPropertyChanged(nameof(DisplayTranslation));
        OnPropertyChanged(nameof(IsFilled));
    }
}

public sealed class PluginInfo
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Stem { get; set; } = string.Empty;
    public bool IsEsm { get; set; }
    public bool IsLight { get; set; }
    public bool IsLocalized { get; set; }
    public bool IsCompressedRecords { get; set; }
    public float HeaderVersion { get; set; }
    public uint HeaderFlags { get; set; }
    public List<string> Masters { get; set; } = new();
    public string? Author { get; set; }
    public string? Description { get; set; }
    public long FileSize { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public int RecordCount { get; set; }
    public int GroupCount { get; set; }

    [JsonIgnore] public string KindLabel => IsEsm ? "ESM" : (IsLight ? "ESP (ESL 标记)" : "ESP");
    [JsonIgnore] public string KindBadge => IsEsm ? "ESM" : (IsLight ? "ESL" : "ESP");
}

public sealed class ExtractResult
{
    public PluginInfo Plugin { get; set; } = new();
    public List<TranslationItem> Items { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public int RecordsScanned { get; set; }
    public int FieldsSkippedEmpty { get; set; }
    public int FieldsSkippedUnsupported { get; set; }
}

public interface IProgressSink
{
    void Report(string message, double? percent = null);
}

public sealed class DelegateProgressSink : IProgressSink
{
    private readonly Action<string, double?> _action;
    public DelegateProgressSink(Action<string, double?> action) => _action = action;
    public void Report(string message, double? percent = null) => _action(message, percent);
}

public static class AppPaths
{
    public static string DataDirectory
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dir = Path.Combine(root, "DragonScrollDSD");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string TermbaseFile => Path.Combine(DataDirectory, "termbase.json.gz");
    public static string ModContextsFile => Path.Combine(DataDirectory, "mod_contexts.json");
    public static string TranslationMemoryFile => Path.Combine(DataDirectory, "translation_memory.json");
    public static string LogFile => Path.Combine(DataDirectory, "app.log");
    public static string DefaultOutputDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "龙语译坊输出");
}

/// <summary>Persistent user settings (stored locally under %LOCALAPPDATA%\DragonScrollDSD).</summary>
public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    public string Provider { get; set; } = "Ollama";
    public string OllamaBaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string OpenAiBaseUrl { get; set; } = "http://127.0.0.1:1234";
    public string Model { get; set; } = "qwen2.5:7b";
    public string ApiKey { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.2;
    public int BatchSize { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 180;
    public string ExtraSystemPrompt { get; set; } = string.Empty;
    public string OutputDirectory { get; set; } = AppPaths.DefaultOutputDirectory;
    public string Mo2ModsDirectory { get; set; } = string.Empty;
    public bool AutoExport { get; set; } = true;
    public bool StrictTokens { get; set; } = true;
    public string NexusApiKey { get; set; } = string.Empty;
    public bool NexusUseSystemProxy { get; set; } = true;
    public string? LastPluginPath { get; set; }
    public bool IsModelConfigured => !string.IsNullOrWhiteSpace(Model);
    public string ActiveBaseUrl => Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
        ? (string.IsNullOrWhiteSpace(OpenAiBaseUrl) ? "http://127.0.0.1:1234" : OpenAiBaseUrl.Trim())
        : (string.IsNullOrWhiteSpace(OllamaBaseUrl) ? "http://127.0.0.1:11434" : OllamaBaseUrl.Trim());

    public LlmOptions ToLlmOptions() => new()
    {
        Provider = Provider,
        BaseUrl = ActiveBaseUrl,
        Model = Model.Trim(),
        ApiKey = ApiKey ?? string.Empty,
        Temperature = Temperature,
        BatchSize = Math.Clamp(BatchSize, 1, 30),
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 10, 1800),
        ExtraSystemPrompt = ExtraSystemPrompt ?? string.Empty,
    };
}

public sealed class LlmOptions
{
    public string Provider { get; set; } = "Ollama";
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string Model { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.2;
    public int BatchSize { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 180;
    public string ExtraSystemPrompt { get; set; } = string.Empty;
    /// <summary>Optional "what is this mod about" background for the model. Never exported to DSD JSON.</summary>
    public string ModContext { get; set; } = string.Empty;
    public bool IsOllama => Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase);
}

public sealed class DsdEntry
{
    [JsonPropertyName("form_id")] public string FormId { get; set; } = string.Empty;
    [JsonPropertyName("editor_id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EditorId { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("index")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Index { get; set; }
    [JsonPropertyName("string")] public string String { get; set; } = string.Empty;
}

public sealed class ExportResult
{
    public string PluginName { get; set; } = string.Empty;
    public string ModName { get; set; } = string.Empty;
    public string ModFolder { get; set; } = string.Empty;
    public string ZipPath { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public string JsonFileName { get; set; } = string.Empty;
    public int EntryCount { get; set; }
    public string JsonSha256 { get; set; } = string.Empty;
    /// <summary>Number of translated MCM/Interface entries included in the mod (0 when none).</summary>
    public int McmEntryCount { get; set; }
    /// <summary>Absolute path of the exported Interface/Translations text file, or empty when none.</summary>
    public string McmPath { get; set; } = string.Empty;
    /// <summary>Relative path of the exported MCM translation file, e.g. "Interface/Translations/MyMod_English.txt".</summary>
    public string McmRelativePath { get; set; } = string.Empty;
    public string McmSha256 { get; set; } = string.Empty;
    public string ZipSha256 { get; set; } = string.Empty;
    public List<string> ValidationMessages { get; set; } = new();
    public DateTime ExportedAt { get; set; }
}

public sealed class DictionaryImportResult
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public int TotalRead { get; set; }
    public int Accepted { get; set; }
    public int Skipped { get; set; }
    public Dictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);
}

public sealed class PipelineCounts
{
    public int Total { get; set; }
    public int DictHits { get; set; }
    public int ModelItems { get; set; }
    public int Skipped { get; set; }
    public int Manual { get; set; }
    public int Warnings { get; set; }
    public int Errors { get; set; }
    public int Pending { get; set; }
}
