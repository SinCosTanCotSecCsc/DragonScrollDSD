using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScrollDSD.Core.Termbase;

namespace ScrollDSD.Core.Translation;

/// <summary>A term/name translation established during translation, reused by later batches.</summary>
public sealed class MemoryTerm
{
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    /// <summary>"name" (auto from FULL/SHRT fields), "model" (proposed by the model) or "manual" (user edit).</summary>
    public string Kind { get; set; } = "model";
    public int Confirmed { get; set; } = 1;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PluginMemory
{
    public string ScopeKey { get; set; } = string.Empty;
    public string PluginPath { get; set; } = string.Empty;
    public string PluginSha256 { get; set; } = string.Empty;
    public List<MemoryTerm> Terms { get; set; } = new();
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Per-plugin cross-batch terminology memory. Terms are injected only into batches whose source text actually
/// contains the remembered source string, and are persisted under %LOCALAPPDATA%\DragonScrollDSD\translation_memory.json.
/// </summary>
public sealed class TranslationMemoryService
{
    public const int MaxTermsPerScope = 200;
    public const int MaxRelevantTerms = 24;

    private sealed class MemoryFileData
    {
        public int Version { get; set; } = 1;
        public List<PluginMemory> Plugins { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _sync = new();
    private readonly string _filePath;
    private Dictionary<string, PluginMemory> _plugins = new(StringComparer.OrdinalIgnoreCase);
    public string? LoadError { get; private set; }

    public TranslationMemoryService(string? filePath = null)
    {
        _filePath = filePath ?? Models.AppPaths.TranslationMemoryFile;
    }

    public string FilePath => _filePath;

    /// <summary>DSD fields whose whole text is a name/title and can be remembered automatically after translation.</summary>
    public static bool IsNameFieldType(string typeKey)
        => !typeKey.StartsWith("MCM", StringComparison.Ordinal)
           && (typeKey.EndsWith(" FULL", StringComparison.Ordinal)
               || typeKey.EndsWith(" SHRT", StringComparison.Ordinal)
               || typeKey.EndsWith(" RDMP", StringComparison.Ordinal)
               || typeKey == "WOOP TNAM");

    public static string ScopeKey(string? pluginPath)
    {
        if (string.IsNullOrWhiteSpace(pluginPath)) return string.Empty;
        try { return Path.GetFullPath(pluginPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant(); }
        catch { return pluginPath.Trim().ToLowerInvariant(); }
    }

    public void Load()
    {
        lock (_sync)
        {
            LoadError = null;
            _plugins = new Dictionary<string, PluginMemory>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(_filePath)) return;
            try
            {
                var json = File.ReadAllText(_filePath, Encoding.UTF8);
                var data = JsonSerializer.Deserialize<MemoryFileData>(json, JsonOptions) ?? new MemoryFileData();
                foreach (var p in data.Plugins ?? new List<PluginMemory>())
                {
                    if (string.IsNullOrWhiteSpace(p.ScopeKey)) continue;
                    p.Terms ??= new List<MemoryTerm>();
                    p.Terms.RemoveAll(t => string.IsNullOrWhiteSpace(t.Source) || string.IsNullOrWhiteSpace(t.Target));
                    _plugins[p.ScopeKey] = p;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                LoadError = "术语记忆文件读取失败，已从空记忆开始：" + ex.Message;
                _plugins = new Dictionary<string, PluginMemory>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public int TotalTermCount
    {
        get { lock (_sync) return _plugins.Values.Sum(p => p.Terms.Count); }
    }

    public int TotalScopeCount
    {
        get { lock (_sync) return _plugins.Count; }
    }

    public int CountTerms(string? scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return 0;
        lock (_sync) return _plugins.TryGetValue(scopeKey, out var pm) ? pm.Terms.Count : 0;
    }

    public IReadOnlyList<MemoryTerm> GetTerms(string? scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return Array.Empty<MemoryTerm>();
        lock (_sync)
        {
            return _plugins.TryGetValue(scopeKey, out var pm)
                ? pm.Terms.Select(t => new MemoryTerm { Source = t.Source, Target = t.Target, Kind = t.Kind, Confirmed = t.Confirmed, UpdatedAtUtc = t.UpdatedAtUtc }).ToList()
                : Array.Empty<MemoryTerm>();
        }
    }

    /// <summary>Selects remembered terms whose source actually appears in the given batch texts, longest first.</summary>
    public List<GlossaryMatch> FindRelevant(string? scopeKey, IEnumerable<string> texts, int max = MaxRelevantTerms)
    {
        var result = new List<GlossaryMatch>();
        if (string.IsNullOrWhiteSpace(scopeKey) || max <= 0) return result;
        var haystack = texts.Where(t => !string.IsNullOrEmpty(t)).ToList();
        if (haystack.Count == 0) return result;
        lock (_sync)
        {
            if (!_plugins.TryGetValue(scopeKey, out var pm)) return result;
            foreach (var term in pm.Terms
                         .OrderByDescending(t => t.Source.Trim().Length)
                         .ThenByDescending(t => t.Confirmed)
                         .ThenBy(t => t.Source, StringComparer.OrdinalIgnoreCase))
            {
                if (result.Count >= max) break;
                var source = term.Source.Trim();
                var target = term.Target.Trim();
                if (source.Length < 2 || target.Length == 0) continue;
                if (!haystack.Any(t => ContainsTerm(t, source))) continue;
                result.Add(new GlossaryMatch { Source = source, Target = target, SourceName = "跨批次术语记忆" });
            }
        }
        return result;
    }

    /// <summary>Adds validated terms for a scope. Existing sources keep their first established target (unless manually edited).</summary>
    public int RecordTerms(string? scopeKey, string? pluginPath, string? pluginSha, IEnumerable<MemoryTerm> candidates)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return 0;
        lock (_sync)
        {
            var changed = 0;
            if (!_plugins.TryGetValue(scopeKey, out var pm))
            {
                pm = new PluginMemory { ScopeKey = scopeKey, PluginPath = pluginPath ?? string.Empty, PluginSha256 = pluginSha ?? string.Empty };
                _plugins[scopeKey] = pm;
            }
            foreach (var candidate in candidates)
            {
                var source = (candidate.Source ?? string.Empty).Trim();
                var target = (candidate.Target ?? string.Empty).Trim();
                if (source.Length == 0 || target.Length == 0) continue;
                var existing = pm.Terms.FirstOrDefault(t => string.Equals(t.Source.Trim(), source, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (string.Equals(existing.Target.Trim(), target, StringComparison.Ordinal))
                    {
                        existing.Confirmed++;
                        existing.UpdatedAtUtc = DateTime.UtcNow;
                        changed++;
                    }
                    // Conflicting automatic candidates never overwrite an established translation.
                    continue;
                }
                if (pm.Terms.Count >= MaxTermsPerScope) continue;
                pm.Terms.Add(new MemoryTerm
                {
                    Source = source,
                    Target = target,
                    Kind = string.IsNullOrWhiteSpace(candidate.Kind) ? "model" : candidate.Kind,
                    Confirmed = Math.Max(1, candidate.Confirmed),
                    UpdatedAtUtc = DateTime.UtcNow,
                });
                changed++;
            }
            if (changed > 0)
            {
                pm.PluginPath = pluginPath ?? pm.PluginPath;
                if (!string.IsNullOrEmpty(pluginSha)) pm.PluginSha256 = pluginSha;
                pm.UpdatedAtUtc = DateTime.UtcNow;
                SaveLocked();
            }
            return changed;
        }
    }

    /// <summary>Keeps memory in sync when the user manually edits a translation (name fields may add a new term).</summary>
    public bool UpdateFromManualEdit(string? scopeKey, string? pluginPath, string? pluginSha, string source, string newTarget, bool addIfMissing)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return false;
        source = (source ?? string.Empty).Trim();
        newTarget = (newTarget ?? string.Empty).Trim();
        if (source.Length == 0 || newTarget.Length == 0) return false;
        lock (_sync)
        {
            if (!_plugins.TryGetValue(scopeKey, out var pm))
            {
                if (!addIfMissing) return false;
                pm = new PluginMemory { ScopeKey = scopeKey, PluginPath = pluginPath ?? string.Empty, PluginSha256 = pluginSha ?? string.Empty };
                _plugins[scopeKey] = pm;
            }
            var existing = pm.Terms.FirstOrDefault(t => string.Equals(t.Source.Trim(), source, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (string.Equals(existing.Target.Trim(), newTarget, StringComparison.Ordinal)) return false;
                existing.Target = newTarget;
                existing.Kind = "manual";
                existing.Confirmed++;
                existing.UpdatedAtUtc = DateTime.UtcNow;
            }
            else
            {
                if (!addIfMissing || pm.Terms.Count >= MaxTermsPerScope) return false;
                pm.Terms.Add(new MemoryTerm { Source = source, Target = newTarget, Kind = "manual", Confirmed = 1, UpdatedAtUtc = DateTime.UtcNow });
            }
            pm.PluginPath = pluginPath ?? pm.PluginPath;
            if (!string.IsNullOrEmpty(pluginSha)) pm.PluginSha256 = pluginSha;
            pm.UpdatedAtUtc = DateTime.UtcNow;
            SaveLocked();
            return true;
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _plugins = new Dictionary<string, PluginMemory>(StringComparer.OrdinalIgnoreCase);
            SaveLocked();
        }
    }

    public void ClearScope(string? scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return;
        lock (_sync)
        {
            if (_plugins.Remove(scopeKey)) SaveLocked();
        }
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var data = new MemoryFileData { Plugins = _plugins.Values.OrderBy(p => p.ScopeKey, StringComparer.OrdinalIgnoreCase).ToList() };
        var json = JsonSerializer.Serialize(data, JsonOptions);
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, _filePath, overwrite: true);
    }

    private static bool ContainsTerm(string text, string term)
    {
        // Latin terms must match at word boundaries so "Star" does not match inside "StarFury"; CJK/kana terms use substring matching.
        if (term.All(ch => ch < 128))
        {
            var pattern = "(?<![A-Za-z0-9])" + Regex.Escape(term) + "(?![A-Za-z0-9])";
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return text.Contains(term, StringComparison.OrdinalIgnoreCase);
    }
}
