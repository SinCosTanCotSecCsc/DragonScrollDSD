using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ScrollDSD.Core.Nexus;

/// <summary>
/// Minimal client for the official Nexus Mods API v3:
///   GET   /v3/games/{game_domain}/mods/{game_scoped_id}  (public; credential optional)
///   PATCH /v3/mods/{id}                                  (mod team only; requires personal API key)
/// Only mod page details (summary/description) are read or written; files, images and comments are never touched.
/// </summary>
public sealed class NexusClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public NexusClient(HttpClient httpClient)
    {
        _http = httpClient;
        _ownsHttpClient = false;
    }

    private NexusClient(HttpClient httpClient, bool owns)
    {
        _http = httpClient;
        _ownsHttpClient = owns;
    }

    /// <summary>Creates a client using a fresh handler configured with the user's proxy preference.</summary>
    public static NexusClient Create(NexusOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = options.UseSystemProxy,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
        };
        if (options.UseSystemProxy)
        {
            handler.Proxy = WebRequest.GetSystemWebProxy();
            handler.DefaultProxyCredentials = CredentialCache.DefaultCredentials;
        }
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        return new NexusClient(http, owns: true);
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }

    public async Task<NexusModPage> GetModAsync(string gameDomain, string gameScopedId, NexusOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameDomain) || string.IsNullOrWhiteSpace(gameScopedId))
            throw new NexusException(NexusErrorKind.Configuration, "Nexus 页面链接缺少游戏域名或 Mod 编号。");
        var root = NormalizeBaseUrl(options.BaseUrl);
        var url = $"{root}/games/{Uri.EscapeDataString(gameDomain.Trim())}/mods/{Uri.EscapeDataString(gameScopedId.Trim())}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 180)));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AddHeaders(req, options);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw MapHttpError(resp.StatusCode, body, "read");
            using var doc = JsonDocument.Parse(body);
            var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object) throw new NexusException(NexusErrorKind.Format, "Nexus API 返回了无法识别的数据格式。");
            var page = new NexusModPage
            {
                GlobalId = ReadString(data, "id"),
                GameScopedId = ReadString(data, "game_scoped_id"),
                GameDomain = gameDomain.Trim().ToLowerInvariant(),
                Name = ReadString(data, "name"),
                Description = ReadString(data, "description"),
                Summary = TryReadString(data, "summary"),
                Version = ReadString(data, "version"),
                Author = ReadString(data, "author"),
                FetchedAt = DateTime.Now,
            };
            if (data.TryGetProperty("uploader", out var uploader) && uploader.ValueKind == JsonValueKind.Object)
                page.UploaderName = TryReadString(uploader, "name") ?? string.Empty;
            if (page.GameScopedId.Length == 0) page.GameScopedId = gameScopedId.Trim();
            if (page.GlobalId.Length == 0) throw new NexusException(NexusErrorKind.Format, "Nexus API 响应缺少 Mod 标识（id），无法用于后续写回。");
            return page;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NexusException(NexusErrorKind.Timeout, $"读取 Nexus 页面超时（{options.TimeoutSeconds} 秒）。国内网络请确认系统代理已开启，并在设置中启用「通过系统代理访问 Nexus」。");
        }
        catch (HttpRequestException ex)
        {
            throw new NexusException(NexusErrorKind.Network, $"无法连接 Nexus Mods API：{FriendlyNetworkMessage(ex)} 国内网络请开启系统代理，并在设置中启用「通过系统代理访问 Nexus」。", null, ex);
        }
        catch (JsonException ex)
        {
            throw new NexusException(NexusErrorKind.Format, "Nexus API 返回了无法解析的 JSON：" + ex.Message, null, ex);
        }
    }

    public async Task EditModAsync(string globalId, string? summary, string? description, NexusOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new NexusException(NexusErrorKind.Configuration, "写入 Nexus 页面需要个人 API Key。请到「模型与输出 → Nexus Mods」填写 API Key（账号必须是该 Mod 的作者或团队成员）。");
        if (string.IsNullOrWhiteSpace(globalId))
            throw new NexusException(NexusErrorKind.Configuration, "缺少 Mod 的全局标识（id）；请先读取 Nexus 页面。");
        var hasSummary = summary != null;
        var hasDescription = description != null;
        if (!hasSummary && !hasDescription)
            throw new NexusException(NexusErrorKind.Validation, "没有可写回的内容：请至少修改页面描述或填写短简介。");
        if (hasSummary && (string.IsNullOrWhiteSpace(summary) || summary!.Length > 350))
            throw new NexusException(NexusErrorKind.Validation, "短简介 summary 不能为空且最多 350 个字符；如不想修改短简介，请留空。");
        if (hasDescription && string.IsNullOrWhiteSpace(description))
            throw new NexusException(NexusErrorKind.Validation, "页面描述 description 不能为空。");

        var root = NormalizeBaseUrl(options.BaseUrl);
        var payload = new Dictionary<string, string>();
        if (hasSummary) payload["summary"] = summary!;
        if (hasDescription) payload["description"] = description!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 180)));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Patch, $"{root}/mods/{Uri.EscapeDataString(globalId.Trim())}");
            AddHeaders(req, options);
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOut), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw MapHttpError(resp.StatusCode, body, "write");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NexusException(NexusErrorKind.Timeout, $"写入 Nexus 页面超时（{options.TimeoutSeconds} 秒）。修改可能尚未生效，请刷新页面确认后再重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new NexusException(NexusErrorKind.Network, $"无法连接 Nexus Mods API：{FriendlyNetworkMessage(ex)} 修改可能尚未生效，请检查网络/系统代理后重试。", null, ex);
        }
    }

    private static string NormalizeBaseUrl(string? baseUrl)
    {
        var value = string.IsNullOrWhiteSpace(baseUrl) ? NexusOptions.DefaultBaseUrl : baseUrl.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new NexusException(NexusErrorKind.Configuration, "Nexus API 地址无效。");
        return value.TrimEnd('/');
    }

    private static void AddHeaders(HttpRequestMessage req, NexusOptions options)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", "DragonScrollDSD/1.0 (Skyrim DSD localization tool)");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
            req.Headers.TryAddWithoutValidation("apikey", options.ApiKey.Trim());
    }

    private static string ReadString(JsonElement obj, string name)
        => TryReadString(obj, name) ?? string.Empty;

    private static string? TryReadString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static NexusException MapHttpError(HttpStatusCode status, string body, string action)
    {
        var code = (int)status;
        var detail = ExtractProblemDetail(body);
        var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : "：" + detail;
        var isWrite = action == "write";
        var verb = isWrite ? "写入" : "读取";
        return code switch
        {
            400 or 422 => new NexusException(NexusErrorKind.Validation, $"Nexus 拒绝了{(isWrite ? "写入" : "读取")}请求（{code}）{suffix}", code),
            401 => new NexusException(NexusErrorKind.Auth, "Nexus API Key 无效或已过期（401）。请到「模型与输出 → Nexus Mods」更新个人 API Key。", code),
            403 => new NexusException(NexusErrorKind.Forbidden, isWrite
                ? "没有编辑该 Mod 页面的权限（403）。只有该 Mod 的作者或团队成员对应的 API Key 才能写回页面。"
                : "无权访问该 Nexus 页面（403）。该页面可能限制了访问或需要有效的 Nexus API Key。", code),
            404 => new NexusException(NexusErrorKind.NotFound, $"{verb}失败：找不到该 Nexus 页面（404）。请检查链接是否正确，或该 Mod 已隐藏/删除。" + suffix, code),
            409 => new NexusException(NexusErrorKind.Gone, "该 Mod 已被移除（409），无法编辑。", code),
            429 => new NexusException(NexusErrorKind.RateLimit, "Nexus API 请求过于频繁（429），请稍等片刻后重试。", code),
            451 => new NexusException(NexusErrorKind.AdultContent, "该 Mod 含成人内容，需要年龄验证凭据（451）。请填写已通过年龄验证账号的 Nexus API Key 后重试。", code),
            >= 500 => new NexusException(NexusErrorKind.Server, $"Nexus 服务暂时不可用（{code}），请稍后重试。{(isWrite ? "修改尚未生效。" : "")}", code),
            _ => new NexusException(NexusErrorKind.Format, $"Nexus API 返回错误（{code}）{suffix}", code),
        };
    }

    private static string ExtractProblemDetail(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (var name in new[] { "detail", "title", "message", "error" })
            {
                if (root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String)
                {
                    var v = (p.GetString() ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (v.Length > 0) return v.Length <= 220 ? v : v[..220] + "…";
                }
            }
        }
        catch (JsonException) { }
        return string.Empty;
    }

    private static string FriendlyNetworkMessage(HttpRequestException ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        if (msg.Contains("refused", StringComparison.OrdinalIgnoreCase) || msg.Contains("由于目标计算机积极拒绝", StringComparison.OrdinalIgnoreCase))
            return "连接被拒绝。";
        if (msg.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase) || msg.Contains("No such host", StringComparison.OrdinalIgnoreCase))
            return "无法解析 api.nexusmods.com（可能需要配置系统代理）。";
        if (msg.Contains("proxy", StringComparison.OrdinalIgnoreCase) || msg.Contains("代理", StringComparison.OrdinalIgnoreCase))
            return "代理连接失败（请检查系统代理是否正在运行）。";
        return msg;
    }
}
