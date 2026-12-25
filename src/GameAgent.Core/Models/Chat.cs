namespace GameAgent.Core.Models;

/// <summary>
/// 与具体模型服务无关的聊天消息。图片以 data URL 形式传递给 Providers 层。
/// </summary>
public sealed class ChatMessage
{
    public string Role { get; init; } = "user";
    public string Text { get; init; } = string.Empty;
    public IReadOnlyList<string> ImageDataUrls { get; init; } = Array.Empty<string>();

    public static ChatMessage System(string text) => new() { Role = "system", Text = text };
    public static ChatMessage User(string text, IReadOnlyList<string>? images = null) => new()
    {
        Role = "user",
        Text = text,
        ImageDataUrls = images ?? Array.Empty<string>()
    };
}

/// <summary>
/// 用户在底部输入框发送给模型的补充指令：可只有文字、只有图片，或两者都有。
/// 图片以 data URL 形式随下一轮请求一起发送。
/// </summary>
public sealed record UserNote(string Text, IReadOnlyList<string> ImageDataUrls)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Text) && ImageDataUrls.Count == 0;

    public static UserNote FromText(string text) => new(text ?? string.Empty, Array.Empty<string>());

    public static UserNote FromImages(string? text, IReadOnlyList<string>? images) =>
        new(text ?? string.Empty, images ?? Array.Empty<string>());
}

public sealed record ChatRequest(
    string Model,
    IReadOnlyList<ChatMessage> Messages,
    int MaxTokens,
    double Temperature,
    double TopP = 0.9,
    AgentMode Mode = AgentMode.Adaptive,
    ThinkingTier Tier = ThinkingTier.Medium,
    int ThinkingBudgetTokens = 0,
    bool AllowReasoning = true);

public sealed record ChatResult(
    string Content,
    string ReasoningContent,
    string FinishReason,
    double LatencyMs,
    int PromptTokens,
    int CompletionTokens,
    string Model);

public sealed record ModelLoadResult(bool Success, string Message, long VramBytes = 0);
public sealed record ModelUnloadResult(bool Success, string Message);

public sealed class ModelClientException : Exception
{
    public int? StatusCode { get; }

    public ModelClientException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
