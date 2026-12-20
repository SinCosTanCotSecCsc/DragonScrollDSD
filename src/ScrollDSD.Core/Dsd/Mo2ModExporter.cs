using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ScrollDSD.Core.Mcm;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Translation;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Dsd;

/// <summary>Builds a ready-to-install MO2 mod folder and zip archive for DSD and optional MCM/Interface translations.</summary>
public sealed class Mo2ModExporter
{
    public const string DsdSubDirectory = "SKSE/Plugins/DynamicStringDistributor";

    public ExportResult Export(
        PluginInfo plugin,
        IReadOnlyList<TranslationItem> items,
        string outputDirectory,
        IReadOnlyList<string>? extractionWarnings = null,
        bool strictTokens = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)) throw new ArgumentException("输出目录为空。", nameof(outputDirectory));
        var dsdItems = items.Where(i => !i.IsMcm).ToList();
        var mcmItems = items.Where(i => i.IsMcm).ToList();
        if (dsdItems.Count == 0 && mcmItems.Count == 0) throw new InvalidOperationException("没有可导出的条目。");

        // 1. Final completeness validation on the in-memory items (DSD fields and MCM/Interface text).
        var pendingOrFailed = items.Where(i => i.Source == TranslationSource.Pending || i.State == TranslationState.Error || string.IsNullOrEmpty(i.Translation)).ToList();
        if (pendingOrFailed.Count > 0)
        {
            var sample = string.Join("、", pendingOrFailed.Take(3).Select(i => i.IsMcm ? $"MCM {i.McmKey}" : $"{i.FormId} {i.TypeKey}"));
            throw new InvalidOperationException($"翻译不完整：仍有 {pendingOrFailed.Count} 条未完成（例如 {sample}）。请重试失败项或人工补全后再导出。");
        }

        var dsdCounts = TranslationChecks.Count(dsdItems);
        var mcmCounts = TranslationChecks.Count(mcmItems);
        List<DsdEntry> entries = new();
        byte[]? jsonBytes = null;
        DsdValidationResult? memoryValidation = null;
        if (dsdItems.Count > 0)
        {
            entries = DsdJsonWriter.CreateEntries(dsdItems);
            jsonBytes = DsdJsonWriter.SerializeToUtf8Bytes(entries);
            memoryValidation = DsdValidator.ValidateBytes(jsonBytes, plugin.FileName, dsdItems);
            if (!memoryValidation.IsValid)
                throw new InvalidOperationException("生成的 DSD JSON 未通过校验：\n" + string.Join("\n", memoryValidation.Errors.Take(8)));
        }

        // MCM/Interface translation file: rebuild the original file with translated values in place.
        McmTranslationFile? mcmSource = null;
        byte[]? mcmBytes = null;
        Dictionary<int, string>? mcmMap = null;
        var mcmRelative = string.Empty;
        if (mcmItems.Count > 0)
        {
            mcmSource = McmTranslationFile.Find(plugin.FilePath)
                ?? throw new InvalidOperationException("找不到 MCM/Interface 翻译源文件（Interface/Translations/<插件>_English.txt），无法导出。请重新选择 Mod 文件夹中的插件后再试。");
            var recordedRelative = mcmItems[0].McmRelativePath ?? string.Empty;
            if (!string.Equals(mcmSource.RelativePath, recordedRelative, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MCM/Interface 翻译源文件与条目记录不一致，请重新运行汉化。");
            mcmMap = new Dictionary<int, string>();
            foreach (var item in mcmItems)
            {
                if (!item.McmLineIndex.HasValue) throw new InvalidOperationException("MCM 条目缺少行号信息，无法导出。");
                mcmMap[item.McmLineIndex.Value] = item.Translation ?? string.Empty;
            }
            mcmBytes = mcmSource.BuildTranslatedBytes(mcmMap);
            var mcmErrors = mcmSource.ValidateTranslatedBytes(mcmBytes, mcmMap);
            if (mcmErrors.Count > 0)
                throw new InvalidDataException("生成的 MCM/Interface 翻译文件未通过校验：" + string.Join("；", mcmErrors.Take(5)));
            mcmRelative = mcmSource.RelativePath;
        }

        // 2. Stage the mod directory and zip, then atomically replace previous outputs.
        var outputRoot = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputRoot);
        var modName = TextUtil.SanitizeFileName("DSD_CHS_" + plugin.Stem);
        var finalFolder = Path.Combine(outputRoot, modName);
        var finalZip = Path.Combine(outputRoot, modName + ".zip");
        var token = Guid.NewGuid().ToString("N");
        var stagingFolder = Path.Combine(outputRoot, "." + modName + ".staging-" + token);
        var tempZip = Path.Combine(outputRoot, "." + modName + ".zip-" + token + ".tmp");
        var jsonFileName = plugin.Stem + "_CHS.json";
        var relativeJson = jsonBytes != null ? $"{DsdSubDirectory}/{plugin.FileName}/{jsonFileName}" : string.Empty;
        var jsonFolder = Path.Combine(stagingFolder, "SKSE", "Plugins", "DynamicStringDistributor", plugin.FileName);
        var jsonPathInStage = Path.Combine(jsonFolder, jsonFileName);
        var readmeName = "README_汉化说明.txt";
        var metaName = "meta.ini";

        try
        {
            if (jsonBytes != null)
            {
                Directory.CreateDirectory(jsonFolder);
                File.WriteAllBytes(jsonPathInStage, jsonBytes);
            }
            if (mcmBytes != null && mcmSource != null)
            {
                var mcmPathInStage = Path.Combine(stagingFolder, mcmSource.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(mcmPathInStage)!);
                File.WriteAllBytes(mcmPathInStage, mcmBytes);
            }

            var readme = BuildReadme(plugin, entries.Count, dsdCounts, jsonFileName, jsonBytes, extractionWarnings, strictTokens,
                memoryValidation?.Warnings ?? new List<string>(), mcmSource, mcmItems.Count, mcmCounts, mcmBytes);
            File.WriteAllText(Path.Combine(stagingFolder, readmeName), readme, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Path.Combine(stagingFolder, metaName), BuildMetaIni(plugin, entries.Count, strictTokens, mcmSource, mcmItems.Count), new UTF8Encoding(false));

            using (var zipStream = new FileStream(tempZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                if (jsonBytes != null) AddZipEntry(archive, stagingFolder, jsonPathInStage, relativeJson);
                if (mcmBytes != null && mcmSource != null)
                    AddZipEntry(archive, stagingFolder, Path.Combine(stagingFolder, mcmSource.RelativePath.Replace('/', Path.DirectorySeparatorChar)), mcmSource.RelativePath);
                AddZipEntry(archive, stagingFolder, Path.Combine(stagingFolder, readmeName), readmeName);
                AddZipEntry(archive, stagingFolder, Path.Combine(stagingFolder, metaName), metaName);
            }

            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(finalFolder)) Directory.Delete(finalFolder, recursive: true);
            Directory.Move(stagingFolder, finalFolder);
            File.Move(tempZip, finalZip, overwrite: true);

            // 3. Re-read everything from disk and verify JSON + MCM file + zip integrity.
            var finalJsonPath = string.Empty;
            if (jsonBytes != null)
            {
                finalJsonPath = Path.Combine(finalFolder, "SKSE", "Plugins", "DynamicStringDistributor", plugin.FileName, jsonFileName);
                var diskBytes = File.ReadAllBytes(finalJsonPath);
                var diskValidation = DsdValidator.ValidateBytes(diskBytes, plugin.FileName, dsdItems);
                if (!diskValidation.IsValid)
                    throw new InvalidDataException("写入磁盘后的 DSD JSON 未通过复验：" + string.Join("；", diskValidation.Errors.Take(5)));
            }

            var finalMcmPath = string.Empty;
            if (mcmBytes != null && mcmSource != null && mcmMap != null)
            {
                finalMcmPath = Path.Combine(finalFolder, mcmSource.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                var diskMcm = File.ReadAllBytes(finalMcmPath);
                var diskErrors = mcmSource.ValidateTranslatedBytes(diskMcm, mcmMap);
                if (diskErrors.Count > 0)
                    throw new InvalidDataException("写入磁盘后的 MCM/Interface 翻译文件未通过复验：" + string.Join("；", diskErrors.Take(5)));
            }

            using (var zip = ZipFile.OpenRead(finalZip))
            {
                if (jsonBytes != null)
                {
                    var jsonEntry = zip.GetEntry(relativeJson);
                    if (jsonEntry == null) throw new InvalidDataException("ZIP 中缺少 DSD JSON 文件。");
                    using var stream = jsonEntry.Open();
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    if (!ms.ToArray().AsSpan().SequenceEqual(jsonBytes))
                        throw new InvalidDataException("ZIP 内的 DSD JSON 与磁盘文件不一致。");
                }
                if (mcmBytes != null)
                {
                    var mcmEntry = zip.GetEntry(mcmRelative);
                    if (mcmEntry == null) throw new InvalidDataException("ZIP 中缺少 MCM/Interface 翻译文件。");
                    using var stream = mcmEntry.Open();
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    if (!ms.ToArray().AsSpan().SequenceEqual(mcmBytes))
                        throw new InvalidDataException("ZIP 内的 MCM/Interface 翻译文件与磁盘文件不一致。");
                }
            }

            var result = new ExportResult
            {
                PluginName = plugin.FileName,
                ModName = modName,
                ModFolder = finalFolder,
                ZipPath = finalZip,
                JsonPath = finalJsonPath,
                JsonFileName = jsonBytes != null ? jsonFileName : string.Empty,
                EntryCount = entries.Count,
                JsonSha256 = jsonBytes != null ? Convert.ToHexString(SHA256.HashData(jsonBytes)) : string.Empty,
                McmEntryCount = mcmItems.Count,
                McmPath = finalMcmPath,
                McmRelativePath = mcmRelative,
                McmSha256 = mcmBytes != null ? Convert.ToHexString(SHA256.HashData(mcmBytes)) : string.Empty,
                ZipSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(finalZip))),
                ValidationMessages = (memoryValidation?.Warnings ?? new List<string>()).ToList(),
                ExportedAt = DateTime.Now,
            };
            return result;
        }
        catch
        {
            TryDeleteDirectory(stagingFolder);
            TryDeleteFile(tempZip);
            throw;
        }
    }

    /// <summary>Copies the exported mod folder into MO2's mods directory (optionally replacing an existing copy).</summary>
    public string InstallToMo2(ExportResult result, string mo2ModsDirectory, bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(mo2ModsDirectory)) throw new ArgumentException("未配置 MO2 mods 目录。", nameof(mo2ModsDirectory));
        var modsRoot = Path.GetFullPath(mo2ModsDirectory);
        if (!Directory.Exists(modsRoot)) throw new DirectoryNotFoundException("MO2 mods 目录不存在：" + modsRoot);
        if (string.Equals(Path.GetFullPath(result.ModFolder).TrimEnd(Path.DirectorySeparatorChar), modsRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("输出目录就是 MO2 mods 目录，无需重复安装。");
        var target = Path.Combine(modsRoot, result.ModName);
        if (Directory.Exists(target))
        {
            if (!overwrite) throw new IOException($"MO2 中已存在同名 Mod：{target}");
            Directory.Delete(target, recursive: true);
        }
        CopyDirectory(result.ModFolder, target);
        return target;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
        }
    }

    private static void AddZipEntry(ZipArchive archive, string root, string filePath, string entryName)
    {
        var entry = archive.CreateEntry(entryName.Replace('\\', '/'), CompressionLevel.Optimal);
        using var output = entry.Open();
        using var input = File.OpenRead(filePath);
        input.CopyTo(output);
    }

    private static string BuildMetaIni(PluginInfo plugin, int entryCount, bool strictTokens, McmTranslationFile? mcmSource, int mcmEntryCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[General]");
        sb.AppendLine("modid=0");
        sb.AppendLine("version=1.0.0");
        sb.AppendLine("newestVersion=1.0.0");
        sb.AppendLine("category=0");
        var scope = entryCount > 0 ? $"DSD {entryCount} 条" : "";
        if (mcmEntryCount > 0) scope += (scope.Length > 0 ? " + " : "") + $"MCM/Interface {mcmEntryCount} 条";
        var requirement = entryCount > 0 ? "需要先安装 Dynamic String Distributor。" : "MCM/Interface 翻译文件直接覆盖原 Mod 的英文翻译文件。";
        sb.AppendLine($"notes=龙语译坊自动生成的汉化（{plugin.FileName}，{scope}）。{requirement}");
        sb.AppendLine("installationFile=");
        sb.AppendLine();
        sb.AppendLine("[Generated]");
        sb.AppendLine($"plugin={plugin.FileName}");
        sb.AppendLine($"plugin_sha256={plugin.Sha256}");
        sb.AppendLine($"entries={entryCount}");
        sb.AppendLine($"strict_tokens={strictTokens.ToString().ToLowerInvariant()}");
        if (mcmSource != null && mcmEntryCount > 0)
        {
            sb.AppendLine($"mcm_entries={mcmEntryCount}");
            sb.AppendLine($"mcm_file={mcmSource.RelativePath}");
        }
        sb.AppendLine($"exported_at={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        return sb.ToString();
    }

    private static string BuildReadme(PluginInfo plugin, int entryCount, PipelineCounts counts, string jsonFileName, byte[]? jsonBytes,
        IReadOnlyList<string>? extractionWarnings, bool strictTokens, IReadOnlyCollection<string> validationWarnings,
        McmTranslationFile? mcmSource, int mcmEntryCount, PipelineCounts mcmCounts, byte[]? mcmBytes)
    {
        var hasDsd = jsonBytes != null;
        var hasMcm = mcmSource != null && mcmBytes != null && mcmEntryCount > 0;
        var sb = new StringBuilder();
        sb.AppendLine(hasDsd && hasMcm ? "龙语译坊 · DSD + MCM 中文汉化 Mod" : hasMcm ? "龙语译坊 · MCM / Interface 中文汉化 Mod" : "龙语译坊 · DSD 中文汉化 Mod");
        sb.AppendLine("========================================");
        sb.AppendLine();
        sb.AppendLine($"源插件：{plugin.FileName}");
        sb.AppendLine($"插件类型：{plugin.KindLabel}{(plugin.IsLocalized ? " · 本地化插件" : "")}");
        sb.AppendLine($"插件大小：{TextUtil.FormatByteSize(plugin.FileSize)}");
        sb.AppendLine($"插件 SHA-256：{plugin.Sha256.ToLowerInvariant()}");
        sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("【安装】");
        sb.AppendLine("1. " + (hasDsd ? "确保已安装 Dynamic String Distributor（DSD）及对应版本的 SKSE。" : "本 Mod 不依赖 DSD；请确保已安装 SkyUI（MCM 菜单由 SkyUI 显示）。"));
        sb.AppendLine("2. 在 MO2 中点击“安装 Mod 从压缩包”，选择本 Mod 对应的 ZIP 文件（或直接使用本文件夹）。");
        sb.AppendLine("3. 启用本 Mod，并确保其加载顺序位于原插件之后。");
        sb.AppendLine(hasDsd
            ? "4. 本 Mod 不修改原 ESP/ESM，DSD 文本在运行时替换；移除本 Mod 即可完全恢复。"
            : "4. 本 Mod 不修改原插件，只提供 Interface/Translations 翻译文件；移除本 Mod 即可完全恢复。");
        if (hasMcm)
        {
            sb.AppendLine("5. 本 Mod 附带 Interface/Translations 英文翻译文件的中文版本，同时汉化 SkyUI MCM / Interface 菜单文本；请确保它排在原 Mod 之后（MO2 左侧顺序更靠下）。");
        }
        sb.AppendLine();
        sb.AppendLine("【文件结构】");
        if (hasDsd)
        {
            sb.AppendLine($"  SKSE/Plugins/DynamicStringDistributor/{plugin.FileName}/{jsonFileName}");
            sb.AppendLine($"  DSD 条目数：{entryCount}");
            sb.AppendLine($"  JSON SHA-256：{Convert.ToHexString(SHA256.HashData(jsonBytes!)).ToLowerInvariant()}");
            sb.AppendLine("  JSON 编码：UTF-8（无 BOM），RFC 8259，已通过 DSD 1.5 规范校验");
        }
        else
        {
            sb.AppendLine("  （本插件没有可提取的 DSD 字段，未生成 DSD JSON）");
        }
        if (hasMcm)
        {
            sb.AppendLine($"  {mcmSource!.RelativePath}");
            sb.AppendLine($"  MCM/Interface 条目数：{mcmEntryCount}");
            sb.AppendLine($"  文件编码：{mcmSource.EncodingName}（保留原文件编码、换行与全部键名）");
            sb.AppendLine($"  文件 SHA-256：{Convert.ToHexString(SHA256.HashData(mcmBytes!)).ToLowerInvariant()}");
            sb.AppendLine($"  源翻译文件 SHA-256：{mcmSource.Sha256.ToLowerInvariant()}");
        }
        sb.AppendLine();
        sb.AppendLine("【翻译来源统计】");
        if (hasDsd)
        {
            sb.AppendLine($"  和光词典命中：{counts.DictHits}");
            sb.AppendLine($"  本地模型翻译：{counts.ModelItems}");
            sb.AppendLine($"  人工校对：{counts.Manual}");
            sb.AppendLine($"  无需翻译：{counts.Skipped}");
            sb.AppendLine($"  需复核警告：{counts.Warnings}");
            sb.AppendLine($"  占位符严格校验：{(strictTokens ? "开启" : "关闭")}");
        }
        if (hasMcm)
        {
            sb.AppendLine($"  MCM 和光词典命中：{mcmCounts.DictHits} · 本地模型 {mcmCounts.ModelItems} · 人工 {mcmCounts.Manual} · 无需翻译 {mcmCounts.Skipped}");
            sb.AppendLine($"  MCM 需复核警告：{mcmCounts.Warnings} · 全部保持单行并保留 {{}} / \\n 占位符");
        }
        sb.AppendLine();
        sb.AppendLine("【说明与限制】");
        if (hasDsd)
            sb.AppendLine("- 仅提取并翻译 DSD 支持的文本字段" + (hasMcm ? "，以及插件同目录下的 Interface/Translations 英文翻译文件" : "") + "；脚本（PEX）逻辑、贴图、字体等不在本 Mod 范围内。");
        else
            sb.AppendLine("- 仅翻译插件同目录下的 Interface/Translations 英文翻译文件；脚本（PEX）逻辑、贴图、字体等不在本 Mod 范围内。");
        if (hasMcm)
            sb.AppendLine("- MCM 菜单文本由 SkyUI 从 Interface/Translations/<Mod>_English.txt 读取；本 Mod 用同名中文文件覆盖英文原文（适用于游戏语言 sLanguage=ENGLISH）。");
        else if (hasDsd)
            sb.AppendLine("- 未在插件同目录发现 Interface/Translations/<插件>_English.txt，因此本 Mod 不包含 MCM/Interface 菜单翻译。");
        if (hasDsd)
            sb.AppendLine("- DSD 只能替换运行时文本，不代表原 Mod 的所有文本都已汉化。");
        sb.AppendLine("- 机器翻译与词典匹配结果建议在游戏内或 xEdit 中抽检；书籍、长对话、MCM 长说明尤其需要复核。");
        sb.AppendLine("- 若原插件或翻译文件更新导致 FormID、键名或文本变化，请重新运行龙语译坊生成新的汉化 Mod。");
        sb.AppendLine();
        var warnings = new List<string>();
        if (extractionWarnings != null) warnings.AddRange(extractionWarnings);
        if (validationWarnings.Count > 0) warnings.AddRange(validationWarnings);
        if (warnings.Count > 0)
        {
            sb.AppendLine("【提取/生成过程中的提示】");
            foreach (var w in warnings.Take(30)) sb.AppendLine("- " + w);
            if (warnings.Count > 30) sb.AppendLine($"- …… 其余 {warnings.Count - 30} 条提示请查看软件内日志");
            sb.AppendLine();
        }
        sb.AppendLine("由 龙语译坊 (DragonScroll DSD Studio) 自动生成。");
        return sb.ToString();
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
