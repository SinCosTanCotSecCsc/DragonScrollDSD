using System.Text.RegularExpressions;
using ScrollDSD.Core.Plugin;
using ScrollDSD.Core.Util;

namespace ScrollDSD.Core.Nexus;

public sealed class NexusOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.nexusmods.com/v3";
    public bool UseSystemProxy { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;
    public const string DefaultBaseUrl = "https://api.nexusmods.com/v3";
}

public sealed class NexusModPage
{
    public string GlobalId { get; set; } = string.Empty;
    public string GameScopedId { get; set; } = string.Empty;
    public string GameDomain { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string Version { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string UploaderName { get; set; } = string.Empty;
    public DateTime FetchedAt { get; set; } = DateTime.Now;

    public string PageUrl => string.IsNullOrWhiteSpace(GameDomain) || string.IsNullOrWhiteSpace(GameScopedId)
        ? string.Empty
        : $"https://www.nexusmods.com/{GameDomain}/mods/{GameScopedId}";

    public string PlainDescription => NexusTextUtil.BbcodeToPlainText(Description);
}

public enum NexusErrorKind
{
    Configuration, Network, Timeout, Auth, Forbidden, NotFound, Gone, AdultContent, RateLimit, Validation, Server, Format,
}

public sealed class NexusException : Exception
{
    public NexusErrorKind Kind { get; }
    public int? StatusCode { get; }

    public NexusException(NexusErrorKind kind, string message, int? statusCode = null, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
    }
}

/// <summary>Parses Nexus Mods page URLs (e.g. https://www.nexusmods.com/skyrimspecialedition/mods/139134).</summary>
public static class NexusUrlParser
{
    private static readonly Regex UrlRegex = new(
        @"nexusmods\.com/(?:games/)?(?<game>[A-Za-z0-9][A-Za-z0-9_-]*)/mods/(?<id>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ShortRegex = new(
        @"^(?<game>[A-Za-z0-9][A-Za-z0-9_-]*)\s*[:/]\s*(?:mods/)?(?<id>\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ReservedGames = new(StringComparer.OrdinalIgnoreCase) { "games", "mods", "collections", "users", "settings" };

    public static bool TryParse(string? input, out string gameDomain, out string gameScopedId, out string error)
    {
        gameDomain = string.Empty;
        gameScopedId = string.Empty;
        error = string.Empty;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "请粘贴 Nexus Mod 页面链接，例如 https://www.nexusmods.com/skyrimspecialedition/mods/139134";
            return false;
        }
        var match = UrlRegex.Match(text);
        if (!match.Success)
        {
            // Also accept the compact form "skyrimspecialedition:139134" or "skyrimspecialedition/mods/139134".
            if (text.Contains("://", StringComparison.Ordinal) || text.Contains("nexusmods", StringComparison.OrdinalIgnoreCase))
            {
                error = "无法识别 Nexus 链接。请使用形如 https://www.nexusmods.com/skyrimspecialedition/mods/139134 的模组页面地址。";
                return false;
            }
            match = ShortRegex.Match(text);
            if (!match.Success)
            {
                error = "无法识别 Nexus 链接。请使用形如 https://www.nexusmods.com/skyrimspecialedition/mods/139134 的模组页面地址。";
                return false;
            }
        }
        var game = match.Groups["game"].Value.ToLowerInvariant();
        if (ReservedGames.Contains(game))
        {
            error = "链接中的游戏域名无效。";
            return false;
        }
        gameDomain = game;
        gameScopedId = match.Groups["id"].Value.TrimStart('0');
        if (gameScopedId.Length == 0) gameScopedId = "0";
        return true;
    }
}

/// <summary>Converts Nexus BBCode page descriptions into clean plain text for the LLM background/preview.</summary>
public static class NexusTextUtil
{
    private static readonly Regex ImgTag = new(@"\[img[^\]]*\].*?\[/img\]", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex MediaTag = new(@"\[(youtube|media|video|soundcloud|spotify)[^\]]*\].*?\[/\1\]", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex UrlWithLabel = new(@"\[url=[^\]]*\](?<label>.*?)\[/url\]", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex UrlBare = new(@"\[url\](?<url>.*?)\[/url\]", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex ListItem = new(@"\[\*\]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LineBreakTags = new(@"\[(br|line|pagebreak|heading|hr|center|/center|left|/left|right|/right)\]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QuoteOpen = new(@"\[quote(?:=[^\]]*)?\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BbTag = new(@"\[/?(?<tag>[a-zA-Z*][a-zA-Z0-9*_-]*)(?:=[^\]]*)?\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Spaces = new(@"[ \t\f\v]+", RegexOptions.Compiled);

    public static string BbcodeToPlainText(string? bbcode)
    {
        if (string.IsNullOrWhiteSpace(bbcode)) return string.Empty;
        var text = TextUtil.NormalizeNewlines(bbcode);
        text = ImgTag.Replace(text, string.Empty);
        text = MediaTag.Replace(text, string.Empty);
        text = UrlWithLabel.Replace(text, m => m.Groups["label"].Value);
        text = UrlBare.Replace(text, m => m.Groups["url"].Value);
        text = QuoteOpen.Replace(text, "\n");
        text = LineBreakTags.Replace(text, "\n");
        text = ListItem.Replace(text, "\n• ");
        text = BbTag.Replace(text, string.Empty);
        // Nexus descriptions often mix raw HTML (<br />, <p>, entities) into BBCode; strip it as well.
        text = ModContextLoader.StripHtml(text);
        text = Spaces.Replace(text, " ");
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        var sb = new System.Text.StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                blank++;
                if (blank > 2) continue;
            }
            else blank = 0;
            sb.Append(line).Append('\n');
        }
        return sb.ToString().Trim();
    }
}
