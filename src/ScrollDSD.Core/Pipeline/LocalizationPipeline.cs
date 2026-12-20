using ScrollDSD.Core.Dsd;
using ScrollDSD.Core.Mcm;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Plugin;
using ScrollDSD.Core.Termbase;
using ScrollDSD.Core.Translation;

namespace ScrollDSD.Core.Pipeline;

public readonly record struct PipelineStageProgress(string Stage, string Message, double? Percent = null);

public sealed class PipelineRunResult
{
    public bool Complete { get; set; }
    public bool Exported { get; set; }
    public ExportResult? Export { get; set; }
    public PipelineCounts Counts { get; set; } = new();
    public string Message { get; set; } = string.Empty;
    public List<string> Errors { get; set; } = new();
}

/// <summary>High-level workflow: extract → dictionary match → local LLM → final checks → MO2 mod export.</summary>
public sealed class LocalizationPipeline
{
    private readonly LlmClient _client;
    private readonly TranslationMemoryService? _memory;
    private readonly Mo2ModExporter _exporter = new();

    public LocalizationPipeline(LlmClient? client = null, TranslationMemoryService? memory = null)
    {
        _client = client ?? new LlmClient();
        _memory = memory;
    }

    public async Task<ExtractResult> ExtractAndMatchAsync(
        string pluginPath,
        TermbaseIndex index,
        bool strictTokens,
        Action<PipelineStageProgress>? onProgress,
        CancellationToken ct)
    {
        onProgress?.Invoke(new PipelineStageProgress("extract", "正在读取并解析插件…", 0.05));
        var extract = await Task.Run(() => PluginParser.Extract(pluginPath,
            new DelegateProgressSink((msg, _) => onProgress?.Invoke(new PipelineStageProgress("extract", msg, null))), ct), ct).ConfigureAwait(false);

        // Remove duplicate DSD keys (same form_id + type + index); DSD would only keep one of them.
        var unique = new List<TranslationItem>(extract.Items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = 0;
        foreach (var item in extract.Items)
        {
            var key = DsdValidator.MakeKey(item.FormId, item.TypeKey, item.Index);
            if (!seen.Add(key)) { duplicates++; continue; }
            item.Id = unique.Count;
            unique.Add(item);
        }
        if (duplicates > 0) extract.Warnings.Add($"发现 {duplicates} 个重复的 form_id + type + index 字段，已去重并保留首次出现的原文。");

        // Interface/Translations/<plugin stem>_English.txt (SkyUI MCM text) is not part of the plugin, but it is
        // discovered next to the plugin and translated together with the DSD fields.
        McmTranslationFile? mcmFile = null;
        try
        {
            mcmFile = McmTranslationFile.Find(pluginPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            extract.Warnings.Add("读取 MCM/Interface 翻译文件失败：" + ex.Message);
        }
        var mcmAdded = 0;
        if (mcmFile != null)
        {
            foreach (var entry in mcmFile.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(entry.Value)) continue;
                unique.Add(new TranslationItem
                {
                    Id = unique.Count,
                    IsMcm = true,
                    McmKey = entry.Key,
                    McmRelativePath = mcmFile.RelativePath,
                    McmLineIndex = entry.LineIndex,
                    FormId = mcmFile.RelativePath,
                    OwnerPlugin = extract.Plugin.FileName,
                    RecordType = "MCM",
                    FieldType = "TXT",
                    TypeKey = "MCM TXT",
                    EditorId = entry.Key,
                    Original = entry.Value,
                    RecordOrder = extract.Plugin.RecordCount + entry.LineIndex,
                });
                mcmAdded++;
            }
        }
        extract.Items = unique;
        if (mcmFile != null && mcmAdded > 0)
            onProgress?.Invoke(new PipelineStageProgress("match", $"已发现 MCM/Interface 翻译文件：{mcmFile.FileName}（{mcmAdded} 条文本），将与 DSD 字段一并翻译…", 0.09));

        onProgress?.Invoke(new PipelineStageProgress("match", $"正在匹配和光词典（{unique.Count} 条文本）…", 0.1));
        foreach (var item in unique)
        {
            ct.ThrowIfCancellationRequested();
            if (TranslationChecks.TryClassifySkipped(item)) continue;
            var hit = index.Lookup(item.Original);
            if (hit != null)
            {
                item.Translation = hit.Target;
                item.Source = TranslationSource.Dictionary;
                item.MatchDetail = (hit.Exact ? "和光词典 · 完整匹配" : "和光词典 · 规范化匹配") + $" · {hit.SourceName}";
                TranslationChecks.FinalizeItem(item, strictTokens);
            }
            else
            {
                item.Source = TranslationSource.Pending;
                item.State = TranslationState.Pending;
                item.Error = null;
                item.Glossary = index.FindGlossary(item.Original).Select(g => new GlossaryHit { Source = g.Source, Target = g.Target, SourceName = g.SourceName }).ToList();
                item.RefreshComputed();
            }
        }
        var counts = TranslationChecks.Count(unique);
        var mcmNote = mcmAdded > 0 ? $"（含 MCM/Interface {mcmAdded} 条）" : "";
        onProgress?.Invoke(new PipelineStageProgress("match", $"词典匹配完成{mcmNote}：{counts.DictHits} 条命中，{counts.Pending} 条待模型翻译，{counts.Skipped} 条无需翻译。", 0.12));
        return extract;
    }

    /// <summary>Translates all pending items, finalizes validation, optionally exports the MO2 mod.</summary>
    public async Task<PipelineRunResult> TranslateAndFinalizeAsync(
        IReadOnlyList<TranslationItem> items,
        PluginInfo plugin,
        IReadOnlyList<string> extractionWarnings,
        AppSettings settings,
        TermbaseIndex index,
        bool autoExport,
        Action<PipelineStageProgress>? onProgress,
        CancellationToken ct,
        string? modContext = null)
    {
        var options = settings.ToLlmOptions();
        options.ModContext = ModContextLoader.CleanContextText(modContext, ModContextLimits.MaxChars);
        var service = new TranslationService(_client);
        try
        {
            onProgress?.Invoke(new PipelineStageProgress("translate", "正在准备本地模型翻译…", 0.12));
            var memoryScope = _memory != null ? TranslationMemoryService.ScopeKey(plugin.FilePath) : null;
            await service.TranslateAsync(items, options, index, settings.StrictTokens,
                p => onProgress?.Invoke(new PipelineStageProgress("translate", p.Message, 0.12 + 0.68 * (p.Total == 0 ? 0 : (double)p.Completed / p.Total))), ct,
                _memory, memoryScope, plugin.Sha256).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var item in items.Where(i => i.State == TranslationState.Translating)) item.State = TranslationState.Pending;
            throw;
        }
        catch (LlmException ex)
        {
            foreach (var item in items.Where(i => i.State == TranslationState.Translating)) { item.State = TranslationState.Error; item.Error = ex.Message; }
            return await FinalizeAndExportAsync(items, plugin, extractionWarnings, settings, autoExport, onProgress, ex.Message, ct).ConfigureAwait(false);
        }

        return await FinalizeAndExportAsync(items, plugin, extractionWarnings, settings, autoExport, onProgress, null, ct).ConfigureAwait(false);
    }

    /// <summary>Recomputes completeness, validates DSD JSON and (optionally) exports. Also used after manual edits.</summary>
    public async Task<PipelineRunResult> FinalizeAndExportAsync(
        IReadOnlyList<TranslationItem> items,
        PluginInfo plugin,
        IReadOnlyList<string> extractionWarnings,
        AppSettings settings,
        bool autoExport,
        Action<PipelineStageProgress>? onProgress,
        string? leadingError,
        CancellationToken ct)
    {
        onProgress?.Invoke(new PipelineStageProgress("validate", "正在检查翻译完整性与 DSD JSON 格式…", 0.84));
        foreach (var item in items) TranslationChecks.FinalizeItem(item, settings.StrictTokens);

        var counts = TranslationChecks.Count(items);
        var result = new PipelineRunResult { Counts = counts, Errors = new List<string>() };
        var incomplete = items.Where(i => i.Source == TranslationSource.Pending || i.State == TranslationState.Error || string.IsNullOrEmpty(i.Translation)).ToList();
        if (incomplete.Count > 0)
        {
            result.Complete = false;
            var firstError = leadingError ?? incomplete.Select(i => i.Error).FirstOrDefault(e => !string.IsNullOrEmpty(e)) ?? "存在尚未翻译的条目。";
            result.Message = $"翻译尚未完成：还有 {incomplete.Count} 条文本未通过翻译或校验。{firstError}";
            result.Errors.Add(result.Message);
            onProgress?.Invoke(new PipelineStageProgress("validate", result.Message, null));
            return result;
        }

        // Build DSD JSON in memory and validate against the DSD 1.5 schema and the complete item set.
        // MCM/Interface items are written to Interface/Translations and validated by the exporter instead.
        var dsdItems = items.Where(i => !i.IsMcm).ToList();
        var mcmCount = items.Count - dsdItems.Count;
        DsdValidationResult validation = new();
        try
        {
            if (dsdItems.Count > 0)
            {
                var entries = DsdJsonWriter.CreateEntries(dsdItems);
                var bytes = DsdJsonWriter.SerializeToUtf8Bytes(entries);
                validation = DsdValidator.ValidateBytes(bytes, plugin.FileName, dsdItems);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            result.Complete = false;
            result.Message = "DSD JSON 生成失败：" + ex.Message;
            result.Errors.Add(result.Message);
            return result;
        }

        if (dsdItems.Count > 0 && !validation.IsValid)
        {
            result.Complete = false;
            result.Errors.AddRange(validation.Errors);
            result.Message = "DSD JSON 校验失败：" + string.Join("；", validation.Errors.Take(4));
            onProgress?.Invoke(new PipelineStageProgress("validate", result.Message, null));
            return result;
        }

        result.Complete = true;
        var mcmSummary = mcmCount > 0 ? $"（DSD {dsdItems.Count} 条 + MCM {mcmCount} 条）" : "";
        if (!autoExport)
        {
            result.Message = $"翻译与校验完成：共 {items.Count} 条{mcmSummary}，点击“导出 MO2 Mod”生成可安装压缩包。";
            onProgress?.Invoke(new PipelineStageProgress("validate", result.Message, 0.96));
            return result;
        }

        onProgress?.Invoke(new PipelineStageProgress("export", "正在生成 MO2 Mod 文件夹与 ZIP 压缩包…", 0.97));
        try
        {
            var export = await Task.Run(() => _exporter.Export(plugin, items, settings.OutputDirectory, extractionWarnings, settings.StrictTokens, ct), ct).ConfigureAwait(false);
            result.Exported = true;
            result.Export = export;
            var exportDetail = $"DSD {export.EntryCount} 条" + (export.McmEntryCount > 0 ? $" + MCM {export.McmEntryCount} 条" : "");
            result.Message = $"汉化完成并已导出：{export.ModName}.zip（{exportDetail}）";
            onProgress?.Invoke(new PipelineStageProgress("export", result.Message, 1));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            result.Exported = false;
            result.Errors.Add("导出失败：" + ex.Message);
            result.Message = "翻译与 JSON 校验已完成，但写入输出目录失败：" + ex.Message + " 请检查输出目录权限或磁盘空间后重试导出。";
            onProgress?.Invoke(new PipelineStageProgress("export", result.Message, null));
        }
        return result;
    }

    public ExportResult ExportNow(
        PluginInfo plugin,
        IReadOnlyList<TranslationItem> items,
        IReadOnlyList<string> extractionWarnings,
        AppSettings settings,
        CancellationToken ct = default)
    {
        return _exporter.Export(plugin, items, settings.OutputDirectory, extractionWarnings, settings.StrictTokens, ct);
    }

    public string InstallToMo2(ExportResult export, string mo2ModsDirectory, bool overwrite) => _exporter.InstallToMo2(export, mo2ModsDirectory, overwrite);
}
