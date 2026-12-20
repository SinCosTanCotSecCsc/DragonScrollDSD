using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScrollDSD.Core.Dictionaries;
using ScrollDSD.Core.Dsd;
using ScrollDSD.Core.Mcm;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Nexus;
using ScrollDSD.Core.Pipeline;
using ScrollDSD.Core.Plugin;
using ScrollDSD.Core.Termbase;
using ScrollDSD.Core.Translation;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static readonly StringBuilder Failures = new();
    private static readonly string RepoRoot = FindRepoRoot();

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length > 0 && args[0] == "seed-ui")
        {
            SeedUiState();
            return 0;
        }
        if (args.Length > 3 && args[0] == "debug-real")
        {
            DebugReal(args[1], args[2], args[3]);
            return 0;
        }
        if (args.Length > 1 && args[0] == "probe-dict")
        {
            foreach (var file in args.Skip(1))
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var r = DictionaryImporter.ImportFile(file);
                    sw.Stop();
                    Console.WriteLine($"DICT {Path.GetFileName(file)}: format={r.Format} total={r.TotalRead} accepted={r.Accepted} skipped={r.Skipped} elapsed={sw.ElapsedMilliseconds}ms");
                    foreach (var kv in r.Entries.Take(5)) Console.WriteLine($"   {kv.Key} => {kv.Value}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"DICT FAIL {Path.GetFileName(file)}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return 0;
        }
        if (args.Length > 1 && args[0] == "probe")
        {
            foreach (var file in args.Skip(1))
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var r = PluginParser.Extract(file);
                    sw.Stop();
                    Console.WriteLine($"PROBE {Path.GetFileName(file)}: kind={r.Plugin.KindLabel} light={r.Plugin.IsLight} localized={r.Plugin.IsLocalized} masters={r.Plugin.Masters.Count} records={r.RecordsScanned} items={r.Items.Count} warnings={r.Warnings.Count} elapsed={sw.ElapsedMilliseconds}ms");
                    foreach (var group in r.Items.GroupBy(i => i.TypeKey).OrderByDescending(g => g.Count()).Take(12))
                        Console.WriteLine($"   {group.Key,-12} {group.Count()}");
                    foreach (var w in r.Warnings.Take(8)) Console.WriteLine("   WARN: " + w);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"PROBE FAIL {Path.GetFileName(file)}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return 0;
        }
        if (args.Length > 0 && args[0] == "dump")
        {
            var path = args.Length > 1 ? args[1] : Sample("DemoQuest.esp");
            var r = PluginParser.Extract(path);
            Console.WriteLine($"Plugin {r.Plugin.FileName} kind={r.Plugin.KindBadge} light={r.Plugin.IsLight} localized={r.Plugin.IsLocalized} records={r.RecordsScanned} items={r.Items.Count}");
            foreach (var w in r.Warnings) Console.WriteLine("WARN: " + w);
            foreach (var i in r.Items) Console.WriteLine($"{i.RecordOrder,2} {i.FormId,-36} {i.TypeKey,-12} idx={(i.Index.HasValue ? i.Index.Value.ToString() : "-"),-3} edid={i.EditorId,-18} orig={i.Original.Replace("\n", "\\n")}");
            return 0;
        }
        var tests = new (string Name, Action Body)[]
        {
            ("DSD schema", TestSchema),
            ("Plugin: DemoQuest.esp extraction", TestDemoExtraction),
            ("Plugin: light ESL extraction", TestLightExtraction),
            ("Plugin: localized plugin + Strings files", TestLocalizedExtraction),
            ("Dictionaries: TSV/SST/EET/XML/JSON/CSV/encoding", TestDictionaries),
            ("Dictionary folder scanner: recursive folders, filtering, dedupe", TestFolderScanner),
            ("Termbase: import, priority, lookup, glossary, manual override, persistence", TestTermbase),
            ("Glossary heuristics", TestGlossaryHeuristics),
            ("Mod context loader & prompt integration", TestModContext),
            ("Nexus page API: URL, BBCode, read/write client", TestNexusApi),
            ("Translation checks & response parser", TestChecksAndParser),
            ("DSD validator & JSON writer", TestDsdValidator),
            ("Pipeline: Ollama full run + export + MO2 install", TestPipelineOllama),
            ("Pipeline: OpenAI-compatible provider + light plugin", TestPipelineOpenAi),
            ("Pipeline: invalid model output, completeness gate, resume", TestPipelineFailureAndResume),
            ("Pipeline: one missing id recovers via single-item retry", TestPipelineMissingIdRetry),
            ("Pipeline: connection failure stops cleanly", TestPipelineConnectionFailure),
            ("MCM/Interface translations: discovery, checks, pipeline, export", TestMcmTranslations),
            ("Translation memory: cross-batch terms, persistence, prompt injection", TestTranslationMemory),
            ("MCM terminology anchors: label-first pass, hints, page grouping, label memory", TestMcmAnchorsAndHints),
        };

        foreach (var test in tests)
        {
            try
            {
                test.Body();
                Console.WriteLine($"[PASS] {test.Name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {test.Name}: {ex.Message}");
                Failures.AppendLine($"--- {test.Name} ---\n{ex}");
            }
        }
        Console.WriteLine();
        Console.WriteLine($"Passed: {_passed}, Failed: {_failed}");
        if (_failed > 0)
        {
            Console.WriteLine(Failures);
            return 1;
        }
        return 0;
    }

    // ---------- helpers ----------
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ScrollDSD.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Cannot find repository root.");
    }

    private static string Sample(params string[] parts) => Path.Combine(new[] { RepoRoot, "samples" }.Concat(parts).ToArray());
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ScrollDSD_Tests", name + "_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
        _passed++;
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Assertion failed ({what}): expected [{expected}], got [{actual}]");
        _passed++;
    }

    private static void Contains(string needle, string haystack, string what)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new Exception($"Assertion failed ({what}): expected to contain [{needle}], got [{haystack}]");
        _passed++;
    }

    private static T Throws<T>(Action action, string what) where T : Exception
    {
        try { action(); }
        catch (T ex) { _passed++; return ex; }
        catch (Exception ex) { throw new Exception($"Assertion failed ({what}): expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}"); }
        throw new Exception($"Assertion failed ({what}): expected {typeof(T).Name}, but no exception was thrown.");
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> action, string what) where T : Exception
    {
        try { await action(); }
        catch (T ex) { _passed++; return ex; }
        catch (Exception ex) { throw new Exception($"Assertion failed ({what}): expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}"); }
        throw new Exception($"Assertion failed ({what}): expected {typeof(T).Name}, but no exception was thrown.");
    }

    // ---------- tests ----------
    private static void DebugReal(string dictionaryPath, string pluginPath, string outDir)
    {
        var dir = TempDir("debugreal");
        var tb = new TermbaseService(Path.Combine(dir, "tb.json.gz"));
        tb.Load();
        var imp = tb.ImportAsync(dictionaryPath).GetAwaiter().GetResult();
        Console.WriteLine($"dict: {imp.Format} accepted={imp.Accepted} skipped={imp.Skipped} unique={tb.UniqueTermCount} conflicts={tb.ConflictCount}");
        var handler = new MockLlmHandler { IsOllama = true };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var settings = SettingsFor("Ollama", outDir);
        settings.Model = "mock-qwen2.5:7b";
        settings.AutoExport = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var extract = pipeline.ExtractAndMatchAsync(pluginPath, tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"extract: records={extract.Plugin.RecordCount} items={extract.Items.Count} warnings={extract.Warnings.Count} pending={extract.Items.Count(i => i.Source == TranslationSource.Pending)} dict={extract.Items.Count(i => i.Source == TranslationSource.Dictionary)} t={sw.ElapsedMilliseconds}ms");
        var result = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, false, null, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"result: complete={result.Complete} counts total={result.Counts.Total} dict={result.Counts.DictHits} model={result.Counts.ModelItems} skipped={result.Counts.Skipped} warn={result.Counts.Warnings} errors={result.Counts.Errors} t={sw.ElapsedMilliseconds}ms");
        foreach (var g in extract.Items.Where(i => i.State == TranslationState.Error).GroupBy(i => i.Error ?? "(null)").OrderByDescending(g => g.Count()).Take(12))
        {
            Console.WriteLine($"  ERR x{g.Count()}: {TextUtil.Truncate(g.Key, 200)}  ::  {TextUtil.Truncate(g.First().TypeKey + " " + g.First().Original, 100)}");
            var first = g.First();
            Console.WriteLine("    SRC-ESC: " + first.Original.Replace("\r", "\\r").Replace("\n", "\\n")[..Math.Min(260, first.Original.Replace("\r", "\\r").Replace("\n", "\\n").Length)]);
            Console.WriteLine("    GLOSSARY: " + string.Join(" | ", first.Glossary.Select(x => x.Source + "=>" + x.Target)));
            var gd = first.Glossary.GroupBy(x => x.Source).ToDictionary(g => g.Key, g => g.First().Target);
            var simulated = "【模拟】" + MockLlmHandler.ReplaceOutsidePlaceholders(first.Original, gd);
            Console.WriteLine($"    NEWLINES src={first.Original.Count(c => c == '\n')} sim={simulated.Count(c => c == '\n')} srcDouble={first.Original.Replace("\r\n", "\n").Count(c => c == '\n')} simCheck=[{string.Join(";", TranslationChecks.CheckModelOutput(first.Original, simulated, true))}]");
            var normS = first.Original.Replace("\r\n", "\n"); var normT = simulated.Replace("\r\n", "\n");
            var idxD = normS.IndexOf("\n\n", StringComparison.Ordinal);
            if (idxD >= 0) Console.WriteLine($"    SRC-DBL near: [{normS.Substring(Math.Max(0, idxD - 25), Math.Min(70, normS.Length - Math.Max(0, idxD - 25))).Replace("\r", "\\r").Replace("\n", "\\n")}]");
            Console.WriteLine($"    SIM-DBL={normT.Contains("\n\n")} SIM-LEN={simulated.Length} SRC-LEN={first.Original.Length}");
        }
        foreach (var g in extract.Items.Where(i => i.State == TranslationState.Warning).SelectMany(i => i.Warnings.Select(w => (w, i))).GroupBy(x => x.w).OrderByDescending(g => g.Count()).Take(10))
            Console.WriteLine($"  WARN x{g.Count()}: {g.Key}  ::  {TextUtil.Truncate(g.First().i.Original, 90)}");
    }

    private static void SeedUiState()
    {
        // Development helper: prepares a local termbase/settings pair for manual GUI end-to-end checks.
        var dataDir = AppPaths.DataDirectory;
        foreach (var f in new[] { AppPaths.TermbaseFile, AppPaths.SettingsFile }) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
        var tb = new TermbaseService(AppPaths.TermbaseFile);
        tb.Load();
        tb.ImportAsync(Sample("dictionaries", "WithLight_demo.tsv")).GetAwaiter().GetResult();
        tb.ImportAsync(Sample("dictionaries", "Extra_demo.tsv")).GetAwaiter().GetResult();
        var demoOut = Path.Combine(Path.GetTempPath(), "ScrollDSD_GuiDemo", "out");
        var demoMods = Path.Combine(Path.GetTempPath(), "ScrollDSD_GuiDemo", "mo2mods");
        Directory.CreateDirectory(demoOut); Directory.CreateDirectory(demoMods);
        var settings = new AppSettings
        {
            Provider = "Ollama",
            OllamaBaseUrl = "http://127.0.0.1:11439",
            Model = "mock-qwen2.5:7b",
            OutputDirectory = demoOut,
            Mo2ModsDirectory = demoMods,
            AutoExport = true,
            StrictTokens = true,
            LastPluginPath = Sample("DemoQuest.esp"),
        };
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(settings, options), new UTF8Encoding(false));
        Console.WriteLine("Seeded UI state: " + dataDir);
    }

    private static void TestSchema()
    {
        Equal(67, DsdSchema.SupportedTypes.Count, "supported type count");
        Check(DsdSchema.IsSupported("GMST DATA"), "GMST DATA supported");
        Check(DsdSchema.IsSupported("REFR FULL"), "REFR FULL supported");
        Check(DsdSchema.IsSupported("DIAL FULL"), "DIAL FULL supported");
        Check(!DsdSchema.IsSupported("KYWD FULL"), "KYWD FULL unsupported");
        Check(!DsdSchema.IsSupported("ACTI DESC"), "ACTI DESC unsupported");
        foreach (var t in new[] { "QUST CNAM", "QUST NNAM", "INFO NAM1", "MESG ITXT", "PERK EPF2", "PERK EPFD" })
            Check(DsdSchema.RequiresIndex(t), t + " requires index");
        Check(!DsdSchema.RequiresIndex("FLOR FULL"), "FLOR FULL no index");
    }

    private static void TestDemoExtraction()
    {
        var result = PluginParser.Extract(Sample("DemoQuest.esp"));
        var p = result.Plugin;
        Equal("DemoQuest.esp", p.FileName, "file name");
        Equal("ESP", p.KindBadge, "kind");
        Equal(2, p.Masters.Count, "masters count");
        Equal("Skyrim.esm", p.Masters[0], "master 0");
        Equal("Update.esm", p.Masters[1], "master 1");
        Check(!p.IsLocalized && !p.IsLight, "flags");
        Equal(64, p.Sha256.Length, "sha length");
        Equal(39, result.Items.Count, "item count");
        Equal(20, result.RecordsScanned, "records scanned");

        TranslationItem Find(string formId, string type, int? index = null) =>
            result.Items.Single(i => i.FormId == formId && i.TypeKey == type && i.Index == index);

        var full = Find("0x000800|DemoQuest.esp", "FLOR FULL");
        Equal("Deathbell", full.Original, "FLOR FULL original");
        Equal("DeathBell01", full.EditorId, "FLOR editor id");
        Equal("Harvest Deathbell", Find("0x000800|DemoQuest.esp", "FLOR RNAM").Original, "FLOR RNAM");

        var overrideItem = Find("0x0ABC01|Skyrim.esm", "FLOR FULL");
        Equal("Master Override Flower", overrideItem.Original, "master override original");
        Equal("Skyrim.esm", overrideItem.OwnerPlugin, "master override owner");
        Equal("Update.esm", Find("0x00ABCD|Update.esm", "DIAL FULL").OwnerPlugin, "second master owner");
        Check(result.Items.Any(i => i.FormId == "0x00080D|DemoQuest.esp" && i.Original == "龙裔之花"), "Chinese/Japanese source is extracted like any other text");
        Check(!result.Items.Any(i => i.EditorId is "TestKeyword" or "DeletedFlower"), "unsupported/deleted not extracted");

        var book = Find("0x000801|DemoQuest.esp", "BOOK DESC");
        Equal("The Book of Testing", Find("0x000801|DemoQuest.esp", "BOOK FULL").Original, "XXXX/compressed FULL");
        Equal("Testing Notes", Find("0x000801|DemoQuest.esp", "BOOK CNAM").Original, "BOOK CNAM");
        Contains("<font face='$HandwrittenFont'>", book.Original, "book tags preserved");
        Contains("<Alias=Player>", book.Original, "book alias tag preserved");
        Check(book.Original.Contains("\n\n"), "book blank line preserved");

        Equal("Whiterun Guard", Find("0x000802|DemoQuest.esp", "NPC_ FULL").Original, "NPC FULL");
        Equal("Guard", Find("0x000802|DemoQuest.esp", "NPC_ SHRT").Original, "NPC SHRT");

        var gmst = Find("0x000803|DemoQuest.esp", "GMST DATA");
        Equal("sTestGreeting", gmst.EditorId, "GMST editor id");
        Equal("Hello there, traveler.", gmst.Original, "GMST string");
        Check(!result.Items.Any(i => i.EditorId == "iTestNumber"), "numeric GMST skipped");

        Equal("Accept", Find("0x000805|DemoQuest.esp", "MESG ITXT", 0).Original, "ITXT 0");
        Equal("Decline", Find("0x000805|DemoQuest.esp", "MESG ITXT", 1).Original, "ITXT 1");
        Check(!result.Items.Any(i => i.FormId == "0x000805|DemoQuest.esp" && i.TypeKey == "MESG ITXT" && i.Index == 2), "empty ITXT skipped but index kept");
        Equal("Ask later", Find("0x000805|DemoQuest.esp", "MESG ITXT", 3).Original, "ITXT 3 index preserved");
        Equal("Notice", Find("0x000805|DemoQuest.esp", "MESG FULL").Original, "MESG FULL");
        Equal("This is a test message.", Find("0x000805|DemoQuest.esp", "MESG DESC").Original, "MESG DESC");

        Equal("The quest begins.", Find("0x000806|DemoQuest.esp", "QUST CNAM", 10).Original, "QUST CNAM idx 10");
        Equal("You found the clue.", Find("0x000806|DemoQuest.esp", "QUST CNAM", 11).Original, "QUST CNAM idx 11");
        Equal("Quest complete.", Find("0x000806|DemoQuest.esp", "QUST CNAM", 20).Original, "QUST CNAM idx 20");
        Equal("Find the hidden camp.", Find("0x000806|DemoQuest.esp", "QUST NNAM", 0).Original, "QUST NNAM idx 0");
        Equal("Return to Whiterun.", Find("0x000806|DemoQuest.esp", "QUST NNAM", 10).Original, "QUST NNAM idx 10");
        Equal("A Test Quest", Find("0x000806|DemoQuest.esp", "QUST FULL").Original, "QUST FULL");

        Equal("Choose this path.", Find("0x000807|DemoQuest.esp", "PERK EPF2", 1).Original, "PERK EPF2 fragment index 1");
        // Three EPFD text entries exist, the last one is empty and still occupies index 0 in DSD.
        Equal("Second perk text", Find("0x000807|DemoQuest.esp", "PERK EPFD", 1).Original, "PERK EPFD index 1 = second text entry");
        Equal("First perk text", Find("0x000807|DemoQuest.esp", "PERK EPFD", 2).Original, "PERK EPFD index 2 = first text entry");
        Check(!result.Items.Any(i => i.TypeKey == "PERK EPFD" && i.Index == 0), "empty EPFD occupies its DSD index but is not exported");
        Equal("Test Perk", Find("0x000807|DemoQuest.esp", "PERK FULL").Original, "PERK FULL");
        Equal("A test perk description.", Find("0x000807|DemoQuest.esp", "PERK DESC").Original, "PERK DESC");

        Equal("Ask about the rumor.", Find("0x000808|DemoQuest.esp", "INFO RNAM").Original, "INFO RNAM");
        Equal("Have you heard of the Dragonborn?", Find("0x000808|DemoQuest.esp", "INFO NAM1", 1).Original, "INFO NAM1 idx 1");
        Equal("They say Whiterun is safe.", Find("0x000808|DemoQuest.esp", "INFO NAM1", 2).Original, "INFO NAM1 idx 2");
        Equal("Rumors", Find("0x000809|DemoQuest.esp", "DIAL FULL").Original, "DIAL FULL");

        Equal("Fus", Find("0x00080A|DemoQuest.esp", "WOOP FULL").Original, "WOOP FULL");
        Equal("Force", Find("0x00080A|DemoQuest.esp", "WOOP TNAM").Original, "WOOP TNAM");
        Equal("Test Effect", Find("0x00080B|DemoQuest.esp", "MGEF FULL").Original, "MGEF FULL");
        Equal("A test magic effect.", Find("0x00080B|DemoQuest.esp", "MGEF DNAM").Original, "MGEF DNAM");
        Equal("Strange Stone", Find("0x00080C|DemoQuest.esp", "ACTI FULL").Original, "ACTI FULL");
        Equal("Touch the stone", Find("0x00080C|DemoQuest.esp", "ACTI RNAM").Original, "ACTI RNAM");
        Equal("The Testing Grounds", Find("0x000810|DemoQuest.esp", "REGN RDMP").Original, "REGN RDMP");
        Equal("First Area", Find("0x000811|DemoQuest.esp", "REGN RDMP").Original, "REGN multi uses first RDMP");
        Check(!result.Items.Any(i => i.FormId == "0x000811|DemoQuest.esp" && i.Original == "Second Area"), "second RDMP not exported");
        Check(result.Warnings.Any(w => w.Contains("MultiRegion") || w.Contains("0x000811")), "REGN multi warning present");
        Check(result.Items.All(i => DsdSchema.IsSupported(i.TypeKey)), "all extracted types supported");
        Check(result.Items.Where(i => !DsdSchema.RequiresIndex(i.TypeKey)).All(i => i.Index == null), "no index on non-indexed fields");
    }

    private static void TestLightExtraction()
    {
        var result = PluginParser.Extract(Sample("LightSample.esl"));
        Check(result.Plugin.IsLight, "light flag");
        Equal("ESL", result.Plugin.KindBadge, "ESL badge");
        Equal(4, result.Items.Count, "light item count");
        Equal("0x000800|LightSample.esl", result.Items[0].FormId, "ESL form_id 0x000800");
        Equal("Light Flower", result.Items[0].Original, "ESL FULL");
        Equal("Pick the light flower", result.Items[1].Original, "ESL RNAM");
        Equal("0x000801|LightSample.esl", result.Items[2].FormId, "ESL second form_id");
        Check(result.Items.All(i => i.TypeKey.StartsWith("FLOR ") || i.TypeKey.StartsWith("ACTI ")), "ESL types");
    }

    private static void TestLocalizedExtraction()
    {
        var result = PluginParser.Extract(Sample("LocalizedSample", "LocalizedSample.esp"));
        Check(result.Plugin.IsLocalized, "localized flag");
        Equal(5, result.Items.Count, "localized items");
        Equal("Localized Flower", result.Items.Single(i => i.FormId == "0x000800|LocalizedSample.esp" && i.TypeKey == "FLOR FULL").Original, "STRINGS lookup");
        Equal("Pick the localized flower", result.Items.Single(i => i.FormId == "0x000800|LocalizedSample.esp" && i.TypeKey == "FLOR RNAM").Original, "ILSTRINGS RNAM lookup");
        Equal("A localized description from DLSTRINGS.", result.Items.Single(i => i.TypeKey == "BOOK DESC").Original, "DLSTRINGS lookup");
        Equal("Localized dialogue from ILSTRINGS.", result.Items.Single(i => i.TypeKey == "INFO NAM1" && i.Index == 3).Original, "ILSTRINGS NAM1 lookup");
        Check(!result.Items.Any(i => i.EditorId == "MissingString"), "missing string id skipped");
    }

    private static void TestDictionaries()
    {
        var tsv = DictionaryImporter.ImportFile(Sample("dictionaries", "WithLight_demo.tsv"));
        Equal(16, tsv.Accepted, "TSV accepted");
        Equal("雪漫城", tsv.Entries["Whiterun"], "TSV value");
        Check(tsv.Format.Contains("TSV"), "TSV format");

        var sst = DictionaryImporter.ImportFile(Sample("dictionaries", "WithLight_demo.sst"));
        Equal(16, sst.Accepted, "SST accepted");
        Equal("xTranslator SST (v8)", sst.Format, "SST format");
        Equal("雪漫城", sst.Entries["Whiterun"], "SST value");
        Equal("Fus（伏斯）", sst.Entries["Fus"], "SST value 2");

        var eet = DictionaryImporter.ImportFile(Sample("dictionaries", "WithLight_demo.eet"));
        Equal(16, eet.Accepted, "EET accepted");
        Equal("ESP-ESM Translator EET", eet.Format, "EET format");
        Equal("天际", eet.Entries["Skyrim"], "EET value");
        Equal("龙裔", eet.Entries["Dragonborn"], "EET value 2");

        var xml = DictionaryImporter.ImportFile(Sample("dictionaries", "WithLight_demo.xml"));
        Equal(16, xml.Accepted, "XML accepted");
        Equal("天际", xml.Entries["Skyrim"], "XML value");

        var json = DictionaryImporter.ImportFile(Sample("dictionaries", "Extra_demo.json"));
        Equal(3, json.Accepted, "JSON accepted");
        Equal("溪木镇", json.Entries["Riverwood"], "JSON value");

        // Quoted CSV with embedded comma/newline, plus header detection.
        var tmp = TempDir("dict");
        var csv = Path.Combine(tmp, "quoted.csv");
        File.WriteAllText(csv, "Original,Translation\r\n\"Hello, friend\",\"你好，朋友\"\r\n\"Line one\nLine two\",\"第一行\n第二行\"\r\nUntranslated,Untranslated\r\n", new UTF8Encoding(true));
        var csvResult = DictionaryImporter.ImportFile(csv);
        Equal(2, csvResult.Accepted, "CSV accepted");
        Equal("你好，朋友", csvResult.Entries["Hello, friend"], "CSV quoted comma");
        Equal("第一行\n第二行", csvResult.Entries["Line one\nLine two"], "CSV multiline normalized");

        // GB18030 encoded CSV without BOM.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Path.Combine(tmp, "gbk.csv");
        File.WriteAllBytes(gbk, Encoding.GetEncoding("GB18030").GetBytes("原文,译文\r\nRiverwood,溪木镇\r\n"));
        var gbkResult = DictionaryImporter.ImportFile(gbk);
        Equal("溪木镇", gbkResult.Entries["Riverwood"], "GB18030 CSV");

        // JSON array of DSD-like objects with original + string.
        var dsdLike = Path.Combine(tmp, "dsdlike.json");
        File.WriteAllText(dsdLike, "[{\"original\":\"Riverwood\",\"string\":\"溪木镇\"},{\"original\":\"Skyrim\",\"string\":\"天际\"}]", Encoding.UTF8);
        Equal(2, DictionaryImporter.ImportFile(dsdLike).Accepted, "JSON array DSD-like");

        // Files with no usable English→Chinese pairs are rejected instead of creating an empty dictionary source.
        var junk = Path.Combine(tmp, "junk.tsv");
        File.WriteAllText(junk, "original\ttranslation\nHello\tHello\nFoo\tBar\n", Encoding.UTF8);
        var junkError = Throws<InvalidDataException>(() => DictionaryImporter.ImportFile(junk), "dictionary with no usable pairs rejected");
        Contains("未能从该文件提取有效的英译中词条", junkError.Message, "junk dictionary error message");

        // Pending SST entries (flag 0x80) should be ignored.
        var raw = File.ReadAllBytes(Sample("dictionaries", "WithLight_demo.sst"));
        // Flip the first entry's parameter byte (translated -> pending) to verify it is skipped.
        // header: magic(4) + flag(1) + masterCount(4) + colabCount(4); entry prefix: listIndex(1)+strId(4)+formId(4)+rName(4)+field(4)+index(2)+indexMax(2)+rHash(4)+colabId(1) => params at 39
        var idx = 4 + 1 + 4 + 4 + 1 + 4 + 4 + 4 + 4 + 2 + 2 + 4 + 1;
        Equal(39, idx, "SST params offset");
        raw[idx] = 0x80;
        var pendingSst = Path.Combine(tmp, "pending.sst");
        File.WriteAllBytes(pendingSst, raw);
        Equal(15, DictionaryImporter.ImportFile(pendingSst).Accepted, "SST pending entries skipped");
    }

    private static void TestFolderScanner()
    {
        var root = TempDir("dictfolder");
        var sub = Path.Combine(root, "sub");
        var hidden = Path.Combine(root, ".hidden");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(hidden);
        File.Copy(Sample("dictionaries", "WithLight_demo.sst"), Path.Combine(root, "WithLight_demo.sst"));
        File.Copy(Sample("dictionaries", "WithLight_demo.eet"), Path.Combine(sub, "WithLight_demo.eet"));
        File.Copy(Sample("dictionaries", "Extra_demo.json"), Path.Combine(sub, "Extra_demo.json"));
        File.Copy(Sample("dictionaries", "WithLight_demo.sst"), Path.Combine(root, "dictionary_without_extension"));
        File.WriteAllText(Path.Combine(root, "README.md"), "# unrelated readme\n");
        File.WriteAllBytes(Path.Combine(root, "random.bin"), new byte[] { 1, 2, 3, 4, 5, 6 });
        File.WriteAllBytes(Path.Combine(root, "empty.tsv"), Array.Empty<byte>());
        File.Copy(Sample("dictionaries", "WithLight_demo.eet"), Path.Combine(hidden, "hidden.eet"));
        Directory.CreateDirectory(Path.Combine(root, "node_modules"));
        File.Copy(Sample("dictionaries", "WithLight_demo.sst"), Path.Combine(root, "node_modules", "ignored.sst"));

        var scan = DictionaryFolderScanner.Expand(new[] { root });
        Equal(4, scan.Files.Count, "recursive folder scan finds dictionaries");
        Check(scan.Files.Any(f => f.EndsWith("WithLight_demo.sst", StringComparison.Ordinal)), "top-level .sst included");
        Check(scan.Files.Any(f => f.EndsWith(Path.Combine("sub", "WithLight_demo.eet"), StringComparison.Ordinal)), "nested .eet included");
        Check(scan.Files.Any(f => f.EndsWith("Extra_demo.json", StringComparison.Ordinal)), "nested .json included");
        Check(scan.Files.Any(f => f.EndsWith("dictionary_without_extension", StringComparison.Ordinal)), "extensionless SST detected by magic");
        Check(!scan.Files.Any(f => f.Contains(".hidden") || f.Contains("node_modules")), "hidden/internal folders skipped");
        Check(scan.IgnoredFiles >= 3, "unrelated/empty files counted as ignored");
        Equal(0, scan.MissingPaths, "no missing paths");

        var accepted = scan.Files.Sum(f => DictionaryImporter.ImportFile(f).Accepted);
        Equal(51, accepted, "all files discovered in folder import as dictionaries (16+16+3+16)");

        // Overlapping inputs are de-duplicated; explicitly provided files bypass the extension/magic filter.
        var sst = Path.Combine(root, "WithLight_demo.sst");
        var deduped = DictionaryFolderScanner.Expand(new[] { root, sst });
        Equal(4, deduped.Files.Count, "duplicate explicit file not imported twice");
        var explicitReadme = Path.Combine(root, "README.md");
        Check(DictionaryFolderScanner.Expand(new[] { explicitReadme }).Files.Contains(explicitReadme), "explicit file is always attempted");
        Check(DictionaryFolderScanner.Expand(new[] { Path.Combine(root, "does-not-exist.eet") }).MissingPaths == 1, "missing path counted");
        Check(DictionaryFolderScanner.IsPluginFile(Sample("DemoQuest.esp")) && !DictionaryFolderScanner.IsPluginFile(sst), "plugin file detection");
    }

    private static void TestTermbase()
    {
        var dir = TempDir("termbase");
        var file = Path.Combine(dir, "termbase.json.gz");
        var svc = new TermbaseService(file);
        svc.Load();
        Check(svc.IsEmpty, "new termbase empty");
        var first = svc.ImportAsync(Sample("dictionaries", "WithLight_demo.tsv")).GetAwaiter().GetResult();
        Equal(16, svc.UniqueTermCount, "unique terms after import");
        Equal(0, svc.ConflictCount, "no conflicts");
        var hit = svc.Index.Lookup("Whiterun");
        Check(hit != null && hit.Target == "雪漫城" && hit.Exact, "exact lookup");
        Equal("Whiterun", svc.Search("whiterun")[0].Source, "search");
        Equal("Whiterun", svc.Search("雪漫")[0].Source, "search by target");

        // Loose lookup tolerates extra whitespace / CRLF.
        Check(svc.Index.Lookup("  The   Book of Testing \r\n") is { Target: "测试之书", Exact: false }, "loose lookup");

        svc.ImportAsync(Sample("dictionaries", "Extra_demo.tsv")).GetAwaiter().GetResult();
        Equal(17, svc.UniqueTermCount, "unique terms after second import (Riverwood added)");
        Equal(1, svc.ConflictCount, "Whiterun conflict");
        Equal("雪漫城", svc.Index.Lookup("Whiterun")!.Target, "first dictionary keeps priority");
        Equal("溪木镇", svc.Index.Lookup("Riverwood")!.Target, "new term available");
        var sources = svc.GetSources();
        Equal(2, sources.Count, "two sources");
        Equal("WithLight_demo.tsv", sources[0].Name, "priority order 0");
        Equal("Extra_demo.tsv", sources[1].Name, "priority order 1");

        svc.MoveSourceAsync(sources[1].Id, -1).GetAwaiter().GetResult();
        Equal("白漫城", svc.Index.Lookup("Whiterun")!.Target, "priority changed to Extra");
        Equal(1, svc.ConflictCount, "conflict still counted");

        svc.SetSourceEnabledAsync(svc.GetSources()[0].Id, false).GetAwaiter().GetResult();
        Equal("雪漫城", svc.Index.Lookup("Whiterun")!.Target, "disabling Extra reveals WithLight");
        Equal(0, svc.ConflictCount, "no conflict when source disabled");
        Check(svc.Index.Lookup("Riverwood") == null, "disabled terms unavailable");

        svc.AddManualTermAsync("Whiterun", "手动雪漫").GetAwaiter().GetResult();
        Equal("手动雪漫", svc.Index.Lookup("Whiterun")!.Target, "manual override wins");
        Equal("手动术语", svc.Index.Lookup("Whiterun")!.SourceName, "manual source name");
        Equal("手动术语", svc.GetSources()[0].Name, "manual source pinned first");

        var glossary = svc.Index.FindGlossary("Jarl Balgruuf the Greater rules Whiterun with his guard. Skyrim is home.", 12);
        Check(glossary.Any(g => g.Source == "Jarl Balgruuf the Greater" && g.Target == "领主巴尔古夫"), "longest glossary phrase wins");
        Check(glossary.Any(g => g.Source == "Whiterun" && g.Target == "手动雪漫"), "glossary uses winning manual term");
        Check(!glossary.Any(g => g.Source == "Balgruuf"), "overlapping shorter term skipped");
        Check(glossary.Any(g => g.Source == "Skyrim" && g.Target == "天际"), "second glossary term");

        // Glossary matching must ignore words inside tags / placeholders.
        var tagTb = new TermbaseService(Path.Combine(dir, "tag-tb.json.gz"));
        tagTb.Load();
        tagTb.AddManualTermAsync("Target", "目标").GetAwaiter().GetResult();
        tagTb.AddManualTermAsync("Letters", "信件").GetAwaiter().GetResult();
        tagTb.AddManualTermAsync("Whiterun", "雪漫城").GetAwaiter().GetResult();
        var tagGlossary = tagTb.Index.FindGlossary("Speak to <Alias.ShortName=Target> near <Alias=Whiterun> while Whiterun burns.", 10);
        Check(tagGlossary.Any(g => g.Source == "Whiterun"), "prose occurrence still gets a glossary hint");
        Check(!tagGlossary.Any(g => g.Source == "Target"), "alias tag content is not treated as glossary prose");
        Check(tagTb.Index.FindGlossary("<img src='img://Textures/Interface/Books/Illuminated_Letters/T_letter.png'>", 10).Count == 0, "markup path words produce no glossary hints");

        // Persistence round-trip.
        var svc2 = new TermbaseService(file);
        svc2.Load();
        Equal(3, svc2.GetSources().Count, "persisted source count");
        Equal("手动雪漫", svc2.Index.Lookup("Whiterun")!.Target, "persisted manual override");

        svc.RemoveManualTermAsync("Whiterun").GetAwaiter().GetResult();
        Equal("雪漫城", svc.Index.Lookup("Whiterun")!.Target, "removing manual reveals WithLight (Extra still disabled)");

        svc.ImportAsync(Sample("dictionaries", "WithLight_demo.eet")).GetAwaiter().GetResult();
        Equal(3, svc.GetSources().Count, "EET import as third source");
        Equal(16, svc.UniqueTermCount, "EET adds no new unique terms (Extra is disabled)");
        Check(svc.GetSources()[0].Name == "Extra_demo.tsv" && svc.GetSources()[1].Name == "WithLight_demo.tsv" && svc.GetSources()[2].Format.Contains("EET"), "source order after EET import");

        // Re-importing the same file replaces rather than duplicates.
        svc.ImportAsync(Sample("dictionaries", "WithLight_demo.tsv")).GetAwaiter().GetResult();
        Equal(3, svc.GetSources().Count, "re-import replaces existing source");

        // One-click delete: removes all imported dictionaries and manual terms, persists empty, and allows a fresh import.
        svc.AddManualTermAsync("Test Manual", "测试手动").GetAwaiter().GetResult();
        Check(!svc.IsEmpty && svc.Index.Lookup("Test Manual") != null, "manual term present before one-click delete");
        svc.ClearAsync().GetAwaiter().GetResult();
        Check(svc.IsEmpty && svc.UniqueTermCount == 0 && svc.GetSources().Count == 0 && svc.ConflictCount == 0, "one-click delete removes all dictionaries, terms and manual terms");
        Check(svc.Index.Lookup("Whiterun") == null && svc.Index.Lookup("Test Manual") == null && svc.Index.FindGlossary("Whiterun").Count == 0, "one-click delete empties exact lookup and glossary");
        var cleared = new TermbaseService(file);
        cleared.Load();
        Check(cleared.IsEmpty && cleared.UniqueTermCount == 0 && cleared.GetSources().Count == 0, "deleted termbase persisted as empty");
        cleared.ImportAsync(Sample("dictionaries", "WithLight_demo.tsv")).GetAwaiter().GetResult();
        Equal(16, cleared.UniqueTermCount, "fresh dictionary import works after one-click delete");
    }

    private static void TestGlossaryHeuristics()
    {
        Check(GlossaryHeuristics.IsCandidate("Whiterun", "雪漫城"), "single proper noun");
        Check(GlossaryHeuristics.IsCandidate("Jarl Balgruuf the Greater", "领主巴尔古夫"), "name with connector");
        Check(GlossaryHeuristics.IsCandidate("Uthgerd the Unbroken", "不屈者乌斯盖德"), "name 2");
        Check(!GlossaryHeuristics.IsCandidate("I need your help", "我需要你的帮助"), "sentence rejected");
        Check(!GlossaryHeuristics.IsCandidate("Hello there, traveler.", "你好，旅行者。"), "sentence punctuation rejected");
        Check(!GlossaryHeuristics.IsCandidate("the", "这个"), "stopword rejected");
        Check(!GlossaryHeuristics.IsCandidate("Whiterun", "Whiterun"), "non-Chinese target rejected");
        Check(!GlossaryHeuristics.IsCandidate("<font face='x'>Dragonborn", "龙裔"), "markup rejected");

        // Ambiguous single-word dictionary terms must not be forced as glossary hints inside compound names.
        var dir = TempDir("glossary_conflict");
        var svc = new TermbaseService(Path.Combine(dir, "tb.json.gz"));
        svc.Load();
        var f1 = Path.Combine(dir, "fury_a.tsv");
        var f2 = Path.Combine(dir, "fury_b.tsv");
        File.WriteAllText(f1, "original\ttranslation\nFury\t愤怒术\nWhiterun\t雪漫城\nThe crowd was driven into a fury by the storm.\t人群被暴风雨激怒了。\nHe could not hide his fury after the battle.\t战斗结束后他无法掩饰怒火。\nShe felt a sudden fury rise within her.\t她感到一股突如其来的怒火。\n", new UTF8Encoding(false));
        File.WriteAllText(f2, "original\ttranslation\nFury\t愤怒\n", new UTF8Encoding(false));
        svc.ImportAsync(f1).GetAwaiter().GetResult();
        svc.ImportAsync(f2).GetAwaiter().GetResult();
        Equal("愤怒术", svc.Index.Lookup("Fury")!.Target, "common word still works for exact full-text matching");
        Check(!svc.Index.FindGlossary("Star Fury").Any(g => g.Source == "Fury"), "common-word single-word term is not forced as glossary hint");
        Check(svc.Index.FindGlossary("Whiterun").Any(g => g.Source == "Whiterun" && g.Target == "雪漫城"), "unambiguous single-word proper noun still gets glossary hint");
        Check(svc.Index.FindGlossary("Whiterun Guard").Any(g => g.Source == "Whiterun"), "proper noun still gets glossary hint inside a compound name");
        svc.AddManualTermAsync("Star Fury", "星怒").GetAwaiter().GetResult();
        var starGloss = svc.Index.FindGlossary("Star Fury FX");
        Check(starGloss.Any(g => g.Source == "Star Fury" && g.Target == "星怒"), "longer manual phrase gets glossary hint");
        Check(!starGloss.Any(g => g.Source == "Fury"), "component word is not hinted when longer manual phrase matches");
        Check(svc.Index.Lookup("Star Fury") is { Target: "星怒", Exact: true }, "manual phrase wins exact match");
        svc.AddManualTermAsync("Fury", "狂怒").GetAwaiter().GetResult();
        Check(svc.Index.FindGlossary("Fury").Any(g => g.Source == "Fury" && g.Target == "狂怒"), "manual single-word term bypasses conflict filtering");
    }

    private static void TestModContext()
    {
        var dir = TempDir("modctx");
        var pluginPath = Path.Combine(dir, "EmberKeep.esp");
        File.WriteAllText(pluginPath, "dummy");
        File.WriteAllText(Path.Combine(dir, "README.md"), "# Ember Keep\n\nA quest mod about an abandoned lighthouse and its ghost keeper.\n", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(dir, "说明.txt"), Encoding.GetEncoding("GB18030").GetBytes("这是一个关于海边灯塔与守灯人的剧情模组。"));
        File.WriteAllText(Path.Combine(dir, "description.html"), "<html><head><style>.x{color:red}</style><script>evil()</script></head><body><h1>Ember Keep</h1><p>A <b>mystery</b> mod.</p></body></html>", Encoding.UTF8);
        var plugin = new PluginInfo
        {
            FilePath = pluginPath, FileName = "EmberKeep.esp", Stem = "EmberKeep",
            Description = "Adds a haunted lighthouse quest to the northern coast.", Author = "Tester",
        };

        var result = ModContextLoader.BuildAutoContext(plugin);
        Contains("【插件内嵌介绍（TES4 SNAM）】", result.Text, "plugin SNAM heading");
        Contains("haunted lighthouse", result.Text, "plugin SNAM content");
        Contains("【说明文件：README.md】", result.Text, "README heading");
        Contains("abandoned lighthouse", result.Text, "README content");
        Contains("守灯人", result.Text, "GB18030 intro file decoded");
        Contains("mystery", result.Text, "HTML description text kept");
        Check(!result.Text.Contains("<b>") && !result.Text.Contains("evil()") && !result.Text.Contains("color:red"), "HTML tags/scripts/styles stripped");
        Check(result.HasPluginDescription, "reports plugin description");
        Check(result.Sources.Contains("README.md") && result.Sources.Contains("说明.txt") && result.Sources.Contains("description.html"), "collects source names");
        Check(result.Text.Length <= ModContextLimits.MaxChars, "context respects max length");

        var capped = ModContextLoader.BuildAutoContext(plugin, 120);
        Check(capped.Text.Length <= 120 && capped.Text.EndsWith("…"), "auto context truncates to requested length");

        // Standalone FOMOD info.xml (no header description, no README).
        var fomodDir = TempDir("modctx_fomod");
        var fomodPlugin = Path.Combine(fomodDir, "FomodOnly.esp");
        File.WriteAllText(fomodPlugin, "dummy");
        Directory.CreateDirectory(Path.Combine(fomodDir, "fomod"));
        File.WriteAllText(Path.Combine(fomodDir, "fomod", "info.xml"), "<fomod><moduleName>Ember</moduleName><description>FOMOD description: rebuilds the lighthouse.</description></fomod>", Encoding.UTF8);
        var fomodResult = ModContextLoader.BuildAutoContext(new PluginInfo { FilePath = fomodPlugin, FileName = "FomodOnly.esp", Stem = "FomodOnly" });
        Contains("FOMOD description: rebuilds the lighthouse.", fomodResult.Text, "FOMOD info.xml description");
        Check(fomodResult.Sources.Contains("info.xml"), "FOMOD source listed");

        // No description anywhere -> empty context, not a placeholder paragraph.
        var emptyDir = TempDir("modctx_empty");
        var emptyPlugin = Path.Combine(emptyDir, "Bare.esp");
        File.WriteAllText(emptyPlugin, "dummy");
        var empty = ModContextLoader.BuildAutoContext(new PluginInfo { FilePath = emptyPlugin, FileName = "Bare.esp", Stem = "Bare" });
        Check(empty.Text.Length == 0 && empty.Sources.Count == 0 && !empty.HasPluginDescription, "no background yields empty context");

        var html = ModContextLoader.ReadContextFile(Path.Combine(dir, "description.html"));
        Check(html.Contains("Ember Keep") && html.Contains("mystery") && !html.Contains("<h1>") && !html.Contains("evil"), "ReadContextFile strips HTML");

        // Prompt integration: background appears before the payload in user prompt and is explained in the system prompt.
        var options = new LlmOptions { Provider = "Ollama", Model = "test-model", ModContext = "A mystery mod set in a lighthouse." };
        var system = PromptBuilder.BuildSystemPrompt(options);
        Contains("Mod 背景", system, "system prompt explains mod background");
        var request = new[] { new TranslationRequestItem { Id = 1, Type = "DIAL FULL", Text = "Hello there." } };
        var withContext = PromptBuilder.BuildUserPrompt(request, Array.Empty<GlossaryMatch>(), options.ModContext);
        Contains("【Mod 背景（帮助理解语境，不要翻译或复述）】", withContext, "user prompt background heading");
        Contains("A mystery mod set in a lighthouse.", withContext, "user prompt background content");
        Check(withContext.IndexOf("【Mod 背景", StringComparison.Ordinal) < withContext.IndexOf("【待翻译文本】", StringComparison.Ordinal), "background precedes payload");
        var withoutContext = PromptBuilder.BuildUserPrompt(request, Array.Empty<GlossaryMatch>(), null);
        Check(!withoutContext.Contains("【Mod 背景"), "no background section when context is empty");
        var huge = PromptBuilder.BuildUserPrompt(request, Array.Empty<GlossaryMatch>(), new string('X', 8000));
        Check(!huge.Contains(new string('X', ModContextLimits.MaxChars + 1)), "prompt builder caps background length");
    }

    private sealed class MockNexusHandler : HttpMessageHandler
    {
        public HttpMethod? LastMethod { get; private set; }
        public string? LastUrl { get; private set; }
        public string? LastApiKey { get; private set; }
        public string? LastBody { get; private set; }
        public int Requests { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string ErrorBody { get; set; } = "{}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastMethod = request.Method;
            LastUrl = request.RequestUri!.ToString();
            LastApiKey = request.Headers.TryGetValues("apikey", out var values) ? values.FirstOrDefault() : null;
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Status != HttpStatusCode.OK && Status != HttpStatusCode.NoContent)
                return new HttpResponseMessage(Status) { Content = new StringContent(ErrorBody, Encoding.UTF8, "application/problem+json") };
            if (request.Method == HttpMethod.Patch)
                return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent(string.Empty) };
            const string json = "{\"data\":{\"id\":\"7318624411518\",\"game_scoped_id\":\"139134\",\"game_id\":\"1704\",\"name\":\"Unofficial Chinese Translation for Skyrim Special Edition By With Light\",\"description\":\"[b]Hello[/b] from [url=https://example.com]the team[/url].\",\"version\":\"1.7\",\"author\":\"With Light\",\"uploader\":{\"id\":\"1\",\"name\":\"WithLight\"}}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static void TestNexusApi()
    {
        Check(NexusUrlParser.TryParse("https://www.nexusmods.com/skyrimspecialedition/mods/139134?tab=description", out var game, out var id, out _) && game == "skyrimspecialedition" && id == "139134", "parse standard Nexus mod URL");
        Check(NexusUrlParser.TryParse("nexusmods.com/skyrimspecialedition/mods/139134/", out game, out id, out _) && game == "skyrimspecialedition" && id == "139134", "parse URL without scheme/trailing slash");
        Check(NexusUrlParser.TryParse("https://www.nexusmods.com/games/skyrimspecialedition/mods/139134", out game, out id, out _) && game == "skyrimspecialedition" && id == "139134", "parse /games/ URL variant");
        Check(NexusUrlParser.TryParse("skyrimspecialedition:139134", out game, out id, out _) && game == "skyrimspecialedition" && id == "139134", "parse compact game:id form");
        Check(!NexusUrlParser.TryParse("https://example.com/skyrimspecialedition/mods/139134", out _, out _, out var urlError) && urlError.Contains("Nexus"), "reject non-Nexus URL");
        Check(!NexusUrlParser.TryParse("", out _, out _, out _), "reject empty URL");
        Check(!NexusUrlParser.TryParse("https://www.nexusmods.com/skyrimspecialedition/mods/abc", out _, out _, out _), "reject non-numeric mod id");

        var plain = NexusTextUtil.BbcodeToPlainText("[b]Bold[/b] and [url=https://example.com]a link[/url][img]https://img/x.png[/img]\n[center]Title[/center]\n[list][*]One[*]Two[/list]\n[quote]Quoted[/quote][size=4]Big[/size] [color=#fff]Red[/color] [spoiler]Secret[/spoiler][br]Next line [url]https://bare.example[/url]");
        Check(plain.Contains("Bold") && plain.Contains("a link") && plain.Contains("Title") && plain.Contains("• One") && plain.Contains("• Two"), "BBCode formatting converted to readable text");
        Check(plain.Contains("Quoted") && plain.Contains("Big") && plain.Contains("Red") && plain.Contains("Secret") && plain.Contains("Next line") && plain.Contains("https://bare.example"), "BBCode content preserved");
        Check(!plain.Contains("[b]") && !plain.Contains("[/url]") && !plain.Contains("https://img/x.png") && !plain.Contains("[list]"), "BBCode tags/images stripped");
        var mixed = NexusTextUtil.BbcodeToPlainText("[b]Hello[/b]<br />World<br/>Again<p>Paragraph &amp; more</p>");
        Check(!mixed.Contains("<br") && !mixed.Contains("<p>") && mixed.Contains("Hello") && mixed.Contains("World") && mixed.Contains("Paragraph & more"), "HTML mixed into BBCode is cleaned");

        using var handler = new MockNexusHandler();
        var http = new HttpClient(handler);
        using var client = new NexusClient(http);
        var options = new NexusOptions { ApiKey = "secret-key", BaseUrl = "https://api.example.test/v3", TimeoutSeconds = 20 };

        var page = client.GetModAsync("skyrimspecialedition", "139134", options).GetAwaiter().GetResult();
        Equal(HttpMethod.Get, handler.LastMethod, "GET used for read");
        Equal("https://api.example.test/v3/games/skyrimspecialedition/mods/139134", handler.LastUrl, "read endpoint URL");
        Equal("secret-key", handler.LastApiKey, "apikey header sent on read");
        Equal("7318624411518", page.GlobalId, "global id parsed");
        Equal("139134", page.GameScopedId, "game scoped id parsed");
        Equal("1.7", page.Version, "version parsed");
        Equal("With Light", page.Author, "author parsed");
        Equal("WithLight", page.UploaderName, "uploader parsed");
        Equal("Hello from the team.", page.PlainDescription, "plain description cleaned");
        Equal("https://www.nexusmods.com/skyrimspecialedition/mods/139134", page.PageUrl, "page URL built");

        // Writing only sends fields present in the request; no summary unless explicitly provided.
        client.EditModAsync(page.GlobalId, null, "[b]你好[/b] [url=https://example.com]团队[/url]", options).GetAwaiter().GetResult();
        Equal(HttpMethod.Patch, handler.LastMethod, "PATCH used for write");
        Equal("https://api.example.test/v3/mods/7318624411518", handler.LastUrl, "write endpoint URL");
        Equal("secret-key", handler.LastApiKey, "apikey header sent on write");
        using (var doc = JsonDocument.Parse(handler.LastBody!))
        {
            Equal("[b]你好[/b] [url=https://example.com]团队[/url]", doc.RootElement.GetProperty("description").GetString(), "description written");
            Check(!doc.RootElement.TryGetProperty("summary", out _), "summary omitted when not provided");
        }
        client.EditModAsync(page.GlobalId, "中文简介", "新描述", options).GetAwaiter().GetResult();
        using (var doc = JsonDocument.Parse(handler.LastBody!))
        {
            Equal("中文简介", doc.RootElement.GetProperty("summary").GetString(), "summary written when provided");
            Equal("新描述", doc.RootElement.GetProperty("description").GetString(), "description written with summary");
        }

        var before = handler.Requests;
        var noKey = new NexusOptions { ApiKey = "", BaseUrl = options.BaseUrl };
        var ex = Throws<NexusException>(() => client.EditModAsync(page.GlobalId, null, "x", noKey).GetAwaiter().GetResult(), "write without API key refused");
        Check(ex.Kind == NexusErrorKind.Configuration && ex.Message.Contains("API Key"), "missing key error explains requirement");
        Equal(before, handler.Requests, "no HTTP request without API key");
        var blankSummary = Throws<NexusException>(() => client.EditModAsync(page.GlobalId, "   ", "x", options).GetAwaiter().GetResult(), "blank summary rejected");
        Check(blankSummary.Kind == NexusErrorKind.Validation, "blank summary validation kind");
        Throws<NexusException>(() => client.EditModAsync(page.GlobalId, null, null, options).GetAwaiter().GetResult(), "no fields rejected");

        handler.Status = HttpStatusCode.Forbidden; handler.ErrorBody = "{\"title\":\"Forbidden\",\"detail\":\"Not a team member\"}";
        var forbidden = Throws<NexusException>(() => client.EditModAsync(page.GlobalId, null, "x", options).GetAwaiter().GetResult(), "403 mapped");
        Check(forbidden.Kind == NexusErrorKind.Forbidden && forbidden.Message.Contains("团队"), "403 write message explains team permission");
        handler.Status = HttpStatusCode.Unauthorized; handler.ErrorBody = "{}";
        Check(Throws<NexusException>(() => client.GetModAsync("skyrimspecialedition", "139134", options).GetAwaiter().GetResult(), "401 mapped").Kind == NexusErrorKind.Auth, "401 auth kind");
        handler.Status = HttpStatusCode.NotFound; handler.ErrorBody = "{\"detail\":\"Missing\"}";
        Check(Throws<NexusException>(() => client.GetModAsync("skyrimspecialedition", "139134", options).GetAwaiter().GetResult(), "404 mapped").Kind == NexusErrorKind.NotFound, "404 not found kind");
        handler.Status = (HttpStatusCode)451; handler.ErrorBody = "{}";
        Check(Throws<NexusException>(() => client.GetModAsync("skyrimspecialedition", "139134", options).GetAwaiter().GetResult(), "451 mapped").Kind == NexusErrorKind.AdultContent, "451 adult content kind");
        handler.Status = HttpStatusCode.TooManyRequests; handler.ErrorBody = "{}";
        Check(Throws<NexusException>(() => client.GetModAsync("skyrimspecialedition", "139134", options).GetAwaiter().GetResult(), "429 mapped").Kind == NexusErrorKind.RateLimit, "429 rate limit kind");
    }

    private static void TestChecksAndParser()
    {
        Check(TranslationChecks.CheckModelOutput("Hello <b>world</b>", "你好 <b>世界</b>").Count == 0, "valid output passes");
        Check(TranslationChecks.CheckModelOutput("Hello <b>world</b>", "你好 世界").Count > 0, "missing tag fails");
        Check(TranslationChecks.CheckModelOutput("Line 1\nLine 2", "第一行第二行").Count > 0, "lost newline fails");
        Check(TranslationChecks.CheckModelOutput("<font face='x'>\nHello\n</font>\n\n", "<font face='x'>\n你好\n</font>").Count == 0, "trailing blank lines are not a required structure");
        Check(TranslationChecks.CheckModelOutput("Paragraph one.\n\nParagraph two.", "第一段。第二段。").Count > 0, "internal paragraph blank line is required");
        Check(TranslationChecks.ComputeWarnings("Line 1\r\nLine 2\r\n", "第一行\n第二行").Count == 0, "no warning for trailing newline only");
        Check(TranslationChecks.CheckModelOutput("Hello", "Hello").Count > 0, "same text fails");
        Check(TranslationChecks.CheckModelOutput("Hello", "").Count > 0, "empty fails");
        Check(TranslationChecks.CheckModelOutput("Hello", "Bonjour").Count > 0, "no Chinese fails");
        Check(TranslationChecks.CheckModelOutput("100%", "100%", strictTokens: true).Count == 0, "non-text needs no Chinese");
        Check(!TextUtil.NeedsTranslation("<Alias=Player>."), "alias-only text needs no translation");
        Check(!TextUtil.NeedsTranslation("<font face='$HandwrittenFont'>123</font>"), "tag+number text needs no translation");
        Check(TextUtil.NeedsTranslation("<Alias=Player> has arrived."), "text with words outside tags still needs translation");
        Check(TextUtil.NeedsTranslation("こんにちは世界"), "Japanese with kana and kanji needs translation");
        Check(TextUtil.NeedsTranslation("こんにちは"), "kana-only Japanese needs translation");
        Check(TextUtil.NeedsTranslation("竜の花"), "Japanese with kanji and hiragana needs translation");
        Check(TextUtil.NeedsTranslation("龍裔"), "Han-only text is no longer detected as already Chinese");
        Check(TextUtil.NeedsTranslation("안녕하세요"), "Korean text needs translation");
        Check(!TextUtil.NeedsTranslation("DMCO"), "all-caps acronym is kept as-is");
        Check(!TextUtil.NeedsTranslation("CGO/DWB"), "acronym pair is kept as-is");
        Check(!TextUtil.NeedsTranslation("TrueHUD"), "CamelCase mod name is kept as-is");
        Check(!TextUtil.NeedsTranslation("TrueHUD API"), "mod name plus acronym is kept as-is");
        Check(TextUtil.NeedsTranslation("Timed Block"), "normal title-case label still needs translation");
        Check(TextUtil.NeedsTranslation("Elden Counter"), "ordinary title-case words still need translation");
        Check(TextUtil.NeedsTranslation("BattleAxe/Warhammer"), "mixed CamelCase/slash phrase still needs translation");
        var jpItem = new TranslationItem { Original = "こんにちは世界" };
        Check(!TranslationChecks.TryClassifySkipped(jpItem), "Japanese item is not skipped as already Chinese");
        Check(TranslationChecks.CheckModelOutput("こんにちは世界", "你好世界").Count == 0, "Japanese translated to Simplified Chinese passes checks");
        Check(TranslationChecks.CheckModelOutput("こんにちは世界", "こんにちは世界").Count > 0, "unchanged Japanese output fails checks");
        Check(TranslationChecks.CheckModelOutput("竜の花", "龙之花").Count == 0, "Japanese kanji+hiragana translation passes checks");
        var aliasOnly = new TranslationItem { Original = "<Alias=Player>." };
        Check(TranslationChecks.TryClassifySkipped(aliasOnly) && aliasOnly.Source == TranslationSource.NoText && aliasOnly.Translation == "<Alias=Player>.", "alias-only item copied unchanged");
        var needsWords = new TranslationItem { Original = "<Alias=Player> has arrived." };
        Check(!TranslationChecks.TryClassifySkipped(needsWords), "words outside tags are not skipped");
        Check(TextUtil.DescribeTokenMismatch("<font face='$HandwrittenFont'>Hi</font>", "<font face='$HandwrittenFont'>嗨") != null, "mismatch description");
        Check(TextUtil.DescribeTokenMismatch("<b>Hi</b>", "嗨 <b>世界</b>") == null, "token multiset equal ignoring order");

        var map = ResponseParser.Parse("```json\n{\"translations\":[{\"id\":1,\"translation\":\"你好\"},{\"id\":2,\"translation\":\"世界\"}]}\n```", new[] { 1, 2 });
        Equal("你好", map[1], "fenced wrapper JSON");
        Equal("世界", map[2], "fenced wrapper JSON 2");

        map = ResponseParser.Parse("<think>hmm {bad}</think>[{\"id\":5,\"text\":\"甲\"}]", new[] { 5 });
        Equal("甲", map[5], "think block stripped, array parsed");

        map = ResponseParser.Parse("{\"5\":\"甲\",\"6\":{\"translation\":\"乙\"}}", new[] { 5, 6 });
        Equal("乙", map[6], "keyed object");

        map = ResponseParser.Parse("{\"translations\":[\"第一\",\"第二\"]}", new[] { 10, 11 });
        Equal("第二", map[11], "ordered string array");

        map = ResponseParser.Parse("prefix text {\"translations\":[{\"id\":7,\"translation\":\"丙\"}]} suffix", new[] { 7 });
        Equal("丙", map[7], "bracket extraction with prose");

        Throws<FormatException>(() => ResponseParser.Parse("not json at all", new[] { 1 }), "garbage throws FormatException");
    }

    private static TranslationItem Item(string formId, string type, int? index, string original, string? translation)
        => new() { FormId = formId, TypeKey = type, Index = index, EditorId = type == "GMST DATA" ? "sTest" : null, Original = original, Translation = translation, Source = translation == null ? TranslationSource.Pending : TranslationSource.Dictionary };

    private static void TestDsdValidator()
    {
        var items = new List<TranslationItem>
        {
            Item("0x000800|Demo.esp", "FLOR FULL", null, "Flower", "花"),
            Item("0x000801|Demo.esp", "INFO NAM1", 2, "Hello <b>you</b>", "你好 <b>你</b>"),
            Item("0x000802|Demo.esp", "GMST DATA", null, "Setting", "设置"),
        };
        var bytes = DsdJsonWriter.SerializeToUtf8Bytes(DsdJsonWriter.CreateEntries(items));
        Check(!(bytes[0] == 0xEF && bytes[1] == 0xBB), "writer emits no BOM");
        var ok = DsdValidator.ValidateBytes(bytes, "Demo.esp", items);
        Check(ok.IsValid, "valid JSON: " + string.Join("; ", ok.Errors));
        Equal(3, ok.EntryCount, "entry count");
        var json = Encoding.UTF8.GetString(bytes);
        Contains("\"form_id\": \"0x000800|Demo.esp\"", json, "readable JSON");
        Contains("\"type\": \"GMST DATA\"", json, "GMST type");
        Contains("\"editor_id\": \"sTest\"", json, "GMST editor id");
        Check(!json.Contains("\"original\""), "writer omits deprecated original");
        Check(!json.Contains("\\u"), "Chinese text is not needlessly unicode-escaped");

        Check(!DsdValidator.ValidateBytes(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bytes).ToArray()).IsValid, "BOM rejected");
        Check(!DsdValidator.ValidateJson("{}").IsValid, "root must be array");
        Check(!DsdValidator.ValidateJson("[]").IsValid, "empty array rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"KYWD FULL\",\"string\":\"关键词\"}]").IsValid, "unsupported type rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"INFO NAM1\",\"string\":\"你好\"}]").IsValid, "missing index rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"FLOR FULL\",\"index\":0,\"string\":\"花\"}]").IsValid, "unexpected index rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"GMST DATA\",\"string\":\"设置\"}]").IsValid, "GMST needs editor_id");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"FLOR FULL\",\"string\":\"\"}]").IsValid, "empty string rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000000|Demo.esp\",\"type\":\"FLOR FULL\",\"string\":\"花\"}]").IsValid, "zero form id rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x800|Demo.esp\",\"type\":\"FLOR FULL\",\"string\":\"花\"}]").IsValid, "non-canonical form_id rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"FLOR FULL\",\"string\":\"花\",\"foo\":1}]").IsValid, "unknown property rejected");
        Check(!DsdValidator.ValidateJson("[{\"form_id\":\"0x000800|Demo.esp\",\"type\":\"FLOR FULL\",\"string\":\"花\"},{\"form_id\":\"0X000800|demo.esp\",\"type\":\"FLOR FULL\",\"string\":\"花2\"}]").IsValid, "duplicate key rejected");

        var incomplete = new List<TranslationItem> { Item("0x000800|Demo.esp", "FLOR FULL", null, "Flower", null) };
        var r = DsdValidator.ValidateJson(Encoding.UTF8.GetString(bytes), null, incomplete);
        Check(!r.IsValid && r.Errors.Any(e => e.Contains("不完整") || e.Contains("缺少条目")), "completeness check catches missing translation");

        var mismatched = items.Select(i => new TranslationItem { FormId = i.FormId, TypeKey = i.TypeKey, Index = i.Index, EditorId = i.EditorId, Source = i.Source, State = i.State, Translation = i.Translation }).ToList();
        mismatched[0].Translation = "不同的花";
        Check(!DsdValidator.ValidateJson(json, null, mismatched).IsValid, "mismatched translation rejected");

        var noEditor = new List<TranslationItem> { new() { FormId = "0x000802|Demo.esp", TypeKey = "GMST DATA", Original = "x", Translation = "设置" } };
        Throws<InvalidOperationException>(() => DsdJsonWriter.CreateEntries(noEditor), "writer refuses GMST without editor id");
        Throws<InvalidOperationException>(() => DsdJsonWriter.CreateEntries(new List<TranslationItem> { Item("0x000800|Demo.esp", "FLOR FULL", null, "Flower", null) }), "writer refuses incomplete items");
    }

    private static void TestTranslationMemory()
    {
        // 1. Response parser extracts optional "terms" alongside translations (array, object map, wrapper).
        var parsed = ResponseParser.ParseResponse("{\"translations\":[{\"id\":1,\"translation\":\"星怒\"}],\"terms\":[{\"source\":\"Star Fury\",\"target\":\"星怒\"},{\"source\":\"Fury\",\"target\":\"星怒\"}]}", new[] { 1 });
        Equal("星怒", parsed.Translations[1], "parsed translation with terms");
        Equal(2, parsed.Terms.Count, "parsed term count");
        Equal("Star Fury", parsed.Terms[0].Source, "parsed term source");
        Equal("星怒", parsed.Terms[0].Target, "parsed term target");
        var parsedMap = ResponseParser.ParseResponse("Result: {\"translations\":[{\"id\":2,\"translation\":\"霜之哀伤\"}],\"terms\":{\"Frostmourne\":\"霜之哀伤\"}}", new[] { 2 });
        Equal("霜之哀伤", parsedMap.Terms.Single().Target, "terms as object map");
        var parsedNoTerms = ResponseParser.ParseResponse("{\"translations\":[{\"id\":3,\"translation\":\"你好\"}]}", new[] { 3 });
        Equal(0, parsedNoTerms.Terms.Count, "response without terms still parses");

        // 2. Memory service: record, dedupe, conflict protection, relevance matching, persistence, clear.
        var memDir = TempDir("memory_unit");
        var memFile = Path.Combine(memDir, "translation_memory.json");
        var memory = new TranslationMemoryService(memFile);
        memory.Load();
        var scope = TranslationMemoryService.ScopeKey(@"C:\Games\MemoryTest.esp");
        var pluginPath = @"C:\Games\MemoryTest.esp";
        Equal(0, memory.CountTerms(scope), "new memory empty");
        Equal(2, memory.RecordTerms(scope, pluginPath, "sha1", new[]
        {
            new MemoryTerm { Source = "Star Fury", Target = "星怒", Kind = "name" },
            new MemoryTerm { Source = "Whiterun", Target = "白漫城", Kind = "model" },
        }), "two terms recorded");
        Equal(1, memory.RecordTerms(scope, pluginPath, "sha1", new[] { new MemoryTerm { Source = "Star Fury", Target = "星怒" } }), "same translation confirms existing term");
        Equal(0, memory.RecordTerms(scope, pluginPath, "sha1", new[] { new MemoryTerm { Source = "Star Fury", Target = "星怒之剑" } }), "conflicting automatic candidate rejected");
        Equal("星怒", memory.GetTerms(scope).Single(t => t.Source == "Star Fury").Target, "first established target kept");
        var relevant = memory.FindRelevant(scope, new[] { "The Star Fury FX burns." });
        Check(relevant.Any(g => g.Source == "Star Fury" && g.Target == "星怒" && g.SourceName == "跨批次术语记忆"), "relevant memory term selected");
        Check(!relevant.Any(g => g.Source == "Whiterun"), "unrelated memory term not injected");
        memory.RecordTerms(scope, pluginPath, "sha1", new[] { new MemoryTerm { Source = "Star", Target = "星" } });
        Check(!memory.FindRelevant(scope, new[] { "Starfury blade" }).Any(g => g.Source == "Star"), "Latin memory term only matches whole words");
        Check(!memory.FindRelevant(scope, new[] { "Star Fury FX" }).Any(g => g.Source == "Whiterun"), "relevant list stays limited to present terms");
        Check(memory.UpdateFromManualEdit(scope, pluginPath, "sha1", "Star Fury", "星怒之剑", addIfMissing: true), "manual edit updates memory term");
        Equal("星怒之剑", memory.FindRelevant(scope, new[] { "Star Fury FX" }).Single(g => g.Source == "Star Fury").Target, "manual edit target visible for later batches");
        Equal("manual", memory.GetTerms(scope).Single(t => t.Source == "Star Fury").Kind, "manual edit marks term kind");
        var memoryReloaded = new TranslationMemoryService(memFile);
        memoryReloaded.Load();
        Equal(3, memoryReloaded.CountTerms(scope), "memory persisted to disk");
        Check(memoryReloaded.GetTerms(scope).Any(t => t.Source == "Star Fury" && t.Target == "星怒之剑" && t.Kind == "manual"), "persisted manual memory term");
        memoryReloaded.ClearAll();
        Equal(0, memoryReloaded.TotalTermCount, "clear all memory");
        var memoryCleared = new TranslationMemoryService(memFile);
        memoryCleared.Load();
        Equal(0, memoryCleared.TotalTermCount, "cleared memory persisted");

        // 3. Prompt structure: system prompt asks for terms + explains memory priority; user prompt section order.
        var promptSettings = SettingsFor("Ollama", TempDir("memory_prompt"));
        var systemPrompt = PromptBuilder.BuildSystemPrompt(promptSettings.ToLlmOptions());
        Contains("\"terms\"", systemPrompt, "system prompt requests optional terms array");
        Contains("已确定译名", systemPrompt, "system prompt explains cross-batch memory priority");
        var userWithMemory = PromptBuilder.BuildUserPrompt(
            new[] { new TranslationRequestItem { Id = 1, Type = "WEAP DESC", EditorId = "StarFuryFx", Text = "Star Fury FX" } },
            Array.Empty<GlossaryMatch>(), null,
            new[] { new GlossaryMatch { Source = "Star Fury", Target = "星怒", SourceName = "跨批次术语记忆" } });
        Contains("【已确定译名（前文已采用，尽量保持一致）】", userWithMemory, "user prompt memory heading");
        Contains("- Star Fury => 星怒", userWithMemory, "user prompt memory entry");
        Check(userWithMemory.IndexOf("【已确定译名", StringComparison.Ordinal) < userWithMemory.IndexOf("【待翻译文本】", StringComparison.Ordinal), "memory section precedes payload");

        // 4. Pipeline integration: batch 1 remembers terms; batch 2 gets relevant memory; common/un-evidenced terms rejected; persists across reopen.
        var pipeDir = TempDir("memory_pipe");
        var tb = new TermbaseService(Path.Combine(pipeDir, "tb.json.gz"));
        tb.Load();
        var dictPath = Path.Combine(pipeDir, "memory_terms.tsv");
        File.WriteAllText(dictPath, "original\ttranslation\nFury\t愤怒术\nThe crowd was driven into a fury by the storm.\t人群被暴风雨激怒了。\nHe could not hide his fury after the battle.\t战斗结束后他无法掩饰怒火。\nShe felt a sudden fury rise within her.\t她感到一股突如其来的怒火。\n", new UTF8Encoding(false));
        tb.ImportAsync(dictPath).GetAwaiter().GetResult();
        Check(tb.Index.IsCommonWord("Fury"), "common-word index exposes Fury");
        Check(!tb.Index.IsCommonWord("Star Fury"), "multi-word phrase is not a common word");

        var pipeMemoryFile = Path.Combine(pipeDir, "translation_memory.json");
        var pipeMemory = new TranslationMemoryService(pipeMemoryFile);
        pipeMemory.Load();
        var handler = new MockLlmHandler
        {
            IsOllama = true,
            Overrides = new Dictionary<string, string>
            {
                ["Star Fury"] = "星怒",
                ["Meteor"] = "流星",
                ["Star Fury FX"] = "星怒特效",
                ["Star Fury Ability"] = "星怒能力",
            },
            ModelTerms = new List<(string, string)>
            {
                ("Star Fury", "星怒"),
                ("Fury", "星怒"),
                ("FakeTermNotInSource", "假词"),
            },
        };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client, pipeMemory);
        var plugin = new PluginInfo
        {
            FilePath = Path.Combine(pipeDir, "MemoryTest.esp"), FileName = "MemoryTest.esp", Stem = "MemoryTest", Sha256 = new string('a', 64),
        };
        var memoryScope = TranslationMemoryService.ScopeKey(plugin.FilePath);
        var settings = SettingsFor("Ollama", TempDir("memory_out"));
        settings.BatchSize = 2;
        settings.AutoExport = false;
        var items = new List<TranslationItem>
        {
            new() { Id = 0, FormId = "0x000800|MemoryTest.esp", OwnerPlugin = "MemoryTest.esp", LocalFormId = 0x800, RecordType = "WEAP", FieldType = "FULL", TypeKey = "WEAP FULL", EditorId = "StarFury", Original = "Star Fury", RecordOrder = 0 },
            new() { Id = 1, FormId = "0x000801|MemoryTest.esp", OwnerPlugin = "MemoryTest.esp", LocalFormId = 0x801, RecordType = "PROJ", FieldType = "FULL", TypeKey = "PROJ FULL", EditorId = "Meteor", Original = "Meteor", RecordOrder = 1 },
            new() { Id = 2, FormId = "0x000802|MemoryTest.esp", OwnerPlugin = "MemoryTest.esp", LocalFormId = 0x802, RecordType = "WEAP", FieldType = "DESC", TypeKey = "WEAP DESC", EditorId = "StarFuryDesc", Original = "Star Fury FX", RecordOrder = 2 },
            new() { Id = 3, FormId = "0x000803|MemoryTest.esp", OwnerPlugin = "MemoryTest.esp", LocalFormId = 0x803, RecordType = "SPEL", FieldType = "FULL", TypeKey = "SPEL FULL", EditorId = "StarFuryAbility", Original = "Star Fury Ability", RecordOrder = 3 },
        };
        var result = pipeline.TranslateAndFinalizeAsync(items, plugin, Array.Empty<string>(), settings, tb.Index, false, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(result.Complete, "memory pipeline completes: " + result.Message);
        Equal(0, result.Counts.Errors, "no errors with memory enabled");
        Equal("星怒", items[0].Translation, "first batch name translated");
        Equal("星怒特效", items[2].Translation, "second batch description translated");
        Check(handler.UserPrompts.Count >= 2, "two batches were sent");
        Check(!handler.UserPrompts[0].Contains("【已确定译名", StringComparison.Ordinal), "first batch has no memory section");
        Check(handler.UserPrompts.Skip(1).Any(p => p.Contains("【已确定译名（前文已采用，尽量保持一致）】", StringComparison.Ordinal) && p.Contains("- Star Fury => 星怒", StringComparison.Ordinal)), "later batch injects remembered term");
        var remembered = pipeMemory.GetTerms(memoryScope);
        Check(remembered.Any(t => t.Source == "Star Fury" && t.Target == "星怒"), "established name remembered");
        Check(!remembered.Any(t => t.Source == "Fury"), "common-word term Fury not remembered");
        Check(!remembered.Any(t => t.Source == "FakeTermNotInSource"), "un-evidenced model term rejected");
        Check(remembered.All(t => t.Source == "Star Fury" || t.Source == "Meteor" || t.Source == "Star Fury Ability"), "only validated terms remembered: " + string.Join(", ", remembered.Select(t => t.Source)));

        // Reopen from disk with a fresh memory service: first batch of a new run already receives the persisted hint.
        var reopened = new TranslationMemoryService(pipeMemoryFile);
        reopened.Load();
        var handler2 = new MockLlmHandler { IsOllama = true, Overrides = new Dictionary<string, string> { ["Star Fury FX"] = "星怒特效" } };
        using var client2 = new LlmClient(new HttpClient(handler2));
        var pipeline2 = new LocalizationPipeline(client2, reopened);
        var item2 = new TranslationItem { Id = 0, FormId = "0x000810|MemoryTest.esp", OwnerPlugin = "MemoryTest.esp", LocalFormId = 0x810, RecordType = "WEAP", FieldType = "DESC", TypeKey = "WEAP DESC", EditorId = "StarFuryDesc2", Original = "Star Fury FX", RecordOrder = 0 };
        var result2 = pipeline2.TranslateAndFinalizeAsync(new[] { item2 }, plugin, Array.Empty<string>(), settings, tb.Index, false, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(result2.Complete, "second run with reopened memory completes: " + result2.Message);
        Check(handler2.UserPrompts[0].Contains("【已确定译名", StringComparison.Ordinal) && handler2.UserPrompts[0].Contains("- Star Fury => 星怒", StringComparison.Ordinal), "persisted memory injected into first batch after reopen");
    }

    private static void TestMcmAnchorsAndHints()
    {
        // 1. Per-item MCM role hints.
        Equal("MCM 页面标题（2–8 字短名词，例如 Timed Block）", PromptBuilder.DescribeItemHint("MCM TXT", "$Val_TimedBlocking_Page_Text", true), "page title hint");
        Contains("悬停帮助说明", PromptBuilder.DescribeItemHint("MCM TXT", "$Val_TimedBlocking_Time_Help", true)!, "help paragraph hint");
        Contains("按键绑定说明", PromptBuilder.DescribeItemHint("MCM TXT", "$Val_DwTimedBlocking_Key_help", true)!, "key help hint");
        Contains("补丁/兼容功能名称", PromptBuilder.DescribeItemHint("MCM TXT", "$Val_EC_Damage_OptionText", true)!, "option/patch name hint");
        Contains("短标签", PromptBuilder.DescribeItemHint("MCM TXT", "$Val_TrueHudAPI_Text", true)!, "short label hint");
        Contains("状态/数值", PromptBuilder.DescribeItemHint("MCM TXT", "$Val_TrueHUDAPI_Obtained_ValueText", true)!, "value label hint");
        Check(PromptBuilder.DescribeItemHint("WEAP FULL", "StarFury", false) == null, "DSD items do not carry an MCM hint");
        var hintedRequest = new[]
        {
            new TranslationRequestItem
            {
                Id = 1, Type = "MCM TXT", EditorId = "$Val_TimedBlocking_Page_Text", Text = "Timed Block",
                Hint = PromptBuilder.DescribeItemHint("MCM TXT", "$Val_TimedBlocking_Page_Text", true),
            },
        };
        var hintedPrompt = PromptBuilder.BuildUserPrompt(hintedRequest, Array.Empty<GlossaryMatch>(), null);
        Contains("\"hint\":\"MCM 页面标题", hintedPrompt, "prompt JSON includes per-item hint");
        var plainPrompt = PromptBuilder.BuildUserPrompt(new[] { new TranslationRequestItem { Id = 1, Type = "WEAP FULL", Text = "Star Fury" } }, Array.Empty<GlossaryMatch>(), null);
        Check(!plainPrompt.Contains("\"hint\""), "null hint is omitted from prompt JSON");

        // 2. Label-first anchor pass, MCM label memory, duplicate-label unification, page/key-prefix grouping.
        var dir = TempDir("anchors");
        var tb = new TermbaseService(Path.Combine(dir, "tb.json.gz"));
        tb.Load();
        var dictPath = Path.Combine(dir, "terms.tsv");
        File.WriteAllText(dictPath,
            "original\ttranslation\nFury\t愤怒术\n" +
            "The crowd was driven into a fury by the storm.\t人群被暴风雨激怒了。\n" +
            "He could not hide his fury after the battle.\t战斗结束后他无法掩饰怒火。\n" +
            "She felt a sudden fury rise within her.\t她感到一股突如其来的怒火。\n" +
            "The storm broke the old bridge.\t暴风雨毁坏了旧桥。\n" +
            "They waited for the storm to pass.\t他们等待暴风雨过去。\n" +
            "A great storm crossed the valley.\t一场大风暴掠过了山谷。\n", new UTF8Encoding(false));
        tb.ImportAsync(dictPath).GetAwaiter().GetResult();
        Check(tb.Index.IsCommonWord("Storm") && tb.Index.Lookup("Storm") == null, "Storm is a common word without exact dictionary entry");

        var memory = new TranslationMemoryService(Path.Combine(dir, "memory.json"));
        memory.Load();
        var handler = new MockLlmHandler
        {
            IsOllama = true,
            IdOverrides = new Dictionary<int, string>
            {
                [0] = "时机格挡",
                [1] = "定时格挡", // same English as id 0, different output; anchors must unify to the first/earliest
                [2] = "弹反",
                [3] = "风暴",
                [4] = "时机格挡帮助一",
                [5] = "时机格挡帮助二",
                [6] = "弹反时机说明",
                [7] = "时机格挡眩晕说明",
            },
        };
        using var client = new LlmClient(new HttpClient(handler));
        var service = new TranslationService(client);
        var settings = SettingsFor("Ollama", dir);
        settings.BatchSize = 2;
        const string rel = "Interface/Translations/AnchorTest_English.txt";
        TranslationItem Mcm(int id, int line, string key, string text) => new()
        {
            Id = id, IsMcm = true, McmKey = key, McmRelativePath = rel, McmLineIndex = line,
            FormId = rel, OwnerPlugin = "AnchorTest.esp", RecordType = "MCM", FieldType = "TXT", TypeKey = "MCM TXT",
            EditorId = key, Original = text, RecordOrder = line,
        };
        var items = new List<TranslationItem>
        {
            Mcm(0, 0, "$Val_TimedBlocking_Page_Text", "Timed Block"),        // anchor: page title
            Mcm(1, 1, "$Val_Stun_TimedBlock_Text", "Timed Block"),           // anchor: duplicate English label
            Mcm(2, 2, "$Val_Stun_Parry_Text", "Parry"),                      // anchor: short label
            Mcm(3, 3, "$Val_TimedBlocking_Tackle_Toggle_Text", "Storm"),     // anchor: common word allowed as mcm-label
            Mcm(4, 4, "$Val_TimedBlocking_Time_Help", "Timed Block help one."),
            Mcm(5, 5, "$Val_TimedBlocking_PerfectTime_Help", "Timed Block help two."),
            Mcm(6, 6, "$Val_Stun_Parry_Help", "Parry timing help."),
            Mcm(7, 7, "$Val_Stun_TimedBlock_Help", "Timed Block stun help."),
        };
        var scope = TranslationMemoryService.ScopeKey(Path.Combine(dir, "AnchorTest.esp"));
        var progress = new List<TranslationProgress>();
        service.TranslateAsync(items, settings.ToLlmOptions(), tb.Index, true, p => progress.Add(p), CancellationToken.None, memory, scope, "sha").GetAwaiter().GetResult();

        Check(items.All(i => i.Source == TranslationSource.Model && i.State != TranslationState.Error && !string.IsNullOrEmpty(i.Translation)), "all anchor test items translated");
        Equal("时机格挡", items[0].Translation, "first Timed Block anchor translated");
        Equal("时机格挡", items[1].Translation, "duplicate Timed Block label unified to earliest anchor translation");
        Equal("弹反", items[2].Translation, "Parry anchor translated");
        Equal("风暴", items[3].Translation, "common-word MCM label translated");
        Check(progress.Any(p => p.Message.Contains("正在翻译名称/菜单标签（确定本 Mod 术语基准）", StringComparison.Ordinal)), "anchor phase reported in progress");
        Equal(4, handler.UserPrompts.Count, "2 anchor batches + 2 grouped help batches");
        Check(!handler.UserPrompts[0].Contains("【已确定译名", StringComparison.Ordinal), "first anchor batch has no memory hints yet");
        Check(handler.UserPrompts[1].Contains("- Timed Block => 时机格挡", StringComparison.Ordinal), "second anchor batch reuses first batch label term");
        Check(handler.UserPrompts[2].Contains("Timed Block help one.", StringComparison.Ordinal) && handler.UserPrompts[2].Contains("Timed Block help two.", StringComparison.Ordinal), "same-page help texts stay in the same batch");
        Check(!handler.UserPrompts[2].Contains("Parry timing help.", StringComparison.Ordinal), "help texts from another page are not mixed into this batch");
        Check(handler.UserPrompts[3].Contains("Parry timing help.", StringComparison.Ordinal) && handler.UserPrompts[3].Contains("Timed Block stun help.", StringComparison.Ordinal), "Stun page help texts grouped together");
        Check(handler.UserPrompts[2].Contains("\"hint\":\"MCM 悬停帮助说明", StringComparison.Ordinal), "help items carry help hint in payload");
        Check(handler.UserPrompts[2].Contains("- Timed Block => 时机格挡", StringComparison.Ordinal), "page help batch receives Timed Block anchor term");
        Check(handler.UserPrompts[3].Contains("- Parry => 弹反", StringComparison.Ordinal), "Stun page help batch receives Parry anchor term");
        Check(handler.UserPrompts[3].Contains("- Timed Block => 时机格挡", StringComparison.Ordinal), "Stun page help batch receives Timed Block anchor term");

        var terms = memory.GetTerms(scope);
        Check(terms.Any(t => t.Source == "Timed Block" && t.Target == "时机格挡" && t.Kind == "mcm-label"), "MCM label Timed Block remembered");
        Check(terms.Any(t => t.Source == "Parry" && t.Target == "弹反" && t.Kind == "mcm-label"), "MCM label Parry remembered");
        Check(terms.Any(t => t.Source == "Storm" && t.Target == "风暴" && t.Kind == "mcm-label"), "common-word MCM label Storm remembered as mcm-label");
        Check(terms.All(t => t.Source != "Timed Block help one."), "help sentences are not remembered as terms");
    }

    private sealed class MockLlmHandler : HttpMessageHandler
    {
        public string Mode { get; set; } = "valid"; // valid | garbage | fail | omitOnce
        public bool IsOllama { get; set; } = true;
        public int Requests { get; private set; }
        public int OmitRemaining { get; set; }
        public bool ThrowConnection { get; set; }
        public Dictionary<string, string>? Overrides { get; set; }
        public Dictionary<int, string>? IdOverrides { get; set; }
        public List<(string Source, string Target)>? ModelTerms { get; set; }
        public List<string> UserPrompts { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (ThrowConnection) throw new HttpRequestException("Connection refused (模拟)");
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path.EndsWith("/api/tags")) return Json("{\"models\":[{\"name\":\"mock-qwen:7b\"},{\"name\":\"mock-llama:8b\"}]}");
                if (path.EndsWith("/v1/models")) return Json("{\"data\":[{\"id\":\"mock-openai\"}]}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var messages = doc.RootElement.GetProperty("messages");
            var systemPrompt = messages[0].GetProperty("content").GetString() ?? string.Empty;
            var userPrompt = messages[1].GetProperty("content").GetString() ?? string.Empty;
            if (systemPrompt.Contains("连通性测试"))
            {
                return ChatResponse(IsOllama ? "正常" : "正常");
            }
            UserPrompts.Add(userPrompt);
            if (Mode == "garbage")
            {
                return ChatResponse("I cannot translate this right now.");
            }
            var content = BuildMockTranslation(userPrompt, out var ids, Mode == "echoHomelessWithGlossary" && userPrompt.Contains("【术语参考（优先保持一致）】"), Overrides, IdOverrides);
            if ((Mode == "omitOnce" && OmitRemaining > 0) || (OmitRemaining > 0))
            {
                OmitRemaining--;
                if (ids.Count > 1)
                {
                    // Drop the first translation object from a multi-item batch to trigger a single-item retry.
                    ids.RemoveAt(0);
                    content = BuildResponse(ids, content);
                }
            }
            if (ModelTerms != null && ModelTerms.Count > 0)
            {
                using var mapDoc = JsonDocument.Parse(content);
                var translatedList = new List<object>();
                foreach (var id in ids)
                {
                    var translation = mapDoc.RootElement.TryGetProperty(id.ToString(), out var tv) && tv.ValueKind == JsonValueKind.String ? tv.GetString() ?? string.Empty : string.Empty;
                    translatedList.Add(new { id, translation });
                }
                var wrapped = new
                {
                    translations = translatedList,
                    terms = ModelTerms.Select(t => new { source = t.Source, target = t.Target }).ToList(),
                };
                content = JsonSerializer.Serialize(wrapped, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
            return ChatResponse(content);
        }

        private static string BuildMockTranslation(string userPrompt, out List<int> ids, bool echoHomelessWithGlossary = false, IDictionary<string, string>? overrides = null, IDictionary<int, string>? idOverrides = null)
        {
            var glossary = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in userPrompt.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("- ") && trimmed.Contains(" => "))
                {
                    var idx = trimmed.IndexOf(" => ", StringComparison.Ordinal);
                    glossary[trimmed[2..idx]] = trimmed[(idx + 4)..];
                }
            }
            var marker = "【待翻译文本】";
            var start = userPrompt.LastIndexOf(marker, StringComparison.Ordinal) + marker.Length;
            while (start < userPrompt.Length && (userPrompt[start] == '\r' || userPrompt[start] == '\n')) start++;
            var end = userPrompt.IndexOf('\n', start);
            var jsonLine = (end >= 0 ? userPrompt[start..end] : userPrompt[start..]).Trim();
            using var doc = JsonDocument.Parse(jsonLine);
            ids = new List<int>();
            var map = new Dictionary<int, string>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var id = el.GetProperty("id").GetInt32();
                var text = el.GetProperty("text").GetString() ?? string.Empty;
                // Simulate a model that obeys the prompt: glossary terms are applied only to prose, never inside tags/placeholders.
                // In echo mode a conflicting glossary hint makes the model copy "Homeless Shelter" unchanged.
                string translated;
                if (idOverrides != null && idOverrides.TryGetValue(id, out var idCustom))
                {
                    translated = idCustom;
                }
                else if (overrides != null && overrides.TryGetValue(text, out var custom))
                {
                    translated = custom;
                }
                else if (echoHomelessWithGlossary && text == "Homeless Shelter")
                {
                    translated = text;
                }
                else
                {
                    translated = "【模拟】" + ReplaceOutsidePlaceholders(text, glossary);
                }
                ids.Add(id);
                map[id] = translated;
            }
            return JsonSerializer.Serialize(map);
        }

        private static readonly Regex PlaceholderRegex = new(@"<[^<>]+>|\{[^{}]*\}|%[A-Za-z0-9_]+%|%[sdif]|\$\w+|\\n", RegexOptions.Compiled);

        public static string ReplaceOutsidePlaceholders(string text, Dictionary<string, string> glossary)
        {
            if (glossary.Count == 0) return text;
            var sb = new StringBuilder();
            var pos = 0;
            foreach (Match m in PlaceholderRegex.Matches(text))
            {
                sb.Append(ReplaceProse(text[pos..m.Index], glossary));
                sb.Append(m.Value);
                pos = m.Index + m.Length;
            }
            sb.Append(ReplaceProse(text[pos..], glossary));
            return sb.ToString();
        }

        private static string ReplaceProse(string prose, Dictionary<string, string> glossary)
        {
            foreach (var kv in glossary.OrderByDescending(k => k.Key.Length))
                prose = prose.Replace(kv.Key, kv.Value, StringComparison.Ordinal);
            return prose;
        }

        private static string BuildResponse(List<int> ids, string serializedMap)
        {
            using var doc = JsonDocument.Parse(serializedMap);
            var list = ids.Select(id => new { id, translation = doc.RootElement.GetProperty(id.ToString()).GetString() }).ToList();
            return JsonSerializer.Serialize(new { translations = list }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        private HttpResponseMessage ChatResponse(string content)
        {
            if (IsOllama)
            {
                var payload = JsonSerializer.Serialize(new { message = new { role = "assistant", content }, done = true });
                return Json(payload);
            }
            var openAi = JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content } } } });
            return Json(openAi);
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private static AppSettings SettingsFor(string provider, string outputDir) => new()
    {
        Provider = provider,
        OllamaBaseUrl = "http://127.0.0.1:11434",
        OpenAiBaseUrl = "http://127.0.0.1:1234",
        Model = provider == "Ollama" ? "mock-qwen:7b" : "mock-openai",
        BatchSize = 4,
        TimeoutSeconds = 30,
        OutputDirectory = outputDir,
        AutoExport = true,
        StrictTokens = true,
    };

    private static TermbaseService BuildTermbase()
    {
        var dir = TempDir("tb");
        var tb = new TermbaseService(Path.Combine(dir, "tb.json.gz"));
        tb.Load();
        tb.ImportAsync(Sample("dictionaries", "WithLight_demo.tsv")).GetAwaiter().GetResult();
        return tb;
    }

    private static void TestPipelineOllama()
    {
        var handler = new MockLlmHandler { IsOllama = true };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var tb = BuildTermbase();
        var outDir = TempDir("out_ollama");
        var settings = SettingsFor("Ollama", outDir);

        var extract = pipeline.ExtractAndMatchAsync(Sample("DemoQuest.esp"), tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        Equal(39, extract.Items.Count, "extracted items");
        Equal(11, extract.Items.Count(i => i.Source == TranslationSource.Dictionary), "dictionary hits");
        Equal(28, extract.Items.Count(i => i.Source == TranslationSource.Pending), "pending for model");
        Equal(0, extract.Items.Count(i => i.Source == TranslationSource.NoText), "Chinese/Japanese text is no longer auto-skipped");
        var hanSource = extract.Items.Single(i => i.Original == "龙裔之花");
        Check(hanSource.Source == TranslationSource.Pending, "text containing Han characters is sent to the model");
        Equal("雪漫城卫兵", extract.Items.Single(i => i.TypeKey == "NPC_ FULL").Translation, "exact dictionary applied");
        var pendingInfo = extract.Items.Single(i => i.TypeKey == "INFO NAM1" && i.Index == 2);
        Check(pendingInfo.Glossary.Any(g => g.Source == "Whiterun" && g.Target == "雪漫城"), "glossary detected for pending item");

        var progress = new List<PipelineStageProgress>();
        var result = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, true, p => progress.Add(p), CancellationToken.None).GetAwaiter().GetResult();
        Check(result.Complete, "complete: " + result.Message);
        Check(result.Exported, "exported: " + result.Message);
        Equal(0, result.Counts.Errors, "no errors");
        Equal(28, result.Counts.ModelItems, "model items");
        Equal(11, result.Counts.DictHits, "dict hits");
        Equal(0, result.Counts.Skipped, "skipped");
        Check(progress.Any(p => p.Stage == "translate") && progress.Any(p => p.Stage == "validate") && progress.Any(p => p.Stage == "export"), "stage progress events");

        var info2 = extract.Items.Single(i => i.TypeKey == "INFO NAM1" && i.Index == 2);
        Contains("雪漫城", info2.Translation!, "glossary injected to model (INFO NAM1)");
        Check(info2.Glossary.Any(g => g.Source == "Whiterun"), "glossary recorded on item");
        Check(!info2.Translation!.Contains("Whiterun"), "English term replaced via glossary");
        var info1 = extract.Items.Single(i => i.TypeKey == "INFO NAM1" && i.Index == 1);
        Contains("龙裔", info1.Translation!, "Dragonborn glossary used");
        var book = extract.Items.Single(i => i.TypeKey == "BOOK DESC");
        Contains("<Alias=Player>", book.Translation!, "alias tag retained in translation");
        Contains("雪漫城", book.Translation!, "Whiterun glossary in book");
        Check(book.Translation!.Count(c => c == '\n') == book.Original.Count(c => c == '\n'), "book newlines preserved");
        Equal("雪漫城卫兵", extract.Items.Single(i => i.TypeKey == "NPC_ FULL").Translation, "dictionary exact unchanged");
        Equal("Deathbell", extract.Items.Single(i => i.TypeKey == "FLOR FULL" && i.FormId == "0x000800|DemoQuest.esp").Original, "original preserved");
        Equal("【模拟】龙裔之花", extract.Items.Single(i => i.Original == "龙裔之花").Translation, "Han-character text goes through the model instead of being skipped");

        // Verify exported folder and zip structure.
        var export = result.Export!;
        Equal("DSD_CHS_DemoQuest", export.ModName, "mod name");
        Equal(39, export.EntryCount, "export entry count");
        var jsonPath = Path.Combine(export.ModFolder, "SKSE", "Plugins", "DynamicStringDistributor", "DemoQuest.esp", "DemoQuest_CHS.json");
        Check(File.Exists(jsonPath), "JSON file exists at DSD path");
        Equal(jsonPath, export.JsonPath, "JSON path result");
        Check(File.Exists(Path.Combine(export.ModFolder, "meta.ini")), "meta.ini exists");
        Check(File.Exists(Path.Combine(export.ModFolder, "README_汉化说明.txt")), "README exists");
        Check(File.Exists(export.ZipPath) && new FileInfo(export.ZipPath).Length > 500, "zip exists");

        var bytes = File.ReadAllBytes(jsonPath);
        Check(!(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "exported JSON has no BOM");
        var validation = DsdValidator.ValidateBytes(bytes, "DemoQuest.esp", extract.Items);
        Check(validation.IsValid, "exported JSON validates: " + string.Join("; ", validation.Errors));
        using var doc = JsonDocument.Parse(bytes);
        Equal(39, doc.RootElement.GetArrayLength(), "JSON array length");
        var entries = doc.RootElement.EnumerateArray().ToList();
        Check(entries.All(e => e.EnumerateObject().Select(p => p.Name).All(n => n is "form_id" or "editor_id" or "type" or "index" or "string")), "only canonical DSD properties used");
        var info2Json = entries.Single(e => e.GetProperty("type").GetString() == "INFO NAM1" && e.TryGetProperty("index", out var ix) && ix.GetInt32() == 2);
        Contains("雪漫城", info2Json.GetProperty("string").GetString()!, "JSON contains model translation");
        var gmstJson = entries.Single(e => e.GetProperty("type").GetString() == "GMST DATA");
        Equal("sTestGreeting", gmstJson.GetProperty("editor_id").GetString(), "GMST JSON editor id");
        Check(entries.Any(e => e.GetProperty("form_id").GetString() == "0x0ABC01|Skyrim.esm"), "master-owned entry present");
        Check(entries.Any(e => e.GetProperty("form_id").GetString() == "0x00ABCD|Update.esm"), "second master-owned entry present");
        var epfd1 = entries.Single(e => e.GetProperty("type").GetString() == "PERK EPFD" && e.GetProperty("index").GetInt32() == 1);
        Equal("【模拟】Second perk text", epfd1.GetProperty("string").GetString(), "EPFD index 1 maps to second text");
        var epfd2 = entries.Single(e => e.GetProperty("type").GetString() == "PERK EPFD" && e.GetProperty("index").GetInt32() == 2);
        Equal("【模拟】First perk text", epfd2.GetProperty("string").GetString(), "EPFD index 2 maps to first text");
        Check(!entries.Any(e => e.GetProperty("type").GetString() == "PERK EPFD" && e.GetProperty("index").GetInt32() == 0), "empty EPFD index 0 is not emitted");
        Check(entries.Where(e => e.GetProperty("type").GetString() == "QUST CNAM").Select(e => e.GetProperty("index").GetInt32()).OrderBy(x => x).SequenceEqual(new[] { 10, 11, 20 }), "QUST CNAM indexes");
        Check(entries.Where(e => e.GetProperty("type").GetString() == "MESG ITXT").Select(e => e.GetProperty("index").GetInt32()).OrderBy(x => x).SequenceEqual(new[] { 0, 1, 3 }), "MESG ITXT indexes");
        Check(entries.Where(e => !DsdSchema.RequiresIndex(e.GetProperty("type").GetString()!)).All(e => !e.TryGetProperty("index", out _)), "only index-required types carry index");

        // Zip content and integrity.
        using (var zip = ZipFile.OpenRead(export.ZipPath))
        {
            var names = zip.Entries.Select(e => e.FullName).ToList();
            Check(names.Contains("SKSE/Plugins/DynamicStringDistributor/DemoQuest.esp/DemoQuest_CHS.json"), "zip has JSON entry");
            Check(names.Contains("meta.ini") && names.Contains("README_汉化说明.txt"), "zip has meta/readme");
            using var stream = zip.GetEntry("SKSE/Plugins/DynamicStringDistributor/DemoQuest.esp/DemoQuest_CHS.json")!.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            Check(ms.ToArray().AsSpan().SequenceEqual(bytes), "zip JSON identical to disk");
        }
        var readme = File.ReadAllText(Path.Combine(export.ModFolder, "README_汉化说明.txt"));
        Contains("DemoQuest.esp", readme, "README mentions plugin");
        Contains("和光词典命中：11", readme, "README stats");

        // MO2 direct install simulation.
        var modsDir = TempDir("mo2mods");
        var installed = pipeline.InstallToMo2(export, modsDir, overwrite: false);
        Equal(Path.Combine(modsDir, "DSD_CHS_DemoQuest"), installed, "MO2 install path");
        Check(File.Exists(Path.Combine(installed, "SKSE", "Plugins", "DynamicStringDistributor", "DemoQuest.esp", "DemoQuest_CHS.json")), "MO2 installed JSON");
        Throws<IOException>(() => pipeline.InstallToMo2(export, modsDir, overwrite: false), "install refuses overwrite");
        Check(pipeline.InstallToMo2(export, modsDir, overwrite: true) == installed, "install overwrite succeeds");

        // Model listing works for both providers.
        var models = client.ListModelsAsync(settings.ToLlmOptions()).GetAwaiter().GetResult();
        Check(models.SequenceEqual(new[] { "mock-llama:8b", "mock-qwen:7b" }), "Ollama model list");
        var testMsg = client.TestConnectionAsync(settings.ToLlmOptions()).GetAwaiter().GetResult();
        Contains("连接成功", testMsg, "connection test message");

        // Re-export after manual edit (validation + exporter).
        var targetItem = extract.Items.First(i => i.Source == TranslationSource.Model);
        targetItem.Translation = "人工修订译文";
        targetItem.Source = TranslationSource.Manual;
        var export2 = pipeline.ExportNow(extract.Plugin, extract.Items, extract.Warnings, settings);
        using var doc2 = JsonDocument.Parse(File.ReadAllBytes(export2.JsonPath));
        Check(doc2.RootElement.EnumerateArray().Any(e => e.GetProperty("string").GetString() == "人工修订译文"), "manual edit re-exported");
    }

    private static void TestPipelineOpenAi()
    {
        var handler = new MockLlmHandler { IsOllama = false };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var tb = BuildTermbase();
        var outDir = TempDir("out_openai");
        var settings = SettingsFor("OpenAI", outDir);
        var models = client.ListModelsAsync(settings.ToLlmOptions()).GetAwaiter().GetResult();
        Check(models.Contains("mock-openai"), "OpenAI model list");

        var extract = pipeline.ExtractAndMatchAsync(Sample("LightSample.esl"), tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        Equal(4, extract.Items.Count, "light items");
        Equal(4, extract.Items.Count(i => i.Source == TranslationSource.Pending), "light no dict hits");
        const string modContext = "A small village mystery mod about a missing blacksmith and a secret cult.";
        var result = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, true, null, CancellationToken.None, modContext).GetAwaiter().GetResult();
        Check(result.Complete && result.Exported, "OpenAI pipeline complete: " + result.Message);
        Check(handler.Requests > 0, "HTTP requests made");
        Check(handler.UserPrompts.Count > 0 && handler.UserPrompts.All(p => p.Contains("【Mod 背景（帮助理解语境，不要翻译或复述）】") && p.Contains("missing blacksmith")), "mod context sent in every model request");
        Check(!File.ReadAllText(result.Export!.JsonPath).Contains("missing blacksmith"), "mod context is not part of exported translations");
        var json = File.ReadAllText(result.Export!.JsonPath);
        Contains("\"form_id\": \"0x000800|LightSample.esl\"", json, "ESL form id in JSON");
        Contains("\"form_id\": \"0x000801|LightSample.esl\"", json, "ESL second form id in JSON");
        Check(result.Export.JsonPath.Contains(Path.Combine("DynamicStringDistributor", "LightSample.esl", "LightSample_CHS.json")), "ESL DSD folder path");
    }

    private static void TestPipelineFailureAndResume()
    {
        var handler = new MockLlmHandler { IsOllama = true, Mode = "garbage" };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var tb = BuildTermbase();
        var outDir = TempDir("out_fail");
        var settings = SettingsFor("Ollama", outDir);
        settings.BatchSize = 8;
        var extract = pipeline.ExtractAndMatchAsync(Sample("LightSample.esl"), tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        var failed = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(!failed.Complete, "garbage output => incomplete");
        Check(!failed.Exported && failed.Export == null, "garbage output => not exported");
        Check(failed.Counts.Errors == 4, "all failed items counted as errors");
        Check(!Directory.Exists(Path.Combine(outDir, "DSD_CHS_LightSample")) && !File.Exists(Path.Combine(outDir, "DSD_CHS_LightSample.zip")), "no partial export on failure");
        Check(extract.Items.All(i => i.Source == TranslationSource.Pending && i.Error != null), "failed items remain pending with errors");

        // Resume with a working model: the same item objects are reused.
        handler.Mode = "valid";
        var resumed = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(resumed.Complete && resumed.Exported, "resume completes: " + resumed.Message);
        Equal(4, resumed.Counts.ModelItems, "resumed model items");
        Check(extract.Items.All(i => i.Source == TranslationSource.Model && i.Error == null), "errors cleared after resume");

        // AutoExport disabled: validate only.
        var outDir2 = TempDir("out_noexport");
        var settings2 = SettingsFor("Ollama", outDir2);
        settings2.AutoExport = false;
        var extract2 = pipeline.ExtractAndMatchAsync(Sample("LightSample.esl"), tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        var noExport = pipeline.TranslateAndFinalizeAsync(extract2.Items, extract2.Plugin, extract2.Warnings, settings2, tb.Index, false, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(noExport.Complete && !noExport.Exported && noExport.Export == null, "auto-export off validates but does not write");
        Check(!Directory.Exists(Path.Combine(outDir2, "DSD_CHS_LightSample")), "no output written when auto-export off");
    }

    private static void TestPipelineMissingIdRetry()
    {
        var handler = new MockLlmHandler { IsOllama = true, Mode = "omitOnce", OmitRemaining = 1 };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var tb = BuildTermbase();
        var outDir = TempDir("out_missing");
        var settings = SettingsFor("Ollama", outDir);
        settings.BatchSize = 8;
        var extract = pipeline.ExtractAndMatchAsync(Sample("LightSample.esl"), tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        var result = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, false, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(result.Complete && result.Counts.Errors == 0, "missing id recovers via single item retry: " + result.Message);
        Check(extract.Items.All(i => i.Source == TranslationSource.Model && !string.IsNullOrEmpty(i.Translation)), "all four translated");
        Check(handler.Requests >= 2, "single-item retry issued an extra request");
    }

    private static void TestPipelineConnectionFailure()
    {
        var handler = new MockLlmHandler { IsOllama = true, ThrowConnection = true };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var tb = BuildTermbase();
        var outDir = TempDir("out_conn");
        var settings = SettingsFor("Ollama", outDir);
        var extract = pipeline.ExtractAndMatchAsync(Sample("LightSample.esl"), tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        var result = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, true, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(!result.Complete && !result.Exported, "connection failure => no export");
        Contains("无法连接本地模型服务", result.Message, "friendly connection error");
        Contains("http://127.0.0.1:11434", result.Message, "connection error mentions base URL");
        Check(!result.Message.Contains("System.Func"), "connection error does not leak delegate text");
        Check(!File.Exists(Path.Combine(outDir, "DSD_CHS_LightSample.zip")), "no zip on connection failure");
    }

    private static void TestMcmTranslations()
    {
        // Build a plugin folder that also contains Interface/Translations/<plugin>_English.txt (SkyUI MCM text).
        var root = TempDir("mcm_mod");
        var pluginPath = Path.Combine(root, "DemoQuest.esp");
        File.Copy(Sample("DemoQuest.esp"), pluginPath);
        var transDir = Path.Combine(root, "Interface", "Translations");
        Directory.CreateDirectory(transDir);
        var mcmPath = Path.Combine(transDir, "DemoQuest_English.txt");
        var sourceText = string.Join("\r\n", new[]
        {
            "$MQ_PageMain\tMain",
            "$MQ_City\tWhiterun",
            "$MQ_HelpDragon\tTalk to the Jarl of Whiterun.\\nUse {} to continue.\\n\\nHave fun, {}!",
            "$MQ_Bracket\tWhiterun > Riverwood",
            "$MQ_AlreadyChinese\t已经是中文",
            "$MQ_Symbols\t...",
            "",
            "not a translation line",
            "$MQ_WithTab\tFirst\tSecond",
            "$MQ_Notice\tKeep your hands to yourself, thief.",
            "$MQ_Shelter\tHomeless Shelter",
        }) + "\r\n";
        var preamble = new UnicodeEncoding(false, true).GetPreamble();
        var body = Encoding.Unicode.GetBytes(sourceText);
        var sourceBytes = preamble.Concat(body).ToArray();
        File.WriteAllBytes(mcmPath, sourceBytes);

        // Discovery + parsing.
        var found = McmTranslationFile.Find(pluginPath);
        Check(found != null, "MCM file discovered next to plugin");
        Equal("Interface/Translations/DemoQuest_English.txt", found!.RelativePath, "MCM relative path");
        Equal("DemoQuest_English.txt", found.FileName, "MCM file name");
        Equal("UTF-16 LE", found.EncodingName, "MCM encoding detected");
        Equal(9, found.Entries.Count, "MCM entries parsed (raw/blank lines excluded)");
        Equal("\r\n", found.NewLine, "MCM newline style preserved");
        Check(found.EndsWithNewLine, "MCM trailing newline detected");
        Equal("Main", found.Entries[0].Value, "MCM value has no trailing CR");
        Equal("First\tSecond", found.Entries.Single(e => e.Key == "$MQ_WithTab").Value, "MCM value keeps tabs after the first tab");
        Check(found.Lines.Any(l => l.Entry == null && l.Raw == "not a translation line"), "MCM raw line preserved as non-entry");
        Check(found.Lines.Any(l => l.Entry == null && l.Raw.Length == 0), "MCM blank line preserved as non-entry");
        Check(McmTranslationFile.Find(Sample("DemoQuest.esp")) == null, "no MCM file next to standalone sample plugin");

        // Plugin under a Data folder: the parent mod root is checked.
        var dataRoot = TempDir("mcm_data");
        var dataDir = Path.Combine(dataRoot, "Data");
        Directory.CreateDirectory(dataDir);
        File.Copy(Sample("DemoQuest.esp"), Path.Combine(dataDir, "DemoQuest.esp"));
        Directory.CreateDirectory(Path.Combine(dataRoot, "Interface", "Translations"));
        File.Copy(mcmPath, Path.Combine(dataRoot, "Interface", "Translations", "DemoQuest_English.txt"));
        var foundInData = McmTranslationFile.Find(Path.Combine(dataDir, "DemoQuest.esp"));
        Check(foundInData != null && foundInData.RelativePath == "Interface/Translations/DemoQuest_English.txt", "MCM found via parent of Data folder");

        // Writer keeps encoding/BOM/keys/raw lines and validates the generated file.
        var map = new Dictionary<int, string>
        {
            [0] = "主要",
            [1] = "雪漫城",
            [2] = "去和雪漫城的领主谈谈。\\n使用 {} 继续。\\n\\n玩得开心，{}！",
            [8] = "第一\t第二",
        };
        var outBytes = found.BuildTranslatedBytes(map);
        Check(outBytes.Length > 2 && outBytes[0] == 0xFF && outBytes[1] == 0xFE, "MCM UTF-16 LE BOM preserved");
        Equal(0, found.ValidateTranslatedBytes(outBytes, map).Count, "generated MCM file validates");
        var outText = Encoding.Unicode.GetString(outBytes, 2, outBytes.Length - 2);
        Contains("$MQ_PageMain\t主要\r\n", outText, "translated MCM value written");
        Contains("not a translation line\r\n", outText, "raw line preserved byte-for-byte");
        Check(outText.EndsWith("\r\n"), "trailing newline preserved");
        var wrongMap = new Dictionary<int, string>(map) { [0] = "其他" };
        Check(found.ValidateTranslatedBytes(outBytes, wrongMap).Count > 0, "MCM validation detects value mismatch");
        Throws<InvalidOperationException>(() => found.BuildTranslatedBytes(new Dictionary<int, string> { [0] = "多行\n译文" }), "MCM writer rejects actual newlines");
        Throws<InvalidOperationException>(() => found.BuildTranslatedBytes(new Dictionary<int, string> { [7] = "错误行" }), "MCM writer rejects non-entry line index");

        // Placeholder and single-line checks.
        var tokens = TextUtil.ExtractTokens("Use {} and \\n please");
        Check(tokens.Contains("{}") && tokens.Contains("\\n"), "empty-brace placeholder recognized as token");
        Check(!TextUtil.NeedsTranslation("CWSharedInfoStack"), "CamelCase internal identifier does not need translation");
        Check(!TextUtil.NeedsTranslation("DB10_QuestName"), "underscore internal identifier does not need translation");
        Check(TextUtil.NeedsTranslation("Dragonborn"), "normal single word still needs translation");
        Check(TextUtil.NeedsTranslation("Whiterun Guard"), "normal two-word phrase still needs translation");
        Check(TextUtil.NeedsTranslation("Homeless Shelter"), "normal two-word MCM label still needs translation");
        var missingBrace = TranslationChecks.CheckModelOutput("Use {} to continue.\\nNext", "使用继续。\\n下一步", true, true);
        Check(missingBrace.Any(e => e.Contains("占位符")), "missing {} placeholder rejected");
        var actualNewline = TranslationChecks.CheckModelOutput("Line one", "第一行\n第二行", true, true);
        Check(actualNewline.Any(e => e.Contains("单行")), "actual newline rejected for single-line MCM text");
        var mcmCheckItem = new TranslationItem
        {
            IsMcm = true, McmKey = "$MQ_HelpDragon", McmRelativePath = found.RelativePath, McmLineIndex = 2,
            Original = found.Entries[2].Value, Translation = "实际换行\n不行", Source = TranslationSource.Manual,
        };
        TranslationChecks.FinalizeItem(mcmCheckItem, true);
        Check(mcmCheckItem.State == TranslationState.Error && (mcmCheckItem.Error ?? "").Contains("单行"), "FinalizeItem marks MCM newline translation as error");

        // Full pipeline: extract + match + model + export (DSD JSON + Interface/Translations file).
        var handler = new MockLlmHandler { IsOllama = false, Mode = "echoHomelessWithGlossary" };
        using var client = new LlmClient(new HttpClient(handler));
        var pipeline = new LocalizationPipeline(client);
        var tb = BuildTermbase();
        tb.AddManualTermAsync("Shelter", "遮蔽物").GetAwaiter().GetResult();
        var outDir = TempDir("out_mcm");
        var settings = SettingsFor("OpenAI", outDir);
        var progress = new List<PipelineStageProgress>();
        var extract = pipeline.ExtractAndMatchAsync(pluginPath, tb.Index, true, p => progress.Add(p), CancellationToken.None).GetAwaiter().GetResult();
        var mcmItems = extract.Items.Where(i => i.IsMcm).ToList();
        Equal(39, extract.Items.Count(i => !i.IsMcm), "DSD items unchanged with MCM present");
        Equal(9, mcmItems.Count, "MCM items appended");
        Check(extract.Items.Take(39).All(i => !i.IsMcm) && extract.Items.Skip(39).All(i => i.IsMcm), "DSD items first, MCM items after");
        Check(extract.Items.Select(i => i.Id).SequenceEqual(Enumerable.Range(0, 48)), "combined IDs sequential");
        Check(mcmItems.All(i => i.TypeKey == "MCM TXT" && i.FormId == "Interface/Translations/DemoQuest_English.txt" && i.EditorId == i.McmKey), "MCM item metadata");
        var city = mcmItems.Single(i => i.McmKey == "$MQ_City");
        Equal(TranslationSource.Dictionary, city.Source, "MCM dictionary hit source");
        Equal("雪漫城", city.Translation, "MCM exact dictionary translation");
        var help = mcmItems.Single(i => i.McmKey == "$MQ_HelpDragon");
        Check(help.Glossary.Any(g => g.Source == "Whiterun" && g.Target == "雪漫城"), "MCM glossary hint for Whiterun");
        Equal(TranslationSource.Pending, mcmItems.Single(i => i.McmKey == "$MQ_AlreadyChinese").Source, "MCM text containing Han characters is no longer auto-skipped");
        Equal(TranslationSource.NoText, mcmItems.Single(i => i.McmKey == "$MQ_Symbols").Source, "MCM symbol-only source skipped");
        var shelter = mcmItems.Single(i => i.McmKey == "$MQ_Shelter");
        Check(shelter.Glossary.Any(g => g.Source == "Shelter" && g.Target == "遮蔽物"), "MCM glossary hint for Shelter");
        Check(progress.Any(p => p.Message.Contains("MCM/Interface")), "MCM discovery reported in progress");

        var result = pipeline.TranslateAndFinalizeAsync(extract.Items, extract.Plugin, extract.Warnings, settings, tb.Index, true, p => progress.Add(p), CancellationToken.None).GetAwaiter().GetResult();
        Check(result.Complete && result.Exported, "MCM pipeline completes and exports: " + result.Message);
        Equal(0, result.Counts.Errors, "no errors in MCM pipeline");
        Equal(39, result.Export!.EntryCount, "export DSD entry count");
        Equal(9, result.Export.McmEntryCount, "export MCM entry count");
        Equal("Interface/Translations/DemoQuest_English.txt", result.Export.McmRelativePath, "export MCM relative path");
        Check(File.Exists(result.Export.McmPath), "MCM translation file exported");
        Check(File.Exists(result.Export.JsonPath), "DSD JSON exported alongside MCM file");
        Check(handler.UserPrompts.Any(p => p.Contains("MCM TXT") && p.Contains("SkyUI MCM") && p.Contains("{}")), "MCM type hint and rule sent to model");
        Check(shelter.Source == TranslationSource.Model && shelter.Translation == "【模拟】Homeless Shelter", "MCM item recovers via glossary-free fallback: " + shelter.Translation + " / " + shelter.Error);
        Check((shelter.MatchDetail ?? "").Contains("术语提示未生效"), "glossary-free fallback recorded in match detail");
        Check(handler.UserPrompts.Any(p => p.Contains("Homeless Shelter") && !p.Contains("【术语参考（优先保持一致）】")), "fallback retry omits conflicting glossary");

        var exportedMcmBytes = File.ReadAllBytes(result.Export.McmPath);
        Check(exportedMcmBytes.Length > 2 && exportedMcmBytes[0] == 0xFF && exportedMcmBytes[1] == 0xFE, "exported MCM keeps UTF-16 LE BOM");
        var exportedText = Encoding.Unicode.GetString(exportedMcmBytes, 2, exportedMcmBytes.Length - 2);
        Contains("$MQ_PageMain\t【模拟】Main\r\n", exportedText, "exported MCM translated value");
        Contains("not a translation line\r\n", exportedText, "exported MCM raw line");
        var exportedFile = McmTranslationFile.Load(result.Export.McmPath);
        Equal(9, exportedFile.Entries.Count, "exported MCM entry count");
        var outHelp = exportedFile.Entries.Single(e => e.Key == "$MQ_HelpDragon").Value;
        Check(outHelp.Contains("【模拟】") && outHelp.Contains("\\n") && outHelp.Split("{}").Length - 1 == 2, "exported MCM keeps literal newlines and {} placeholders");
        Check(!outHelp.Contains('\n') && !outHelp.Contains('\r'), "exported MCM remains single-line");
        Contains("$MQ_WithTab\t", exportedText, "exported MCM keeps key with tab-delimited value");

        var json = Encoding.UTF8.GetString(File.ReadAllBytes(result.Export.JsonPath));
        Check(!json.Contains("MCM TXT") && !json.Contains("$MQ_PageMain") && !json.Contains("DemoQuest_English.txt"), "MCM text not mixed into DSD JSON");
        Check(json.Contains("\"type\": \"FLOR FULL\""), "DSD JSON still contains normal entries");

        using (var zip = ZipFile.OpenRead(result.Export.ZipPath))
        {
            var mcmEntry = zip.GetEntry("Interface/Translations/DemoQuest_English.txt");
            Check(mcmEntry != null, "zip contains MCM translation file");
            using var stream = mcmEntry!.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            Check(ms.ToArray().AsSpan().SequenceEqual(exportedMcmBytes), "zip MCM file identical to disk");
            Check(zip.GetEntry("SKSE/Plugins/DynamicStringDistributor/DemoQuest.esp/DemoQuest_CHS.json") != null, "zip still contains DSD JSON");
        }
        var readme = File.ReadAllText(Path.Combine(result.Export.ModFolder, "README_汉化说明.txt"));
        Contains("DemoQuest_English.txt", readme, "README lists MCM file");
        Contains("MCM 和光词典命中", readme, "README contains MCM stats");
        Contains("Interface/Translations", readme, "README explains MCM coverage");
        var meta = File.ReadAllText(Path.Combine(result.Export.ModFolder, "meta.ini"));
        Contains("mcm_entries=9", meta, "meta.ini records MCM entry count");
        Contains("mcm_file=Interface/Translations/DemoQuest_English.txt", meta, "meta.ini records MCM file");
        var modsDir = TempDir("mo2_mcm");
        var installed = pipeline.InstallToMo2(result.Export, modsDir, overwrite: false);
        Check(File.Exists(Path.Combine(installed, "Interface", "Translations", "DemoQuest_English.txt")), "MO2 install copies MCM translation file");
        Check(File.Exists(Path.Combine(installed, "SKSE", "Plugins", "DynamicStringDistributor", "DemoQuest.esp", "DemoQuest_CHS.json")), "MO2 install copies DSD JSON");

        // MCM-only export (plugin with no DSD entries): no DSD JSON/SKSE folder, only Interface/Translations + README + meta.
        var exporter = new Mo2ModExporter();
        var onlyOut = TempDir("out_mcm_only");
        var onlyExport = exporter.Export(extract.Plugin, mcmItems, onlyOut, null, true, CancellationToken.None);
        Equal(0, onlyExport.EntryCount, "MCM-only export has 0 DSD entries");
        Equal(9, onlyExport.McmEntryCount, "MCM-only export MCM entries");
        Check(string.IsNullOrEmpty(onlyExport.JsonPath), "MCM-only export has no JSON path");
        Check(!Directory.Exists(Path.Combine(onlyExport.ModFolder, "SKSE")), "MCM-only export has no SKSE/DSD folder");
        Check(File.Exists(onlyExport.McmPath), "MCM-only export writes MCM file");
        using (var zip = ZipFile.OpenRead(onlyExport.ZipPath))
        {
            Check(zip.GetEntry("SKSE/Plugins/DynamicStringDistributor/DemoQuest.esp/DemoQuest_CHS.json") == null, "MCM-only zip has no DSD JSON");
            Check(zip.GetEntry("Interface/Translations/DemoQuest_English.txt") != null, "MCM-only zip has MCM file");
        }
        Contains("MCM / Interface 中文汉化 Mod", File.ReadAllText(Path.Combine(onlyExport.ModFolder, "README_汉化说明.txt")), "MCM-only README title");

        // Incomplete MCM items must block export.
        help.Source = TranslationSource.Pending;
        help.State = TranslationState.Pending;
        help.Translation = "";
        Throws<InvalidOperationException>(() => exporter.Export(extract.Plugin, mcmItems, TempDir("out_mcm_incomplete"), null, true, CancellationToken.None), "incomplete MCM items block export");
    }
}
