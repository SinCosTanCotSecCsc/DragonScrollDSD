using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ScrollDSD.Core.Models;

namespace ScrollDSD.Core.Translation;

public enum LlmErrorKind { Connection, Timeout, Http, Format, Configuration, Canceled }

public sealed class LlmException : Exception
{
    public LlmErrorKind Kind { get; }
    public LlmException(LlmErrorKind kind, string message, Exception? inner = null) : base(message, inner) => Kind = kind;
}

/// <summary>HTTP client for local LLM servers: Ollama native API and OpenAI-compatible APIs (LM Studio, llama.cpp, vLLM…).</summary>
public sealed class LlmClient : IDisposable
{
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public LlmClient(HttpClient? http = null)
    {
        // Local model endpoints (Ollama / LM Studio / llama.cpp) should never go through a system HTTP proxy.
        _http = http ?? new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => _http.Dispose();

    public async Task<string> ChatAsync(LlmOptions options, string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.Model)) throw new LlmException(LlmErrorKind.Configuration, "尚未配置本地模型名称。请到“模型与输出”设置中填写或刷新模型。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 10, 1800)));
        try
        {
            return options.IsOllama
                ? await ChatOllamaAsync(options, systemPrompt, userPrompt, timeout.Token).ConfigureAwait(false)
                : await ChatOpenAiAsync(options, systemPrompt, userPrompt, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, $"本地模型在 {options.TimeoutSeconds} 秒内没有响应。可以调大超时时间、减少每批条数，或换用更小的模型。");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Connection, $"无法连接本地模型服务（{options.ActiveDisplayUrl()}）：{FriendlyNetworkMessage(ex)}", ex);
        }
    }

    public async Task<List<string>> ListModelsAsync(LlmOptions options, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Min(options.TimeoutSeconds, 30)));
        try
        {
            if (options.IsOllama)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, BuildOllamaUrls(options.BaseUrl).tags);
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) throw new LlmException(LlmErrorKind.Http, $"Ollama 返回 {(int)resp.StatusCode}：{Snippet(body)}");
                using var doc = JsonDocument.Parse(body);
                var models = new List<string>();
                if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (TryGetString(m, "name", out var name) || TryGetString(m, "model", out name)) models.Add(name);
                    }
                }
                return models.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            }
            else
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, BuildOpenAiUrls(options.BaseUrl).models);
                AddAuth(req, options);
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) throw new LlmException(LlmErrorKind.Http, $"模型服务返回 {(int)resp.StatusCode}：{Snippet(body)}");
                using var doc = JsonDocument.Parse(body);
                var models = new List<string>();
                if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (TryGetString(m, "id", out var id)) models.Add(id);
                    }
                }
                return models.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, "连接本地模型服务超时，请检查地址和端口。");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Connection, $"无法连接本地模型服务（{options.ActiveDisplayUrl()}）：{FriendlyNetworkMessage(ex)}", ex);
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.Format, "模型服务返回了无法解析的响应：" + ex.Message, ex);
        }
    }

    public async Task<string> TestConnectionAsync(LlmOptions options, CancellationToken ct = default)
    {
        var models = await ListModelsAsync(options, ct).ConfigureAwait(false);
        var listPart = models.Count > 0 ? $"检测到 {models.Count} 个模型（{string.Join("、", models.Take(4))}{(models.Count > 4 ? " …" : "")}）" : "服务在线，但未返回模型列表";
        if (string.IsNullOrWhiteSpace(options.Model))
            return "连接成功：" + listPart + "。尚未填写模型名称。";
        var reply = await ChatAsync(options, "你是一个连通性测试助手。只回复两个字：正常。", "ping", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(reply)) throw new LlmException(LlmErrorKind.Format, "模型返回了空响应。");
        return $"连接成功：{listPart}。模型 {options.Model} 响应正常。";
    }

    private async Task<string> ChatOllamaAsync(LlmOptions options, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var urls = BuildOllamaUrls(options.BaseUrl);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = options.Model,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt },
            },
            ["stream"] = false,
            ["format"] = "json",
            ["options"] = new Dictionary<string, object?> { ["temperature"] = Math.Clamp(options.Temperature, 0, 2) },
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload, JsonOut), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(urls.chat, content, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new LlmException(LlmErrorKind.Http, $"Ollama 返回 {(int)resp.StatusCode}：{Snippet(body)}");
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err)) throw new LlmException(LlmErrorKind.Http, "Ollama 错误：" + err.ToString());
            if (doc.RootElement.TryGetProperty("message", out var msg) && TryGetString(msg, "content", out var text)) return text;
            throw new LlmException(LlmErrorKind.Format, "Ollama 响应缺少 message.content，请确认模型已正确加载。");
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.Format, "Ollama 返回了无法解析的 JSON：" + Snippet(body), ex);
        }
    }

    private async Task<string> ChatOpenAiAsync(LlmOptions options, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var urls = BuildOpenAiUrls(options.BaseUrl);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = options.Model,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt },
            },
            ["temperature"] = Math.Clamp(options.Temperature, 0, 2),
            ["stream"] = false,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, urls.chat);
        AddAuth(req, options);
        req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOut), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new LlmException(LlmErrorKind.Http, $"模型服务返回 {(int)resp.StatusCode}：{Snippet(body)}");
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                var msg = err.ValueKind == JsonValueKind.Object && TryGetString(err, "message", out var em) ? em : err.ToString();
                throw new LlmException(LlmErrorKind.Http, "模型服务错误：" + msg);
            }
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw new LlmException(LlmErrorKind.Format, "模型响应缺少 choices。");
            var first = choices[0];
            if (!first.TryGetProperty("message", out var message)) throw new LlmException(LlmErrorKind.Format, "模型响应缺少 message。");
            if (TryGetString(message, "content", out var text)) return text;
            if (message.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var p in parts.EnumerateArray())
                {
                    if (TryGetString(p, "text", out var part)) sb.Append(part);
                }
                return sb.ToString();
            }
            return string.Empty;
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrorKind.Format, "模型服务返回了无法解析的 JSON：" + Snippet(body), ex);
        }
    }

    private static void AddAuth(HttpRequestMessage req, LlmOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey.Trim());
    }

    internal static (string chat, string tags) BuildOllamaUrls(string baseUrl)
    {
        var root = NormalizeRoot(baseUrl);
        if (root.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)) root = root[..^"/api/chat".Length];
        else if (root.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) root = root[..^"/api".Length];
        root = root.TrimEnd('/');
        return (root + "/api/chat", root + "/api/tags");
    }

    internal static (string chat, string models) BuildOpenAiUrls(string baseUrl)
    {
        var root = NormalizeRoot(baseUrl);
        if (root.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return (root, root[..^"/chat/completions".Length] + "/models");
        if (root.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            return (root[..^"/models".Length] + "/chat/completions", root);
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return (root + "/chat/completions", root + "/models");
        return (root + "/v1/chat/completions", root + "/v1/models");
    }

    private static string NormalizeRoot(string baseUrl)
    {
        var value = (baseUrl ?? string.Empty).Trim();
        if (value.Length == 0) throw new LlmException(LlmErrorKind.Configuration, "模型服务地址为空。");
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new LlmException(LlmErrorKind.Configuration, $"模型服务地址无效：{baseUrl}");
        return value.TrimEnd('/');
    }

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static string Snippet(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "（空响应）";
        var clean = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 300 ? clean : clean[..300] + "…";
    }

    private static string FriendlyNetworkMessage(HttpRequestException ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        if (msg.Contains("refused", StringComparison.OrdinalIgnoreCase) || msg.Contains("No connection could be made", StringComparison.OrdinalIgnoreCase) || msg.Contains("由于目标计算机积极拒绝", StringComparison.OrdinalIgnoreCase))
            return "连接被拒绝，服务可能没有启动。";
        if (msg.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase) || msg.Contains("No such host", StringComparison.OrdinalIgnoreCase))
            return "无法解析主机名。";
        return msg;
    }
}

internal static class LlmOptionsExtensions
{
    public static string ActiveDisplayUrl(this LlmOptions options) => options.BaseUrl;
}
