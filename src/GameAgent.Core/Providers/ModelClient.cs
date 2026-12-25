using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameAgent.Core.Models;

namespace GameAgent.Core.Providers;

public interface IModelClient
{
    Task<IReadOnlyList<ModelInfo>> ListModelsAsync(ProviderConfig config, CancellationToken ct = default);
    Task<ModelLoadResult> LoadModelAsync(ProviderConfig config, string modelId, int contextLengthK, CancellationToken ct = default);
    Task<ModelUnloadResult> UnloadModelAsync(ProviderConfig config, string modelId, CancellationToken ct = default);
    Task<ChatResult> ChatAsync(ProviderConfig config, ChatRequest request, CancellationToken ct = default);
}

/// <summary>
/// 模型服务客户端：
/// - Ollama：通过原生 /api/tags、/api/generate(keep_alive)、/api/ps 实现模型列表与显存加载/卸载；对话走 /v1/chat/completions。
/// - OpenAI 兼容服务（vLLM、LM Studio、llama.cpp server、云端 API）：对话与模型列表走 /v1；加载=连通性校验，卸载只解除本地绑定。
/// 所有请求都可取消；网络/HTTP 错误统一包装成带中文说明的 ModelClientException。
/// </summary>
public sealed class ModelClient : IModelClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public ModelClient(HttpMessageHandler? handler = null)
    {
        _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _ownsHttpClient = true;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }

    // ------------------------------------------------------------------ 模型列表

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(ProviderConfig config, CancellationToken ct = default)
    {
        var url = ProviderEndpoints.ModelsUrl(config);
        var response = await SendAsync(HttpMethod.Get, url, null, config, 15_000, ct).ConfigureAwait(false);

        using var doc = ParseJson(response.Body, "模型列表");
        var root = doc.RootElement;
        var models = new List<ModelInfo>();

        if (config.Provider == ModelProvider.Ollama)
        {
            if (!TryGetProperty(root, "models", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new ModelClientException("Ollama 返回的模型列表格式异常（缺少 models 数组）。");

            foreach (var item in array.EnumerateArray())
            {
                if (!TryGetString(item, "name", out var name) || string.IsNullOrWhiteSpace(name)) continue;
                string? family = null, parameterSize = null, quantization = null;
                if (TryGetProperty(item, "details", out var details) && details.ValueKind == JsonValueKind.Object)
                {
                    TryGetString(details, "family", out family);
                    TryGetString(details, "parameter_size", out parameterSize);
                    TryGetString(details, "quantization_level", out quantization);
                }
                var size = TryGetLong(item, "size", out var s) ? s : 0;
                models.Add(new ModelInfo(name, family, parameterSize, quantization, size));
            }
        }
        else
        {
            if (!TryGetProperty(root, "data", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new ModelClientException("OpenAI 兼容服务返回的模型列表格式异常（缺少 data 数组）。");

            foreach (var item in array.EnumerateArray())
            {
                if (!TryGetString(item, "id", out var id) || string.IsNullOrWhiteSpace(id)) continue;
                models.Add(new ModelInfo(id));
            }
        }

        return models.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // ------------------------------------------------------------------ 加载 / 卸载

    public async Task<ModelLoadResult> LoadModelAsync(ProviderConfig config, string modelId, int contextLengthK, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new ModelClientException("未选择模型。");

        if (config.Provider == ModelProvider.OpenAICompatible)
        {
            // 远端模型无法由客户端真正“加载”，做一次最小对话校验接口、模型名与鉴权是否可用。
            var ping = new ChatRequest(
                modelId,
                new[] { ChatMessage.User("Reply with OK.") },
                MaxTokens: 16,
                Temperature: 0.0,
                TopP: 1.0,
                Mode: AgentMode.Instant,
                Tier: ThinkingTier.Off,
                ThinkingBudgetTokens: 0,
                AllowReasoning: false);
            await ChatCoreAsync(config, ping, 60_000, ct).ConfigureAwait(false);
            return new ModelLoadResult(true, "接口连通，远端模型已就绪（OpenAI 兼容模式不会在本地驻留模型）。");
        }

        var url = ProviderEndpoints.OllamaGenerateUrl(config.BaseUrl);
        var body = new JsonObject
        {
            ["model"] = modelId,
            ["prompt"] = string.Empty,
            ["stream"] = false,
            ["keep_alive"] = "30m"
        };
        await SendAsync(HttpMethod.Post, url, body.ToJsonString(), config, 600_000, ct).ConfigureAwait(false);

        long vram = 0;
        try
        {
            var ps = await SendAsync(HttpMethod.Get, ProviderEndpoints.OllamaPsUrl(config.BaseUrl), null, config, 8_000, ct).ConfigureAwait(false);
            using var psDoc = JsonDocument.Parse(ps.Body);
            if (TryGetProperty(psDoc.RootElement, "models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in arr.EnumerateArray())
                {
                    if (!TryGetString(m, "name", out var name)) continue;
                    if (!ModelNamesMatch(name, modelId)) continue;
                    if (TryGetLong(m, "size_vram", out var v)) vram = v;
                    break;
                }
            }
        }
        catch
        {
            // /api/ps 失败不影响“加载成功”的结论。
        }

        var message = vram > 0
            ? $"模型已加载到显存（约 {vram / 1024.0 / 1024.0 / 1024.0:F1} GB VRAM，keep_alive=30m）。"
            : "模型加载完成（keep_alive=30m）。";
        return new ModelLoadResult(true, message, vram);
    }

    public async Task<ModelUnloadResult> UnloadModelAsync(ProviderConfig config, string modelId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new ModelClientException("未选择要卸载的模型。");

        if (config.Provider == ModelProvider.OpenAICompatible)
            return new ModelUnloadResult(true, "已从 GameAgent 卸载；远端服务中的模型不会被关闭。");

        var body = new JsonObject
        {
            ["model"] = modelId,
            ["prompt"] = string.Empty,
            ["stream"] = false,
            ["keep_alive"] = 0
        };
        await SendAsync(HttpMethod.Post, ProviderEndpoints.OllamaGenerateUrl(config.BaseUrl), body.ToJsonString(), config, 60_000, ct).ConfigureAwait(false);
        return new ModelUnloadResult(true, $"已卸载 {modelId} 并通知 Ollama 释放显存。");
    }

    // ------------------------------------------------------------------ 对话

    public Task<ChatResult> ChatAsync(ProviderConfig config, ChatRequest request, CancellationToken ct = default)
        => ChatCoreAsync(config, request, 150_000, ct);

    private async Task<ChatResult> ChatCoreAsync(ProviderConfig config, ChatRequest request, int timeoutMs, CancellationToken ct)
    {
        var root = BuildChatBody(config, request);
        var url = ProviderEndpoints.ChatUrl(config);
        var stopwatch = Stopwatch.StartNew();
        var response = await SendAsync(HttpMethod.Post, url, root.ToJsonString(), config, timeoutMs, ct).ConfigureAwait(false);
        stopwatch.Stop();

        using var doc = ParseJson(response.Body, "对话响应");
        var rootEl = doc.RootElement;
        if (!TryGetProperty(rootEl, "choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new ModelClientException("模型响应格式异常：缺少 choices。");

        var choice = choices[0];
        if (!TryGetProperty(choice, "message", out var message) || message.ValueKind != JsonValueKind.Object)
            throw new ModelClientException("模型响应格式异常：缺少 message。");

        var content = ReadText(message, "content");
        var reasoning = ReadText(message, "reasoning_content");
        if (string.IsNullOrEmpty(reasoning)) reasoning = ReadText(message, "reasoning");
        var finishReason = TryGetString(choice, "finish_reason", out var fr) ? fr : string.Empty;

        var promptTokens = 0;
        var completionTokens = 0;
        if (TryGetProperty(rootEl, "usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (TryGetInt(usage, "prompt_tokens", out var p)) promptTokens = p;
            else if (TryGetInt(usage, "input_tokens", out p)) promptTokens = p;
            if (TryGetInt(usage, "completion_tokens", out var c)) completionTokens = c;
            else if (TryGetInt(usage, "output_tokens", out c)) completionTokens = c;
        }

        var model = TryGetString(rootEl, "model", out var m) ? m : request.Model;
        return new ChatResult(content, reasoning, finishReason, stopwatch.Elapsed.TotalMilliseconds, promptTokens, completionTokens, model);
    }

    internal static JsonObject BuildChatBody(ProviderConfig config, ChatRequest request)
    {
        var root = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = BuildMessages(request.Messages),
            ["max_tokens"] = request.MaxTokens,
            ["temperature"] = request.Temperature,
            ["top_p"] = request.TopP,
            ["stream"] = false
        };

        if (!string.IsNullOrWhiteSpace(config.ExtraBodyJson))
        {
            JsonNode? extraNode;
            try
            {
                extraNode = JsonNode.Parse(config.ExtraBodyJson);
            }
            catch (JsonException ex)
            {
                throw new ModelClientException($"附加请求参数不是合法 JSON：{ex.Message}");
            }

            if (extraNode is not JsonObject extra)
                throw new ModelClientException("附加请求参数必须是一个 JSON 对象，例如 {\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}。");

            foreach (var pair in extra.ToList())
            {
                if (pair.Key is "model" or "messages" or "stream" or "max_tokens") continue;
                root[pair.Key] = ApplyPlaceholders(pair.Value, request);
            }
        }

        return root;
    }

    private static JsonNode? ApplyPlaceholders(JsonNode? node, ChatRequest request)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var clone = new JsonObject();
                foreach (var pair in obj) clone[pair.Key] = ApplyPlaceholders(pair.Value, request);
                return clone;
            }
            case JsonArray arr:
            {
                var clone = new JsonArray();
                foreach (var item in arr) clone.Add(ApplyPlaceholders(item, request));
                return clone;
            }
            case JsonValue value when value.TryGetValue<string>(out var text):
            {
                return text switch
                {
                    "__THINK__" => JsonValue.Create(request.Mode == AgentMode.Adaptive && request.AllowReasoning),
                    "__BUDGET__" => JsonValue.Create(request.ThinkingBudgetTokens),
                    _ => JsonValue.Create(text)
                };
            }
            default:
                return node.DeepClone();
        }
    }

    private static JsonArray BuildMessages(IReadOnlyList<ChatMessage> messages)
    {
        var result = new JsonArray();
        foreach (var message in messages)
        {
            var item = new JsonObject { ["role"] = message.Role };
            if (message.ImageDataUrls.Count > 0)
            {
                var parts = new JsonArray();
                foreach (var image in message.ImageDataUrls)
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = image }
                    });
                }
                if (!string.IsNullOrEmpty(message.Text))
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = message.Text
                    });
                }
                item["content"] = parts;
            }
            else
            {
                item["content"] = message.Text;
            }
            result.Add(item);
        }
        return result;
    }

    // ------------------------------------------------------------------ HTTP 基础设施

    private sealed record RawResponse(string Body, int StatusCode);

    private async Task<RawResponse> SendAsync(HttpMethod method, string url, string? jsonBody, ProviderConfig config, int timeoutMs, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        HttpResponseMessage response;
        string body;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ModelClientException($"请求模型服务超时（{timeoutMs / 1000.0:0.#} 秒）：{url}");
        }
        catch (HttpRequestException ex)
        {
            throw new ModelClientException($"无法连接模型服务 {url}：{ex.Message}", null, ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtractApiError(body);
                var hint = status switch
                {
                    401 or 403 => "（API Key 可能无效或没有权限）",
                    404 => "（请检查服务地址与模型名称；Ollama 可能需要先 ollama pull 该模型）",
                    _ => string.Empty
                };
                throw new ModelClientException($"模型服务返回 HTTP {status}{hint}：{detail}", status);
            }
            return new RawResponse(body, status);
        }
    }

    private static JsonDocument ParseJson(string body, string what)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            var snippet = body.Length > 200 ? body[..200] + "…" : body;
            throw new ModelClientException($"模型服务返回的{what}不是合法 JSON：{ex.Message}。内容片段：{snippet}");
        }
    }

    private static string ExtractApiError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "空响应";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (TryGetProperty(root, "error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return Trim(error.GetString());
                if (error.ValueKind == JsonValueKind.Object && TryGetString(error, "message", out var msg)) return Trim(msg);
            }
            if (TryGetString(root, "message", out var m2)) return Trim(m2);
            if (TryGetString(root, "detail", out var d)) return Trim(d);
        }
        catch (JsonException)
        {
        }
        return Trim(body);

        static string Trim(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "未知错误";
            s = s.Trim();
            return s.Length > 400 ? s[..400] + "…" : s;
        }
    }

    private static string ReadText(JsonElement parent, string name)
    {
        if (!TryGetProperty(parent, name, out var value)) return string.Empty;
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString() ?? string.Empty;
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (var part in value.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
                    else if (part.ValueKind == JsonValueKind.Object)
                    {
                        if (TryGetString(part, "text", out var text)) sb.Append(text);
                        else if (TryGetString(part, "content", out var content)) sb.Append(content);
                    }
                }
                return sb.ToString();
            }
            case JsonValueKind.Null:
                return string.Empty;
            default:
                return value.ToString();
        }
    }

    private static bool ModelNamesMatch(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (!a.Contains(':') && string.Equals(a + ":latest", b, StringComparison.OrdinalIgnoreCase)) return true;
        if (!b.Contains(':') && string.Equals(b + ":latest", a, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!TryGetProperty(element, name, out var property)) return false;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetInt(JsonElement element, string name, out int value)
    {
        value = 0;
        if (!TryGetProperty(element, name, out var property)) return false;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value)) return true;
        if (property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out value)) return true;
        return false;
    }

    private static bool TryGetLong(JsonElement element, string name, out long value)
    {
        value = 0;
        if (!TryGetProperty(element, name, out var property)) return false;
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value);
    }
}
