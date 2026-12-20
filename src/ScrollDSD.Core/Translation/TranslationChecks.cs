using ScrollDSD.Core.Models;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Translation;

/// <summary>Completeness and quality checks applied to model output and to the final translation set.</summary>
public static class TranslationChecks
{
    /// <summary>Items that contain no translatable text (only numbers, symbols, placeholders or internal IDs) are copied through untouched.</summary>
    public static bool TryClassifySkipped(TranslationItem item)
    {
        if (!TextUtil.NeedsTranslation(item.Original))
        {
            item.Translation = item.Original;
            item.Source = TranslationSource.NoText;
            item.State = TranslationState.Skipped;
            item.Error = null;
            item.Warnings = new List<string>();
            item.RefreshComputed();
            return true;
        }
        return false;
    }

    /// <summary>Strict checks for a single LLM translation; any returned error triggers a retry.</summary>
    public static List<string> CheckModelOutput(string source, string? target, bool strictTokens = true, bool singleLine = false)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(target))
        {
            errors.Add("模型返回了空译文");
            return errors;
        }
        // Compare trimmed text: models routinely drop insignificant leading/trailing blank lines and the
        // writer trims outer whitespace anyway, so trailing newlines must not trigger false "structure" errors.
        var t = TextUtil.NormalizeNewlines(target).Trim();
        var s = TextUtil.NormalizeNewlines(source).Trim();
        if (singleLine && t.Contains('\n'))
        {
            errors.Add("MCM/Interface 译文必须是单行文本，不能包含实际换行（换行请保留字面量 \\n）");
        }
        if (TextUtil.NeedsTranslation(source))
        {
            if (t == s) errors.Add("译文与原文相同，模型可能未执行翻译");
            if (!TextUtil.HasCjk(t)) errors.Add("译文未包含中文");
            if (t.Length < Math.Max(2, s.Length * 0.12) && s.Length > 24)
                errors.Add("译文明显过短，可能被截断");
        }
        if (strictTokens)
        {
            var mismatch = TextUtil.DescribeTokenMismatch(s, t);
            if (mismatch != null) errors.Add("标签或占位符不一致：" + mismatch);
            if (s.Contains('\n') && !t.Contains('\n')) errors.Add("原文含换行，译文中没有换行");
            if (s.Contains("\n\n") && !t.Contains("\n\n")) errors.Add("原文含段落空行，译文未保留段落结构");
        }
        return errors;
    }

    /// <summary>
    /// MCM/Interface values are stored on one line, so a line break inside a value must be the two characters
    /// '\' + 'n'. Models sometimes emit real newlines for source text containing literal "\n"; convert those back
    /// when doing so produces a valid single-line translation.
    /// </summary>
    public static string? NormalizeMcmOutput(string source, string? target, bool strictTokens = true)
    {
        if (target == null) return null;
        var t = TextUtil.NormalizeNewlines(target).Trim();
        if (!t.Contains('\n')) return t;
        var converted = t.Replace("\n", "\\n").Trim();
        return CheckModelOutput(source, converted, strictTokens, singleLine: true).Count == 0 ? converted : t;
    }

    /// <summary>Non-blocking review warnings for the final translation set.</summary>
    public static List<string> ComputeWarnings(string source, string? target, bool strictTokens = true)
    {
        var warnings = new List<string>();
        if (string.IsNullOrEmpty(target)) return warnings;
        var s = TextUtil.NormalizeNewlines(source).Trim();
        var t = TextUtil.NormalizeNewlines(target).Trim();
        if (TextUtil.NeedsTranslation(source))
        {
            if (t == s) warnings.Add("译文与原文相同");
            if (!TextUtil.HasCjk(t)) warnings.Add("译文未包含中文");
            if (s.Length > 40 && t.Length < s.Length * 0.15) warnings.Add("译文明显偏短，请确认未截断");
            if (t.Length > s.Length * 7 + 40) warnings.Add("译文异常偏长，请确认没有重复或解释性内容");
        }
        if (strictTokens)
        {
            var mismatch = TextUtil.DescribeTokenMismatch(s, t);
            if (mismatch != null) warnings.Add("标签/占位符差异：" + mismatch);
            if (s.Contains('\n') && !t.Contains('\n')) warnings.Add("原文含换行，译文未保留换行");
        }
        return warnings;
    }

    /// <summary>Recomputes warnings/errors for a finished item and updates its state.</summary>
    public static void FinalizeItem(TranslationItem item, bool strictTokens = true)
    {
        if (item.Source == TranslationSource.NoText)
        {
            item.Error = null;
            if (string.IsNullOrEmpty(item.Translation)) item.Translation = item.Original;
            item.Warnings = new List<string>();
            item.State = TranslationState.Skipped;
            item.RefreshComputed();
            return;
        }
        if (item.Source == TranslationSource.Pending || string.IsNullOrEmpty(item.Translation))
        {
            // Keep the detailed error from the translation service when there is one, so the user can
            // see why a specific entry failed (missing id, tag mismatch, timeout…) instead of a generic message.
            item.Warnings = new List<string>();
            if (string.IsNullOrEmpty(item.Error)) item.Error = "尚未完成翻译";
            item.State = TranslationState.Error;
            item.RefreshComputed();
            return;
        }
        if (item.IsMcm && TextUtil.NormalizeNewlines(item.Translation).Contains('\n'))
        {
            item.Error = "MCM/Interface 译文必须是单行文本，不能包含实际换行（换行请保留字面量 \\n）";
            item.Warnings = new List<string>();
            item.State = TranslationState.Error;
            item.RefreshComputed();
            return;
        }
        item.Error = null;
        var warnings = ComputeWarnings(item.Original, item.Translation, strictTokens);
        item.Warnings = warnings;
        item.State = warnings.Count > 0 ? TranslationState.Warning : TranslationState.Translated;
        item.RefreshComputed();
    }

    public static PipelineCounts Count(IEnumerable<TranslationItem> items)
    {
        var counts = new PipelineCounts();
        foreach (var item in items)
        {
            counts.Total++;
            switch (item.Source)
            {
                case TranslationSource.Dictionary: counts.DictHits++; break;
                case TranslationSource.Model: counts.ModelItems++; break;
                case TranslationSource.NoText: counts.Skipped++; break;
                case TranslationSource.Manual: counts.Manual++; break;
                case TranslationSource.Pending: counts.Pending++; break;
            }
            if (item.State == TranslationState.Error || !string.IsNullOrEmpty(item.Error)) counts.Errors++;
            else if (item.Warnings.Count > 0 || item.State == TranslationState.Warning) counts.Warnings++;
        }
        return counts;
    }
}
