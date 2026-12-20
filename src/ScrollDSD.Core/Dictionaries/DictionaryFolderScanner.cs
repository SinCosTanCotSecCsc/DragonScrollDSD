using System.Text;

namespace ScrollDSD.Core.Dictionaries;

public sealed class DictionaryScanResult
{
    public List<string> Files { get; } = new();
    public int IgnoredFiles { get; set; }
    public int MissingPaths { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Expands a mix of dictionary files and folders (recursively) into an ordered, de-duplicated file list.
/// Explicitly dropped/selected files are always attempted (content detection supports extensionless SST files);
/// files discovered inside folders are filtered to known dictionary extensions or EET/SST magic signatures,
/// so unrelated README/images/archives in the folder are ignored instead of producing errors.
/// </summary>
public static class DictionaryFolderScanner
{
    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".eet", ".sst", ".txt", ".xml", ".csv", ".tsv", ".json", ".dic", ".dict",
    };
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", "node_modules", "__pycache__", "System Volume Information", "$RECYCLE.BIN",
    };
    private static readonly byte[][] Magics =
    {
        Encoding.ASCII.GetBytes("EET_"),
        Encoding.ASCII.GetBytes("SSU2"), Encoding.ASCII.GetBytes("SSU3"), Encoding.ASCII.GetBytes("SSU4"),
        Encoding.ASCII.GetBytes("SSU5"), Encoding.ASCII.GetBytes("SSU6"), Encoding.ASCII.GetBytes("SSU7"),
        Encoding.ASCII.GetBytes("SSU8"), Encoding.ASCII.GetBytes("SSU9"),
    };

    public static DictionaryScanResult Expand(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var result = new DictionaryScanResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths ?? Array.Empty<string>())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw.Trim().Trim('"')); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { result.MissingPaths++; continue; }

            if (Directory.Exists(full))
            {
                ScanDirectory(full, result, seen, ct);
            }
            else if (File.Exists(full))
            {
                if (seen.Add(full)) result.Files.Add(full);
            }
            else
            {
                result.MissingPaths++;
                result.Warnings.Add("路径不存在：" + full);
            }
        }
        return result;
    }

    private static void ScanDirectory(string root, DictionaryScanResult result, HashSet<string> seen, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            List<string> files;
            List<string> subDirs;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                subDirs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
            {
                result.Warnings.Add("无法读取文件夹，已跳过：" + dir + "（" + ex.Message + "）");
                continue;
            }

            // Push in reverse so subfolders are visited in sorted order.
            for (var i = subDirs.Count - 1; i >= 0; i--)
            {
                var name = Path.GetFileName(subDirs[i]);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                if (SkippedDirectoryNames.Contains(name)) continue;
                try
                {
                    var info = new DirectoryInfo(subDirs[i]);
                    if ((info.Attributes & FileAttributes.System) != 0) continue;
                }
                catch { continue; }
                stack.Push(subDirs[i]);
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(file);
                if (seen.Contains(full)) continue;
                try
                {
                    var info = new FileInfo(full);
                    if (info.Length == 0) { result.IgnoredFiles++; continue; }
                }
                catch { result.IgnoredFiles++; continue; }
                if (!IsLikelyDictionaryFile(full)) { result.IgnoredFiles++; continue; }
                seen.Add(full);
                result.Files.Add(full);
            }
        }
    }

    /// <summary>Known dictionary extension, or EET/SST binary magic regardless of extension.</summary>
    public static bool IsLikelyDictionaryFile(string path)
    {
        try
        {
            var ext = Path.GetExtension(path);
            if (KnownExtensions.Contains(ext)) return true;
            Span<byte> head = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var read = fs.Read(head);
            if (read < 4) return false;
            foreach (var magic in Magics)
            {
                if (head.SequenceEqual(magic)) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPluginFile(string path)
    {
        if (!File.Exists(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".esp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".esm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".esl", StringComparison.OrdinalIgnoreCase);
    }
}
