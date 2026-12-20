using ScrollDSD.Core.Models;
using ScrollDSD.Core.Termbase;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Translation;

public readonly record struct TranslationProgress(int Completed, int Total, string Message);

/// <summary>Orchestrates batching, local-LLM calls, strict output checks and per-item retries.</summary>
public sealed class TranslationService
{
    private readonly LlmClient _client;

    public TranslationService(LlmClient? client = null)
    {
        _client = client ?? new LlmClient();
    }

    public async Task TranslateAsync(
        IReadOnlyList<TranslationItem> items,
        LlmOptions options,
        TermbaseIndex index,
        bool strictTokens,
        Action<TranslationProgress>? progress,
        CancellationToken ct,
        TranslationMemoryService? memory = null,
        string? memoryScope = null,
        string? pluginSha = null)
    {
        var pending = items.Where(i => i.Source == TranslationSource.Pending).ToList();
        if (pending.Count == 0) return;
        var memoryEnabled = memory != null && !string.IsNullOrEmpty(memoryScope);

        foreach (var item in pending)
        {
            item.Glossary = index.FindGlossary(item.Original).Select(g => new GlossaryHit { Source = g.Source, Target = g.Target, SourceName = g.SourceName }).ToList();
            item.Error = null;
            item.State = TranslationState.Pending;
            item.RefreshComputed();
        }

        // Phase 1: translate short names/labels first, so their translations become the terminology anchors for
        // the rest of this plugin. Phase 2 groups remaining items by MCM page/key prefix (DSD items keep record order).
        var batchSize = Math.Clamp(options.BatchSize, 1, 30);
        var anchorItems = pending.Where(IsAnchorItem).ToList();
        var restItems = pending.Where(i => !IsAnchorItem(i)).ToList();
        var anchorBatches = anchorItems.Count > 0 ? BuildBatches(OrderItemsForBatching(anchorItems), batchSize) : new List<List<TranslationItem>>();
        var restBatches = restItems.Count > 0 ? BuildBatches(OrderItemsForBatching(restItems), batchSize) : new List<List<TranslationItem>>();
        var batches = anchorBatches.Concat(restBatches).ToList();
        var anchorBatchCount = anchorBatches.Count;
        var completed = 0;
        try
        {
        for (var bi = 0; bi < batches.Count; bi++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = batches[bi];
            var phaseMessage = anchorBatchCount > 0 && restBatches.Count > 0 && bi < anchorBatchCount
                ? $"正在翻译名称/菜单标签（确定本 Mod 术语基准）：第 {bi + 1}/{batches.Count} 批，共 {batch.Count} 条…"
                : $"正在调用本地模型：第 {bi + 1}/{batches.Count} 批，共 {batch.Count} 条…";
            progress?.Invoke(new TranslationProgress(completed, pending.Count, phaseMessage));
            foreach (var item in batch)
            {
                item.State = TranslationState.Translating;
                item.Error = null;
                item.RefreshComputed();
            }

            // Cross-batch terminology memory: inject only remembered terms that actually occur in this batch's source text.
            var memoryHints = memoryEnabled ? BuildMemoryHints(memory!, memoryScope!, batch) : null;
            ParsedResponse? batchResponse = null;
            Dictionary<int, string>? map = null;
            LlmException? batchFailure = null;
            try
            {
                batchResponse = await RequestBatchWithRetriesAsync(batch, options, strictTokens, ct, memoryHints).ConfigureAwait(false);
                map = batchResponse.Translations;
            }
            catch (OperationCanceledException)
            {
                ResetTranslating(batch);
                throw;
            }
            catch (LlmException ex)
            {
                batchFailure = ex;
            }
            var discoveredTerms = new List<ParsedTerm>();
            if (batchResponse != null) discoveredTerms.AddRange(batchResponse.Terms);

            if (batchFailure != null && batchFailure.Kind != LlmErrorKind.Format)
            {
                // Connection/configuration/HTTP failures will not be fixed by per-item retries; fail the batch and stop.
                foreach (var item in batch)
                {
                    item.State = TranslationState.Error;
                    item.Error = batchFailure.Message;
                    item.RefreshComputed();
                }
                throw batchFailure;
            }

            foreach (var item in batch)
            {
                ct.ThrowIfCancellationRequested();
                if (map != null && map.TryGetValue(item.Id, out var raw))
                {
                    var candidate = PrepareCandidate(item, raw, strictTokens);
                    if (TryAccept(item, candidate, strictTokens, out _))
                    {
                        ApplyModelSuccess(item, candidate!, options);
                        continue;
                    }
                }

                // Missing, malformed or flagged output: retry this single item with a focused request.
                var itemMemoryHints = memoryEnabled ? BuildMemoryHints(memory!, memoryScope!, new[] { item }) : null;
                var ok = await TryTranslateSingleAsync(item, options, strictTokens, batchFailure?.Message, ct, itemMemoryHints, discoveredTerms).ConfigureAwait(false);
                if (!ok)
                {
                    item.State = TranslationState.Error;
                    item.RefreshComputed();
                }
                else
                {
                    item.Source = TranslationSource.Model;
                }
            }

            if (anchorBatchCount > 0 && bi == anchorBatchCount - 1)
            {
                UnifyDuplicateAnchors(anchorItems);
            }
            if (memoryEnabled)
            {
                RecordTermsFromBatch(memory!, memoryScope!, pluginSha, batch, discoveredTerms, index);
            }
            completed += batch.Count;
            progress?.Invoke(new TranslationProgress(completed, pending.Count, $"已完成 {completed}/{pending.Count} 条…"));
        }
        }
        catch (OperationCanceledException)
        {
            foreach (var item in pending.Where(i => i.State == TranslationState.Translating))
            {
                item.State = TranslationState.Pending;
                item.RefreshComputed();
            }
            throw;
        }
    }

    private static void ResetTranslating(List<TranslationItem> batch)
    {
        foreach (var item in batch)
        {
            if (item.State == TranslationState.Translating)
            {
                item.State = TranslationState.Pending;
                item.RefreshComputed();
            }
        }
    }

    private async Task<ParsedResponse> RequestBatchWithRetriesAsync(List<TranslationItem> batch, LlmOptions options, bool strictTokens, CancellationToken ct,
        IReadOnlyList<GlossaryMatch>? memoryHints = null)
    {
        var glossary = batch.SelectMany(i => i.Glossary)
            .GroupBy(g => g.Source, StringComparer.Ordinal)
            .Select(g => g.First())
            .Select(g => new GlossaryMatch { Source = g.Source, Target = g.Target, SourceName = g.SourceName })
            .Take(32)
            .ToList();
        var requestItems = batch.Select(i => new TranslationRequestItem
        {
            Id = i.Id, Type = i.TypeKey, EditorId = i.EditorId, Text = i.Original,
            Hint = PromptBuilder.DescribeItemHint(i.TypeKey, i.EditorId, i.IsMcm),
        }).ToList();
        var system = PromptBuilder.BuildSystemPrompt(options);
        var user = PromptBuilder.BuildUserPrompt(requestItems, glossary, options.ModContext, memoryHints, batch.FirstOrDefault()?.OwnerPlugin);
        var expected = batch.Select(i => i.Id).ToList();
        string lastError = "模型调用失败";
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = await _client.ChatAsync(options, system, user, ct).ConfigureAwait(false);
                return ResponseParser.ParseResponse(raw, expected);
            }
            catch (OperationCanceledException) { throw; }
            catch (LlmException ex) when (ex.Kind is LlmErrorKind.Connection or LlmErrorKind.Timeout or LlmErrorKind.Configuration)
            {
                lastError = ex.Message;
                throw;
            }
            catch (Exception ex) when (ex is LlmException or FormatException)
            {
                lastError = ex.Message;
                if (attempt < 2) await Task.Delay(350, ct).ConfigureAwait(false);
            }
        }
        throw new LlmException(LlmErrorKind.Format, lastError);
    }

    private async Task<bool> TryTranslateSingleAsync(TranslationItem item, LlmOptions options, bool strictTokens, string? priorFailure, CancellationToken ct,
        IReadOnlyList<GlossaryMatch>? memoryHints = null, List<ParsedTerm>? discoveredTerms = null)
    {
        var glossary = item.Glossary.Select(g => new GlossaryMatch { Source = g.Source, Target = g.Target, SourceName = g.SourceName }).ToList();
        var requestItems = new List<TranslationRequestItem>
        {
            new() { Id = item.Id, Type = item.TypeKey, EditorId = item.EditorId, Text = item.Original, Hint = PromptBuilder.DescribeItemHint(item.TypeKey, item.EditorId, item.IsMcm) },
        };
        var system = PromptBuilder.BuildSystemPrompt(options);
        var maxAttempts = glossary.Count > 0 ? 3 : 2;
        string? lastError = priorFailure;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // Last resort: heuristic glossary hints can conflict with a short UI label (for example a common noun
            // whose dictionary gloss does not fit the phrase), making the model echo the source. Retry once
            // without hints rather than leaving the item failed.
            var glossarySkipped = attempt == 3 && glossary.Count > 0;
            var user = PromptBuilder.BuildUserPrompt(requestItems, glossarySkipped ? Array.Empty<GlossaryMatch>() : glossary, options.ModContext, memoryHints, item.OwnerPlugin);
            try
            {
                var raw = await _client.ChatAsync(options, system, user, ct).ConfigureAwait(false);
                var response = ResponseParser.ParseResponse(raw, new[] { item.Id });
                var map = response.Translations;
                if (map.TryGetValue(item.Id, out var candidate))
                {
                    var prepared = PrepareCandidate(item, candidate, strictTokens);
                    if (TryAccept(item, prepared, strictTokens, out var error))
                    {
                        ApplyModelSuccess(item, prepared!, options, glossarySkipped);
                        if (discoveredTerms != null) discoveredTerms.AddRange(response.Terms);
                        return true;
                    }
                }
                if (map.TryGetValue(item.Id, out var rejected)) lastError = string.Join("；", TranslationChecks.CheckModelOutput(item.Original, PrepareCandidate(item, rejected, strictTokens), strictTokens, item.IsMcm));
                else lastError = "模型响应中缺少该条目的译文";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is LlmException or FormatException)
            {
                lastError = ex.Message;
                if (ex is LlmException { Kind: LlmErrorKind.Configuration }) break;
            }
            if (attempt < maxAttempts) await Task.Delay(250, ct).ConfigureAwait(false);
        }
        item.Error = "模型单条重试后仍未通过校验：" + (lastError ?? "未知错误");
        item.State = TranslationState.Error;
        item.RefreshComputed();
        return false;
    }

    private static List<GlossaryMatch>? BuildMemoryHints(TranslationMemoryService memory, string scopeKey, IReadOnlyList<TranslationItem> batch)
    {
        var hints = memory.FindRelevant(scopeKey, batch.Select(i => i.Original));
        if (hints.Count == 0) return null;
        // Don't duplicate a term already hinted by the termbase glossary in the memory section.
        var glossarySources = new HashSet<string>(batch.SelectMany(i => i.Glossary).Select(g => g.Source.Trim()), StringComparer.OrdinalIgnoreCase);
        hints = hints.Where(h => !glossarySources.Contains(h.Source.Trim())).ToList();
        return hints.Count > 0 ? hints : null;
    }

    private static void RecordTermsFromBatch(TranslationMemoryService memory, string scopeKey, string? pluginSha,
        IReadOnlyList<TranslationItem> batch, IReadOnlyList<ParsedTerm> modelTerms, TermbaseIndex index)
    {
        var accepted = batch.Where(i => i.Source == TranslationSource.Model && i.State != TranslationState.Error && !string.IsNullOrEmpty(i.Translation)).ToList();
        if (accepted.Count == 0) return;
        var candidates = new List<MemoryTerm>();
        foreach (var item in accepted)
        {
            if (TranslationMemoryService.IsNameFieldType(item.TypeKey))
                candidates.Add(new MemoryTerm { Source = item.Original.Trim(), Target = item.Translation!.Trim(), Kind = "name" });
            else if (IsMcmLabelItem(item))
                candidates.Add(new MemoryTerm { Source = item.Original.Trim(), Target = item.Translation!.Trim(), Kind = "mcm-label" });
        }
        foreach (var term in modelTerms)
        {
            candidates.Add(new MemoryTerm { Source = term.Source, Target = term.Target, Kind = "model" });
        }
        var validated = ValidateMemoryCandidates(candidates, accepted, index);
        if (validated.Count > 0) memory.RecordTerms(scopeKey, scopeKey, pluginSha, validated);
    }

    private static List<MemoryTerm> ValidateMemoryCandidates(IEnumerable<MemoryTerm> candidates, IReadOnlyList<TranslationItem> accepted, TermbaseIndex index)
    {
        var result = new List<MemoryTerm>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            var source = (candidate.Source ?? string.Empty).Trim();
            var target = (candidate.Target ?? string.Empty).Trim();
            if (source.Length < 2 || source.Length > 60 || target.Length == 0 || target.Length > 80) continue;
            if (source.Contains('\n') || source.Contains('\r') || target.Contains('\n') || target.Contains('\r')) continue;
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) continue;
            if (!TextUtil.HasCjk(target)) continue;
            if (!TextUtil.NeedsTranslation(source)) continue;
            // Terms already covered by an exact dictionary/manual entry never need memory.
            if (index.Lookup(source) != null) continue;
            // Do not remember generic single words that appear lowercase in dictionary prose (Fury, Fall, Attack...),
            // except short MCM labels/option names (e.g. Parry, Stun, Tackle) that are deliberately UI terminology anchors.
            if (!string.Equals(candidate.Kind, "mcm-label", StringComparison.OrdinalIgnoreCase)
                && !source.Any(char.IsWhiteSpace) && index.IsCommonWord(source)) continue;
            // The claimed source and target must both actually appear in the same accepted translation pair.
            var evidenced = accepted.Any(i => !string.IsNullOrEmpty(i.Translation)
                && i.Original.Contains(source, StringComparison.OrdinalIgnoreCase)
                && i.Translation!.Contains(target, StringComparison.Ordinal));
            if (!evidenced) continue;
            if (!seen.Add(source)) continue;
            result.Add(new MemoryTerm { Source = source, Target = target, Kind = string.IsNullOrWhiteSpace(candidate.Kind) ? "model" : candidate.Kind, Confirmed = 1 });
        }
        return result;
    }

    /// <summary>Short MCM labels (page/header/option/toggle titles, state labels) used as terminology anchors.</summary>
    private static bool IsMcmLabelItem(TranslationItem item)
    {
        if (!item.IsMcm) return false;
        var key = item.McmKey ?? item.EditorId ?? string.Empty;
        if (key.Length == 0) return false;
        if (key.Contains("Help", StringComparison.OrdinalIgnoreCase)) return false;
        if (key.EndsWith("_ValueText", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_InfoText", StringComparison.OrdinalIgnoreCase)) return false;
        var text = item.Original.Trim();
        if (text.Length == 0 || text.Length > 48 || text.Contains('\n') || text.Contains('\r')) return false;
        if (key.EndsWith("_Page_Text", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_Header_Text", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_OptionText", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_Text", StringComparison.OrdinalIgnoreCase))
            return true;
        // Keys without the usual suffix convention (e.g. $SU_PageMain, $SU_OK): short label-like values only.
        if (text.Length > 24) return false;
        if (text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?')) return false;
        var wordCount = TextUtil.TokenizeWords(text).Count;
        return wordCount > 0 && wordCount <= 4;
    }

    private static bool IsAnchorItem(TranslationItem item)
        => item.IsMcm
            ? IsMcmLabelItem(item)
            : TranslationMemoryService.IsNameFieldType(item.TypeKey)
              && item.Original.Trim().Length is >= 2 and <= 60
              && !item.Original.Contains('\n');

    private static string McmBucket(TranslationItem item)
    {
        var key = (item.McmKey ?? item.EditorId ?? string.Empty).Trim();
        if (key.StartsWith('$')) key = key[1..];
        var parts = key.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3) return parts[0] + "_" + parts[1];
        return key.Length > 0 ? key : "$MCM";
    }

    /// <summary>DSD items keep record order; MCM items are grouped by section/key prefix so related labels and help texts stay together.</summary>
    private static List<TranslationItem> OrderItemsForBatching(IReadOnlyList<TranslationItem> items)
    {
        var ordered = new List<TranslationItem>(items.Count);
        ordered.AddRange(items.Where(i => !i.IsMcm));
        var mcm = items.Where(i => i.IsMcm).ToList();
        if (mcm.Count == 0) return ordered;
        var buckets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in mcm)
        {
            var b = McmBucket(item);
            if (seen.Add(b)) buckets.Add(b);
        }
        foreach (var bucket in buckets)
        {
            ordered.AddRange(mcm.Where(i => string.Equals(McmBucket(i), bucket, StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.RecordOrder));
        }
        return ordered;
    }

    /// <summary>Identical source labels (e.g. "Timed Block" on two pages) must receive the same translation.</summary>
    private static void UnifyDuplicateAnchors(IReadOnlyList<TranslationItem> anchors)
    {
        var groups = anchors
            .Where(i => i.Source is TranslationSource.Model or TranslationSource.Dictionary or TranslationSource.Manual && !string.IsNullOrEmpty(i.Translation))
            .GroupBy(i => TextUtil.NormalizeExactKey(i.Original), StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var list = group.ToList();
            if (list.Count < 2) continue;
            if (list.Select(i => i.Translation!).Distinct(StringComparer.Ordinal).Count() <= 1) continue;
            if (list.Count(i => i.Source == TranslationSource.Manual) > 1) continue; // leave conflicting manual edits alone
            var winner = list.OrderBy(i => i.Source switch
            {
                TranslationSource.Manual => 0,
                TranslationSource.Dictionary => 1,
                _ => 2,
            }).ThenBy(i => i.RecordOrder).First();
            foreach (var item in list)
            {
                if (ReferenceEquals(item, winner)) continue;
                if (item.Source == TranslationSource.Manual) continue;
                item.Translation = winner.Translation;
                if (item.Source == TranslationSource.Model)
                    item.MatchDetail = (item.MatchDetail ?? "本地模型") + " · 已与其他同原文标签统一";
                item.RefreshComputed();
            }
        }
    }

    private static string? PrepareCandidate(TranslationItem item, string? raw, bool strictTokens)
    {
        if (raw == null) return null;
        var candidate = TextUtil.NormalizeNewlines(raw).Trim();
        return item.IsMcm ? TranslationChecks.NormalizeMcmOutput(item.Original, candidate, strictTokens) : candidate;
    }

    private static bool TryAccept(TranslationItem item, string? raw, bool strictTokens, out List<string> errors)
    {
        var candidate = raw == null ? null : TextUtil.NormalizeNewlines(raw).Trim();
        errors = TranslationChecks.CheckModelOutput(item.Original, candidate, strictTokens, item.IsMcm);
        return errors.Count == 0;
    }

    private static void ApplyModelSuccess(TranslationItem item, string raw, LlmOptions options, bool glossarySkipped = false)
    {
        item.Translation = TextUtil.NormalizeNewlines(raw).Trim();
        item.Source = TranslationSource.Model;
        item.TranslatorLabel = null;
        item.MatchDetail = glossarySkipped
            ? $"本地模型 {options.Model} · 术语提示未生效，已不带术语提示重试"
            : item.Glossary.Count > 0
                ? $"本地模型 {options.Model} · 术语提示 {item.Glossary.Count} 项"
                : $"本地模型 {options.Model}";
        item.Error = null;
        item.Warnings = new List<string>();
        item.State = TranslationState.Translated;
        item.RefreshComputed();
    }

    internal static List<List<TranslationItem>> BuildBatches(IReadOnlyList<TranslationItem> items, int batchSize)
    {
        var batches = new List<List<TranslationItem>>();
        var current = new List<TranslationItem>();
        var chars = 0;
        void Flush()
        {
            if (current.Count > 0) { batches.Add(current); current = new List<TranslationItem>(); chars = 0; }
        }
        foreach (var item in items)
        {
            var len = item.Original.Length;
            var isLong = len > 1200 || item.Original.Count(c => c == '\n') > 6;
            if (isLong)
            {
                Flush();
                batches.Add(new List<TranslationItem> { item });
                continue;
            }
            if (current.Count > 0 && (current.Count >= batchSize || chars + len > 3200)) Flush();
            current.Add(item);
            chars += len;
        }
        Flush();
        return batches;
    }
}
