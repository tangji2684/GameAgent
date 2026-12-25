using GameAgent.Core.Models;

namespace GameAgent.Core.Providers;

public sealed record ProviderConfig(ModelProvider Provider, string BaseUrl, string ApiKey = "", string ExtraBodyJson = "")
{
    public static ProviderConfig FromSettings(AgentSettings settings) => new(
        settings.ProviderKind,
        ProviderEndpoints.NormalizeBaseUrl(settings.BaseUrl, settings.ProviderKind),
        settings.ApiKey,
        settings.ExtraBodyJson);
}

/// <summary>统一整理 Ollama 原生 API 与 OpenAI 兼容 API 的地址，容忍用户输入 /v1、完整 chat/completions 地址或末尾斜杠。</summary>
public static class ProviderEndpoints
{
    public const string DefaultOllamaBase = "http://127.0.0.1:11434";
    public const string DefaultOpenAiBase = "http://127.0.0.1:8000/v1";

    public static string NormalizeBaseUrl(string? baseUrl, ModelProvider provider)
    {
        var url = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (url.Length == 0) url = provider == ModelProvider.Ollama ? DefaultOllamaBase : DefaultOpenAiBase;
        return url;
    }

    /// <summary>Ollama 原生 API 根地址（不带 /v1、/api 或 /chat/completions）。</summary>
    public static string OllamaNativeBase(string? baseUrl)
    {
        var url = NormalizeBaseUrl(baseUrl, ModelProvider.Ollama);
        if (url.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
            url = url[..^"/v1/chat/completions".Length];
        else if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url = url[..^"/chat/completions".Length];
        if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) url = url[..^3];
        if (url.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) url = url[..^4];
        return url.TrimEnd('/');
    }

    public static string OllamaChatUrl(string? baseUrl) => OllamaNativeBase(baseUrl) + "/v1/chat/completions";
    public static string OllamaTagsUrl(string? baseUrl) => OllamaNativeBase(baseUrl) + "/api/tags";
    public static string OllamaGenerateUrl(string? baseUrl) => OllamaNativeBase(baseUrl) + "/api/generate";
    public static string OllamaPsUrl(string? baseUrl) => OllamaNativeBase(baseUrl) + "/api/ps";

    /// <summary>OpenAI 兼容 API 的基础地址（通常以 /v1 结尾）。</summary>
    public static string OpenAiApiBase(string? baseUrl)
    {
        var url = NormalizeBaseUrl(baseUrl, ModelProvider.OpenAICompatible);
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url = url[..^"/chat/completions".Length];
        if (!url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            url += "/v1";
        return url;
    }

    public static string OpenAiChatUrl(string? baseUrl) => OpenAiApiBase(baseUrl) + "/chat/completions";
    public static string OpenAiModelsUrl(string? baseUrl) => OpenAiApiBase(baseUrl) + "/models";

    public static string ChatUrl(ProviderConfig config) => config.Provider == ModelProvider.Ollama
        ? OllamaChatUrl(config.BaseUrl)
        : OpenAiChatUrl(config.BaseUrl);

    public static string ModelsUrl(ProviderConfig config) => config.Provider == ModelProvider.Ollama
        ? OllamaTagsUrl(config.BaseUrl)
        : OpenAiModelsUrl(config.BaseUrl);
}
