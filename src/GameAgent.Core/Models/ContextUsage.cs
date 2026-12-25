namespace GameAgent.Core.Models;

/// <summary>
/// 一次上下文预算快照。UsedTokens 默认是估计值；当模型服务返回 usage 后改为真实 prompt_tokens。
/// 圆环展示 UsedTokens / ContextWindowTokens，输出预留单独记录在 OutputReserveTokens。
/// </summary>
public sealed record ContextUsage(
    int UsedTokens,
    int ContextWindowTokens,
    bool HasData,
    int SystemTokens = 0,
    int PromptTokens = 0,
    int VisionTokens = 0,
    int MemoryTokens = 0,
    int OutputReserveTokens = 0,
    bool IsEstimated = true)
{
    public double Ratio => ContextWindowTokens <= 0
        ? 0
        : Math.Clamp(UsedTokens / (double)ContextWindowTokens, 0, 1);

    public static ContextUsage Empty(int contextWindowTokens) => new(0, contextWindowTokens, false);

    public int Percent => (int)Math.Round(Ratio * 100);
}

public sealed record ThinkingDecision(
    int Turn,
    AgentMode Mode,
    ThinkingTier Tier,
    int ThinkingBudgetTokens,
    int MaxTokens,
    string Reason,
    int RecommendedLookaheadMs,
    int PlanMaxMs,
    PlanLimits Limits);
