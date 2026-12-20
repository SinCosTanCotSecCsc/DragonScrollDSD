using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ScrollDSD.Core.Dictionaries;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Termbase;

public sealed class TermSource
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public DateTime ImportedAtUtc { get; set; }
    public int TermCount { get; set; }
    public bool Enabled { get; set; } = true;
    public string Sha256 { get; set; } = string.Empty;
    public bool IsManual { get; set; }

    [System.Text.Json.Serialization.JsonIgnore] public int Priority { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string ImportedAtDisplay => ImportedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    [System.Text.Json.Serialization.JsonIgnore] public string CountDisplay => $"{TermCount:N0} 条";
    [System.Text.Json.Serialization.JsonIgnore] public string PriorityLabel => IsManual ? "手动术语 · 始终最高优先" : $"优先级 {Priority}";
    [System.Text.Json.Serialization.JsonIgnore] public string Subtitle => IsManual ? $"手动维护 · {TermCount:N0} 条 · 始终最高优先" : $"{Format} · {TermCount:N0} 条 · {ImportedAtDisplay}";
}

public sealed class TermRecord
{
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string SourceId { get; set; } = string.Empty;
}

internal sealed class TermbaseData
{
    public int Version { get; set; } = 1;
    public List<TermSource> Sources { get; set; } = new();
    public List<TermRecord> Entries { get; set; } = new();
}

public sealed class TermLookup
{
    public string Target { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public string SourceId { get; init; } = string.Empty;
    public bool Exact { get; init; }
}

public sealed class TermSearchRow
{
    public string Source { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public bool IsManual { get; init; }
    public string KindLabel => IsManual ? "手动" : "词典";
}

public sealed class GlossaryMatch
{
    public string Source { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
}

/// <summary>Immutable lookup index rebuilt whenever the termbase changes.</summary>
public sealed class TermbaseIndex
{
    internal readonly Dictionary<string, TermRecord> Exact = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, TermRecord> Loose = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, TermRecord> Glossary = new(StringComparer.Ordinal);
    internal Dictionary<string, List<GlossaryWordEntry>> FirstWordIndex = new(StringComparer.Ordinal);
    internal readonly HashSet<string> ConflictKeys = new(StringComparer.Ordinal);
    internal readonly HashSet<string> CommonWords = new(StringComparer.Ordinal);
    internal Dictionary<string, TermSource> SourceNames = new(StringComparer.Ordinal);
    internal TermRecord[] SortedWinners = Array.Empty<TermRecord>();

    internal sealed class GlossaryWordEntry
    {
        public string[] Words { get; init; } = Array.Empty<string>();
        public TermRecord Record { get; init; } = new();
    }

    public int TermCount => Exact.Count;
    public int ConflictCount => ConflictKeys.Count;
    public int GlossaryCount => Glossary.Count;
    /// <summary>True for words that appear lowercase in dictionary prose often enough to be treated as common words (e.g. fury, fall, shelter).</summary>
    public bool IsCommonWord(string? word) => !string.IsNullOrWhiteSpace(word) && CommonWords.Contains(word.Trim().ToLowerInvariant());
    public IEnumerable<TermRecord> Winners => Exact.Values;

    public TermLookup? Lookup(string source)
    {
        var exactKey = TextUtil.NormalizeExactKey(source);
        if (exactKey.Length == 0) return null;
        if (Exact.TryGetValue(exactKey, out var hit)) return ToLookup(hit, true);
        var looseKey = TextUtil.NormalizeLooseKey(source);
        if (looseKey.Length > 0 && Loose.TryGetValue(looseKey, out hit)) return ToLookup(hit, false);
        return null;
    }

    private TermLookup ToLookup(TermRecord record, bool exact) => new()
    {
        Target = record.Target,
        SourceId = record.SourceId,
        SourceName = SourceNames.TryGetValue(record.SourceId, out var src) ? src.Name : "术语库",
        Exact = exact,
    };

    /// <summary>Finds dictionary proper nouns contained in the text, preferring longer non-overlapping phrases.</summary>
    public List<GlossaryMatch> FindGlossary(string text, int max = 12)
    {
        var result = new List<GlossaryMatch>();
        if (string.IsNullOrEmpty(text) || max <= 0 || Glossary.Count == 0) return result;
        // Never propose glossary terms for words inside tags/placeholders (e.g. <Alias=Target>, <img src='...Letters...'>):
        // doing so encourages the model to translate markup and breaks the output.
        var spans = TextUtil.GetPlaceholderSpans(text);
        var wordPositions = TextUtil.TokenizeWordPositions(text)
            .Where(t => !spans.Any(s => t.Index >= s.Start && t.Index < s.Start + s.Length))
            .ToList();
        if (wordPositions.Count == 0) return result;
        var lower = wordPositions.Select(t => t.Word.ToLowerInvariant()).ToArray();
        var candidates = new List<(int Start, int Count, int CharLength, TermRecord Record)>();

        for (var i = 0; i < lower.Length; i++)
        {
            if (!FirstWordIndex.TryGetValue(lower[i], out var entries)) continue;
            foreach (var entry in entries)
            {
                var count = entry.Words.Length;
                if (i + count > lower.Length) continue;
                var ok = true;
                for (var k = 1; k < count; k++)
                {
                    if (!string.Equals(entry.Words[k], lower[i + k], StringComparison.Ordinal)) { ok = false; break; }
                }
                if (ok) candidates.Add((i, count, entry.Record.Source.Length, entry.Record));
            }
        }
        if (candidates.Count == 0) return result;

        var taken = new bool[lower.Length];
        foreach (var c in candidates.OrderByDescending(c => c.Count).ThenByDescending(c => c.CharLength).ThenBy(c => c.Start))
        {
            if (result.Count >= max) break;
            var overlap = false;
            for (var k = c.Start; k < c.Start + c.Count; k++)
            {
                if (taken[k]) { overlap = true; break; }
            }
            if (overlap) continue;
            for (var k = c.Start; k < c.Start + c.Count; k++) taken[k] = true;
            result.Add(new GlossaryMatch
            {
                Source = c.Record.Source,
                Target = c.Record.Target,
                SourceName = SourceNames.TryGetValue(c.Record.SourceId, out var src) ? src.Name : "术语库",
            });
        }
        return result;
    }
}

/// <summary>Proper-noun / glossary heuristics applied to dictionary entries.</summary>
public static class GlossaryHeuristics
{
    private static readonly HashSet<string> Connectors = new(StringComparer.OrdinalIgnoreCase)
    {
        "of", "the", "and", "in", "on", "at", "to", "for", "from", "with", "de", "del", "von", "van", "der", "a", "an", "or",
    };

    private static readonly HashSet<string> StopFirstWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "i", "you", "he", "she", "it", "we", "they", "this", "that", "these", "those", "there", "here", "what", "when",
        "where", "who", "why", "how", "do", "does", "did", "can", "could", "will", "would", "should", "have", "has", "had",
        "are", "is", "was", "were", "please", "thank", "thanks", "yes", "no", "not", "and", "but", "or", "so", "if", "then",
        "my", "your", "his", "her", "their", "our", "need", "want", "go", "get", "take", "give", "look", "come", "let", "may",
        "might", "must", "shall", "some", "any", "all", "one", "two", "three", "the", "a", "an",
    };

    public static bool IsCandidate(string source, string target)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) return false;
        var s = source.Trim();
        var t = target.Trim();
        if (s.Length is < 2 or > 60 || t.Length > 32) return false;
        if (s.Contains('\n') || s.IndexOfAny(new[] { '.', '!', '?', ';', ':', ',', '"', '<', '>', '{', '}', '[', ']', '=', '%', '$' }) >= 0) return false;
        if (!TextUtil.HasCjk(t)) return false;
        if (TextUtil.HasCjk(s) || !TextUtil.HasLatinLetter(s)) return false;
        // Only plain name-like characters are allowed; punctuation and markup usually mean a sentence or UI format.
        foreach (var ch in s)
        {
            if (!(char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch) || ch is '\'' or '’' or '-')) return false;
        }

        var tokens = TextUtil.TokenizeWords(s);
        if (tokens.Count is < 1 or > 6) return false;
        var first = tokens[0];
        if (first.Length < 2) return false;
        if (!char.IsUpper(first[0])) return false;
        if (StopFirstWords.Contains(first)) return false;
        for (var i = 1; i < tokens.Count; i++)
        {
            var w = tokens[i];
            if (Connectors.Contains(w)) continue;
            if (!char.IsUpper(w[0])) return false;
            if (StopFirstWords.Contains(w)) return false;
        }
        if (Connectors.Contains(tokens[^1])) return false;
        return true;
    }
}

/// <summary>Persistent local termbase built from imported 和光汉化 dictionaries plus manual overrides.</summary>
public sealed class TermbaseService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly object _sync = new();
    private readonly string _filePath;
    private TermbaseData _data = new();
    private TermbaseIndex _index = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private static readonly System.Text.RegularExpressions.Regex SourceWordRegex = new(
        @"[A-Za-z][A-Za-z'’\-]*", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public string? LoadError { get; private set; }

    public TermbaseService(string? filePath = null)
    {
        _filePath = filePath ?? AppPaths.TermbaseFile;
    }

    public TermbaseIndex Index
    {
        get { lock (_sync) return _index; }
    }

    public IReadOnlyList<TermSource> GetSources()
    {
        lock (_sync)
        {
            var list = _data.Sources.Select(CloneSource).ToList();
            var priority = 1;
            foreach (var s in list)
            {
                s.Priority = s.IsManual ? 0 : priority++;
            }
            return list;
        }
    }

    public int UniqueTermCount { get { lock (_sync) return _index.TermCount; } }
    public int ConflictCount { get { lock (_sync) return _index.ConflictCount; } }
    public bool IsEmpty { get { lock (_sync) return _data.Sources.Count == 0; } }

    public void Load()
    {
        lock (_sync)
        {
            LoadError = null;
            _data = new TermbaseData();
            if (File.Exists(_filePath))
            {
                try
                {
                    using var file = File.OpenRead(_filePath);
                    using var gzip = new GZipStream(file, CompressionMode.Decompress);
                    var loaded = JsonSerializer.Deserialize<TermbaseData>(gzip, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Sources ??= new();
                        loaded.Entries ??= new();
                        // Repair/re-derive invariants; ignore orphaned entries.
                        var ids = new HashSet<string>(loaded.Sources.Select(s => s.Id), StringComparer.Ordinal);
                        loaded.Entries.RemoveAll(e => !ids.Contains(e.SourceId));
                        foreach (var src in loaded.Sources) src.TermCount = loaded.Entries.Count(e => e.SourceId == src.Id);
                        EnsureManualFirst(loaded);
                        _data = loaded;
                    }
                }
                catch (Exception ex)
                {
                    LoadError = $"术语库文件读取失败，已从空术语库开始：{ex.Message}";
                    try { File.Copy(_filePath, _filePath + ".corrupt", overwrite: true); } catch { }
                    _data = new TermbaseData();
                }
            }
            RebuildIndexLocked();
        }
    }

    private static TermSource CloneSource(TermSource s) => new()
    {
        Id = s.Id, Name = s.Name, FilePath = s.FilePath, Format = s.Format, ImportedAtUtc = s.ImportedAtUtc,
        TermCount = s.TermCount, Enabled = s.Enabled, Sha256 = s.Sha256, IsManual = s.IsManual,
    };

    private static void EnsureManualFirst(TermbaseData data)
    {
        var manual = data.Sources.FirstOrDefault(s => s.IsManual);
        if (manual == null) return;
        data.Sources.Remove(manual);
        data.Sources.Insert(0, manual);
        manual.Enabled = true;
    }

    public async Task<DictionaryImportResult> ImportAsync(string path, CancellationToken ct = default)
    {
        // Parsing large EET/SST files is CPU heavy, so do it off the UI thread.
        var parsed = await Task.Run(() => DictionaryImporter.ImportFile(path, ct), ct).ConfigureAwait(false);
        // Applying hundreds of thousands of entries and rebuilding the lookup index also runs off the UI thread.
        await Task.Run(() => ApplyImport(parsed), ct).ConfigureAwait(false);
        await SaveAsync().ConfigureAwait(false);
        return parsed;
    }

    private void ApplyImport(DictionaryImportResult parsed)
    {
        lock (_sync)
        {
            var existing = _data.Sources.FirstOrDefault(s => !s.IsManual && string.Equals(s.FilePath, parsed.FilePath, StringComparison.OrdinalIgnoreCase));
            var insertIndex = existing != null ? _data.Sources.IndexOf(existing) : _data.Sources.Count;
            if (existing != null)
            {
                _data.Sources.Remove(existing);
                _data.Entries.RemoveAll(e => e.SourceId == existing.Id);
                if (insertIndex > _data.Sources.Count) insertIndex = _data.Sources.Count;
            }
            EnsureManualFirst(_data);
            var source = new TermSource
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Name = parsed.FileName,
                FilePath = parsed.FilePath,
                Format = parsed.Format,
                ImportedAtUtc = DateTime.UtcNow,
                TermCount = parsed.Entries.Count,
                Enabled = true,
                Sha256 = parsed.Sha256,
                IsManual = false,
            };
            if (insertIndex < 0) insertIndex = 0;
            // Manual source always stays at position 0.
            insertIndex = Math.Clamp(insertIndex, _data.Sources.Count > 0 && _data.Sources[0].IsManual ? 1 : 0, _data.Sources.Count);
            _data.Sources.Insert(insertIndex, source);
            foreach (var kv in parsed.Entries)
            {
                _data.Entries.Add(new TermRecord { Source = kv.Key, Target = kv.Value, SourceId = source.Id });
            }
            EnsureManualFirst(_data);
            RebuildIndexLocked();
        }
    }

    public async Task AddManualTermAsync(string source, string target)
    {
        var s = TextUtil.NormalizeNewlines(source).Trim();
        var t = TextUtil.NormalizeNewlines(target).Trim();
        if (s.Length == 0) throw new ArgumentException("原文不能为空。");
        if (t.Length == 0) throw new ArgumentException("译文不能为空。");
        lock (_sync)
        {
            var manual = _data.Sources.FirstOrDefault(x => x.IsManual);
            if (manual == null)
            {
                manual = new TermSource
                {
                    Id = "manual", Name = "手动术语", FilePath = string.Empty, Format = "manual",
                    ImportedAtUtc = DateTime.UtcNow, Enabled = true, IsManual = true,
                };
                _data.Sources.Insert(0, manual);
            }
            var exactKey = TextUtil.NormalizeExactKey(s);
            var existing = _data.Entries.FirstOrDefault(e => e.SourceId == manual.Id && TextUtil.NormalizeExactKey(e.Source) == exactKey);
            if (existing != null)
            {
                existing.Source = s;
                existing.Target = t;
            }
            else
            {
                _data.Entries.Add(new TermRecord { Source = s, Target = t, SourceId = manual.Id });
            }
            manual.TermCount = _data.Entries.Count(e => e.SourceId == manual.Id);
            RebuildIndexLocked();
        }
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task RemoveManualTermAsync(string source)
    {
        var exactKey = TextUtil.NormalizeExactKey(source);
        lock (_sync)
        {
            var manual = _data.Sources.FirstOrDefault(s => s.IsManual);
            if (manual == null) return;
            _data.Entries.RemoveAll(e => e.SourceId == manual.Id && TextUtil.NormalizeExactKey(e.Source) == exactKey);
            manual.TermCount = _data.Entries.Count(e => e.SourceId == manual.Id);
            if (manual.TermCount == 0) _data.Sources.Remove(manual);
            RebuildIndexLocked();
        }
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task SetSourceEnabledAsync(string id, bool enabled)
    {
        lock (_sync)
        {
            var src = _data.Sources.FirstOrDefault(s => s.Id == id);
            if (src == null || src.IsManual) return;
            src.Enabled = enabled;
            RebuildIndexLocked();
        }
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task MoveSourceAsync(string id, int delta)
    {
        lock (_sync)
        {
            var src = _data.Sources.FirstOrDefault(s => s.Id == id && !s.IsManual);
            if (src == null) return;
            var oldIndex = _data.Sources.IndexOf(src);
            var newIndex = oldIndex + delta;
            var min = _data.Sources.Count > 0 && _data.Sources[0].IsManual ? 1 : 0;
            if (newIndex < min || newIndex >= _data.Sources.Count) return;
            _data.Sources.RemoveAt(oldIndex);
            _data.Sources.Insert(newIndex, src);
            RebuildIndexLocked();
        }
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task RemoveSourceAsync(string id)
    {
        lock (_sync)
        {
            var src = _data.Sources.FirstOrDefault(s => s.Id == id && !s.IsManual);
            if (src == null) return;
            _data.Sources.Remove(src);
            _data.Entries.RemoveAll(e => e.SourceId == id);
            RebuildIndexLocked();
        }
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task ClearAsync()
    {
        lock (_sync)
        {
            _data = new TermbaseData();
            RebuildIndexLocked();
        }
        await SaveAsync().ConfigureAwait(false);
    }

    public List<TermSearchRow> Search(string? query, int limit = 500)
    {
        lock (_sync)
        {
            IEnumerable<TermRecord> source = _index.SortedWinners;
            var q = (query ?? string.Empty).Trim();
            if (q.Length > 0)
            {
                source = source.Where(r =>
                    r.Source.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Target.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (_index.SourceNames.TryGetValue(r.SourceId, out var s) && s.Name.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }
            return source
                .Take(limit)
                .Select(r => new TermSearchRow
                {
                    Source = r.Source,
                    Target = r.Target,
                    SourceName = _index.SourceNames.TryGetValue(r.SourceId, out var s) ? s.Name : string.Empty,
                    IsManual = _index.SourceNames.TryGetValue(r.SourceId, out var s2) && s2.IsManual,
                })
                .ToList();
        }
    }

    public async Task SaveAsync()
    {
        // Snapshot + gzip compression can take a while for big dictionaries; keep it off the UI thread.
        var payload = await Task.Run(() =>
        {
            lock (_sync)
            {
                using var ms = new MemoryStream();
                using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    JsonSerializer.Serialize(gzip, _data, JsonOptions);
                }
                return ms.ToArray();
            }
        }).ConfigureAwait(false);
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var temp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, payload).ConfigureAwait(false);
            File.Move(temp, _filePath, overwrite: true);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private void RebuildIndexLocked()
    {
        EnsureManualFirst(_data);
        var index = new TermbaseIndex();
        var bySource = _data.Entries.GroupBy(e => e.SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var glossaryCandidates = new List<(TermRecord Record, bool IsManual)>();
        // Word occurrence statistics from dictionary example/prose entries. A word that is regularly written in
        // lowercase mid-sentence (fury, fall, shelter, attack…) is a common noun, even when it also appears as a
        // capitalized single-word dictionary entry; such words make unreliable mandatory glossary hints inside
        // compound names like "Star Fury". Proper nouns (Whiterun, Skyrim, Dragonborn) are almost always capitalized.
        var lowercaseWordCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var anyWordCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var src in _data.Sources)
        {
            src.TermCount = bySource.TryGetValue(src.Id, out var list) ? list.Count : 0;
            index.SourceNames[src.Id] = src;
            if (!src.Enabled && !src.IsManual) continue;
            if (!bySource.TryGetValue(src.Id, out var records)) continue;
            foreach (var rec in records)
            {
                if (!src.IsManual && rec.Source.Length >= 12)
                {
                    foreach (System.Text.RegularExpressions.Match m in SourceWordRegex.Matches(rec.Source))
                    {
                        var form = m.Value;
                        var lower = form.ToLowerInvariant();
                        anyWordCounts[lower] = anyWordCounts.GetValueOrDefault(lower) + 1;
                        if (char.IsLower(form[0])) lowercaseWordCounts[lower] = lowercaseWordCounts.GetValueOrDefault(lower) + 1;
                    }
                }
                var exactKey = TextUtil.NormalizeExactKey(rec.Source);
                if (exactKey.Length == 0) continue;
                if (index.Exact.TryGetValue(exactKey, out var prev))
                {
                    if (!string.Equals(prev.Target, rec.Target, StringComparison.Ordinal)) index.ConflictKeys.Add(exactKey);
                }
                else
                {
                    index.Exact[exactKey] = rec;
                }

                var looseKey = TextUtil.NormalizeLooseKey(exactKey);
                if (looseKey.Length > 0) index.Loose.TryAdd(looseKey, rec);

                if (GlossaryHeuristics.IsCandidate(rec.Source, rec.Target))
                {
                    glossaryCandidates.Add((rec, src.IsManual));
                }
            }
        }

        foreach (var kv in lowercaseWordCounts)
        {
            if (kv.Value < 3) continue;
            anyWordCounts.TryGetValue(kv.Key, out var any);
            if (any <= 0 || kv.Value * 4 >= any) index.CommonWords.Add(kv.Key);
        }
        bool IsCommonWord(string lowerWord) => index.CommonWords.Contains(lowerWord);

        // Glossary hints are sent to the model as mandatory terminology. Common-word single-word entries can
        // hijack compound proper names such as "Star Fury"; keep them available for exact full-text matching,
        // but do not force them as glossary hints unless the user added them manually.
        foreach (var (rec, isManual) in glossaryCandidates)
        {
            var words = TextUtil.TokenizeWords(rec.Source).Select(w => w.ToLowerInvariant()).ToArray();
            if (words.Length == 0) continue;
            if (!isManual && words.Length == 1 && IsCommonWord(words[0])) continue;
            var gkey = string.Join(" ", words);
            index.Glossary.TryAdd(gkey, rec);
        }

        var first = new Dictionary<string, List<TermbaseIndex.GlossaryWordEntry>>(StringComparer.Ordinal);
        foreach (var kv in index.Glossary)
        {
            var words = kv.Key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            if (!first.TryGetValue(words[0], out var list)) first[words[0]] = list = new List<TermbaseIndex.GlossaryWordEntry>();
            list.Add(new TermbaseIndex.GlossaryWordEntry { Words = words, Record = kv.Value });
        }
        foreach (var list in first.Values) list.Sort((a, b) => b.Words.Length.CompareTo(a.Words.Length));
        index.FirstWordIndex = first;
        index.SortedWinners = index.Exact.Values.OrderBy(r => r.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        _index = index;
    }
}
