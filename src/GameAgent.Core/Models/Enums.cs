namespace GameAgent.Core.Models;

/// <summary>两种运行模式：动态思考（可分配思考预算）与瞬时动作（最低延迟）。</summary>
public enum AgentMode
{
    Adaptive,
    Instant
}

/// <summary>运行时状态。</summary>
public enum AgentRunState
{
    Idle,
    Running,
    Paused
}

public enum ThinkingTier
{
    Off,
    Minimal,
    Low,
    Medium,
    High
}

public enum ModelProvider
{
    Ollama,
    OpenAICompatible
}

public enum NoticeLevel
{
    Info,
    Success,
    Warning,
    Error
}

public static class AgentModeExtensions
{
    public static string ToDisplayName(this AgentMode mode) =>
        mode == AgentMode.Adaptive ? "动态思考" : "瞬时动作";

    public static string ToEnglishName(this AgentMode mode) =>
        mode == AgentMode.Adaptive ? "Adaptive Thinking" : "Instant";

    public static string ToDisplayName(this ThinkingTier tier) => tier switch
    {
        ThinkingTier.Off => "关闭",
        ThinkingTier.Minimal => "极简",
        ThinkingTier.Low => "轻量",
        ThinkingTier.Medium => "标准",
        ThinkingTier.High => "深度",
        _ => "未知"
    };
}
