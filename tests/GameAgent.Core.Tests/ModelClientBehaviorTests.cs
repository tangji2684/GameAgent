using System.Net;
using System.Text;
using System.Text.Json;
using GameAgent.Core.Models;
using GameAgent.Core.Providers;
using Xunit;

namespace GameAgent.Core.Tests;

public class ModelClientBehaviorTests
{
    private sealed record RecordedRequest(string Method, string Url, string Body, string? Authorization);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;
        public List<RecordedRequest> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method.Method,
                request.RequestUri!.ToString(),
                body,
                request.Headers.Authorization?.ToString()));
            return _responder(request, body);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static ProviderConfig Ollama(string? extra = null, string apiKey = "") =>
        new(ModelProvider.Ollama, "http://127.0.0.1:11434", apiKey, extra ?? string.Empty);

    private static ProviderConfig OpenAi(string baseUrl = "http://localhost:8000", string? extra = null) =>
        new(ModelProvider.OpenAICompatible, baseUrl, "sk-remote", extra ?? string.Empty);

    [Fact]
    public async Task Ollama_ListModels_ParsesNamesAndMetadata()
    {
        var handler = new StubHandler((req, _) => JsonResponse("""
        {"models":[
          {"name":"qwen2.5vl:7b","size":6400000000,"details":{"family":"qwen2","parameter_size":"7.6B","quantization_level":"Q4_K_M"}},
          {"name":"gemma3:12b","size":9000000000,"details":{"family":"gemma3","parameter_size":"12B","quantization_level":"Q4_0"}}
        ]}
        """));
        using var client = new ModelClient(handler);

        var models = await client.ListModelsAsync(Ollama());

        Assert.Single(handler.Requests);
        Assert.Equal("GET", handler.Requests[0].Method);
        Assert.Equal("http://127.0.0.1:11434/api/tags", handler.Requests[0].Url);
        Assert.Equal(2, models.Count);
        Assert.Equal("gemma3:12b", models[0].Id); // 按名称排序
        Assert.Equal("qwen2.5vl:7b", models[1].Id);
        Assert.Equal("7.6B", models[1].ParameterSize);
        Assert.Equal("Q4_K_M", models[1].Quantization);
        Assert.Contains("6.0 GB", models[1].ShortMeta);
    }

    [Fact]
    public async Task OpenAI_ListModels_UsesV1ModelsEndpoint_AndBearerToken()
    {
        var handler = new StubHandler((req, _) => JsonResponse("""
        {"data":[{"id":"qwen3-vl-8b"},{"id":"gpt-4o-mini"}]}
        """));
        using var client = new ModelClient(handler);

        var models = await client.ListModelsAsync(OpenAi("http://localhost:1234"));

        Assert.Equal("http://localhost:1234/v1/models", handler.Requests[0].Url);
        Assert.Equal("Bearer sk-remote", handler.Requests[0].Authorization);
        Assert.Equal(new[] { "gpt-4o-mini", "qwen3-vl-8b" }, models.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task Ollama_LoadModel_SendsKeepAlive_AndReadsVramFromPs()
    {
        var handler = new StubHandler((req, body) => req.RequestUri!.AbsolutePath switch
        {
            "/api/generate" => JsonResponse("{\"model\":\"qwen2.5vl:7b\",\"done\":true}"),
            "/api/ps" => JsonResponse("{\"models\":[{\"name\":\"qwen2.5vl:7b\",\"size_vram\":6442450944}]}"),
            _ => throw new InvalidOperationException("unexpected path")
        });
        using var client = new ModelClient(handler);

        var result = await client.LoadModelAsync(Ollama(), "qwen2.5vl:7b", 168);

        Assert.True(result.Success);
        Assert.Equal(6442450944, result.VramBytes);
        Assert.Contains("6.0 GB VRAM", result.Message);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("http://127.0.0.1:11434/api/generate", handler.Requests[0].Url);
        using var doc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("qwen2.5vl:7b", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("30m", doc.RootElement.GetProperty("keep_alive").GetString());
        Assert.Equal("", doc.RootElement.GetProperty("prompt").GetString());
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task Ollama_UnloadModel_SendsZeroKeepAlive()
    {
        var handler = new StubHandler((_, _) => JsonResponse("{\"done\":true}"));
        using var client = new ModelClient(handler);

        var result = await client.UnloadModelAsync(Ollama(), "qwen2.5vl:7b");

        Assert.True(result.Success);
        Assert.Contains("已卸载", result.Message);
        Assert.Single(handler.Requests);
        Assert.Equal("http://127.0.0.1:11434/api/generate", handler.Requests[0].Url);
        using var doc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal(0, doc.RootElement.GetProperty("keep_alive").GetInt32());
        Assert.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("keep_alive").ValueKind);
    }

    [Fact]
    public async Task Chat_SendsImagesBeforeText_AndMergesExtraBodyWithPlaceholders()
    {
        var handler = new StubHandler((_, _) => JsonResponse("""
        {"model":"qwen2.5vl:7b","choices":[{"message":{"role":"assistant","content":"{\"actions\":[]}","reasoning_content":"先观察一下"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":1234,"completion_tokens":56}}
        """));
        using var client = new ModelClient(handler);
        var config = Ollama("""{"chat_template_kwargs":{"enable_thinking":"__THINK__","budget":"__BUDGET__"},"max_tokens":9999,"temperature":0.6}""", apiKey: "ollama-key");

        var request = new ChatRequest(
            "qwen2.5vl:7b",
            new[]
            {
                ChatMessage.System("system prompt"),
                ChatMessage.User("看画面", new[] { "data:image/jpeg;base64,AAA", "data:image/jpeg;base64,BBB" })
            },
            MaxTokens: 704,
            Temperature: 0.25,
            Mode: AgentMode.Adaptive,
            Tier: ThinkingTier.Medium,
            ThinkingBudgetTokens: 384);
        var result = await client.ChatAsync(config, request);

        Assert.Single(handler.Requests);
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", handler.Requests[0].Url);
        Assert.Equal("Bearer ollama-key", handler.Requests[0].Authorization);
        using var doc = JsonDocument.Parse(handler.Requests[0].Body);
        var root = doc.RootElement;
        Assert.Equal("qwen2.5vl:7b", root.GetProperty("model").GetString());
        Assert.Equal(704, root.GetProperty("max_tokens").GetInt32()); // 附加参数不能覆盖预算
        Assert.Equal(0.6, root.GetProperty("temperature").GetDouble());
        Assert.True(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(384, root.GetProperty("chat_template_kwargs").GetProperty("budget").GetInt32());

        var messages = root.GetProperty("messages");
        Assert.Equal("system prompt", messages[0].GetProperty("content").GetString());
        var parts = messages[1].GetProperty("content");
        Assert.Equal(3, parts.GetArrayLength());
        Assert.Equal("image_url", parts[0].GetProperty("type").GetString());
        Assert.Equal("data:image/jpeg;base64,AAA", parts[0].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        Assert.Equal("text", parts[2].GetProperty("type").GetString());
        Assert.Equal("看画面", parts[2].GetProperty("text").GetString());

        Assert.Equal("{\"actions\":[]}", result.Content);
        Assert.Equal("先观察一下", result.ReasoningContent);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(1234, result.PromptTokens);
        Assert.Equal(56, result.CompletionTokens);
        Assert.True(result.LatencyMs >= 0);
    }

    [Fact]
    public async Task Chat_InstantMode_SetsThinkPlaceholderFalse()
    {
        var handler = new StubHandler((_, _) => JsonResponse("""
        {"choices":[{"message":{"content":"{\"actions\":[]}"},"finish_reason":"stop"}]}
        """));
        using var client = new ModelClient(handler);
        var config = Ollama("""{"chat_template_kwargs":{"enable_thinking":"__THINK__"}}""");

        await client.ChatAsync(config, new ChatRequest("m", new[] { ChatMessage.User("go") }, 256, 0.15, Mode: AgentMode.Instant, Tier: ThinkingTier.Off));

        using var doc = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.False(doc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    [Fact]
    public async Task OpenAi_Chat_NormalizesUrl_AndJoinsContentParts()
    {
        var handler = new StubHandler((_, _) => JsonResponse("""
        {"choices":[{"message":{"content":[{"type":"text","text":"{\"actions\":"},{"type":"text","text":"[]}"}],"reasoning":"思考字段"},"finish_reason":"length"}],
         "usage":{"input_tokens":10,"output_tokens":20}}
        """));
        using var client = new ModelClient(handler);

        var result = await client.ChatAsync(OpenAi("http://localhost:8000"), new ChatRequest("qwen3-vl", new[] { ChatMessage.User("hi") }, 100, 0.2));

        Assert.Equal("http://localhost:8000/v1/chat/completions", handler.Requests[0].Url);
        Assert.Equal("Bearer sk-remote", handler.Requests[0].Authorization);
        Assert.Equal("{\"actions\":[]}", result.Content);
        Assert.Equal("思考字段", result.ReasoningContent);
        Assert.Equal("length", result.FinishReason);
        Assert.Equal(10, result.PromptTokens);
        Assert.Equal(20, result.CompletionTokens);
    }

    [Fact]
    public async Task OpenAi_LoadModel_PingsAndUnload_DoesNotCallServer()
    {
        var handler = new StubHandler((_, _) => JsonResponse("""
        {"choices":[{"message":{"content":"OK"},"finish_reason":"stop"}]}
        """));
        using var client = new ModelClient(handler);

        var loaded = await client.LoadModelAsync(OpenAi("http://localhost:8000/v1"), "qwen3-vl", 32);
        Assert.True(loaded.Success);
        Assert.Contains("接口连通", loaded.Message);
        Assert.Single(handler.Requests);
        Assert.Equal("http://localhost:8000/v1/chat/completions", handler.Requests[0].Url);
        using (var doc = JsonDocument.Parse(handler.Requests[0].Body))
        {
            Assert.Equal("Reply with OK.", doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
            Assert.Equal(16, doc.RootElement.GetProperty("max_tokens").GetInt32());
        }

        var unloaded = await client.UnloadModelAsync(OpenAi("http://localhost:8000/v1"), "qwen3-vl");
        Assert.True(unloaded.Success);
        Assert.Single(handler.Requests); // 卸载不再请求远端
    }

    [Fact]
    public async Task HttpError_IsWrappedWithStatusAndApiMessage()
    {
        var handler = new StubHandler((_, _) => JsonResponse("{\"error\":{\"message\":\"model 'x' not found\"}}", HttpStatusCode.NotFound));
        using var client = new ModelClient(handler);

        var ex = await Assert.ThrowsAsync<ModelClientException>(() =>
            client.ChatAsync(Ollama(), new ChatRequest("x", new[] { ChatMessage.User("hi") }, 100, 0.2)));
        Assert.Equal(404, ex.StatusCode);
        Assert.Contains("HTTP 404", ex.Message);
        Assert.Contains("model 'x' not found", ex.Message);
        Assert.Contains("ollama pull", ex.Message);
    }

    [Fact]
    public async Task InvalidExtraBody_ThrowsBeforeSendingRequest()
    {
        var handler = new StubHandler((_, _) => JsonResponse("{}"));
        using var client = new ModelClient(handler);

        var ex = await Assert.ThrowsAsync<ModelClientException>(() =>
            client.ChatAsync(Ollama("[1,2,3]"), new ChatRequest("m", new[] { ChatMessage.User("hi") }, 100, 0.2)));
        Assert.Contains("JSON 对象", ex.Message);
        Assert.Empty(handler.Requests);

        var ex2 = await Assert.ThrowsAsync<ModelClientException>(() =>
            client.ChatAsync(Ollama("{not valid"), new ChatRequest("m", new[] { ChatMessage.User("hi") }, 100, 0.2)));
        Assert.Contains("不是合法 JSON", ex2.Message);
        Assert.Empty(handler.Requests);
    }
}
