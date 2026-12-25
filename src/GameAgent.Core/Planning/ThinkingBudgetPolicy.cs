using GameAgent.Core.Models;

namespace GameAgent.Core.Planning;

/// <summary>
/// “动态思考”的预算策略：
/// - Instant 模式永远不分配思考预算；
/// - Adaptive 模式按置信度、解析失败次数、稳定轮数与时间周期，在 极简/轻量/标准/深度 四档之间切换。
/// 首轮、刚切换模式、解析失败、置信度低于 0.60 时进入“深度”；连续高置信度时逐级降到“极简”；
/// 稳定运行 25 秒后自动安排一次周期性深度复核。
/// </summary>
public sealed class ThinkingBudgetPolicy
{
    public const int MinimalBudget = 96;
    public const int LowBudget = 160;
    public const int MediumBudget = 384;
    public const int HighBudget = 896;
    /// <summary>留给 JSON 计划本身（think/memory/actions）的输出 token 预算，与思考预算分开计算。</summary>
    public const int OutputReserveTokens = 640;
    /// <summary>瞬时动作模式的输出上限：无需思考，但必须足够写完 1–4 个动作的完整 JSON。</summary>
    public const int InstantMaxTokens = 384;
    /// <summary>解析失败后每次重试额外追加的输出预算上限，避免同一上限反复截断。</summary>
    public const int RetryBonusCap = 768;
    public const int RetryBonusStep = 256;
    public const int PeriodicReviewIntervalMs = 25_000;

    private AgentMode? _mode;
    private int _turn;
    private int _stableTurns;
    private int _parseFailures;
    private double? _lastConfidence;
    private bool _hasHigh;
    private long _lastHighAtMs;

    public int Turn => _turn;
    public int StableTurns => _stableTurns;
    public int ParseFailures => _parseFailures;
    public double? LastConfidence => _lastConfidence;

    public void Reset(AgentMode? mode = null)
    {
        _mode = mode;
        _turn = 0;
        _stableTurns = 0;
        _parseFailures = 0;
        _lastConfidence = null;
        _hasHigh = false;
        _lastHighAtMs = 0;
    }

    public ThinkingDecision BeginTurn(long nowMs, AgentMode mode, double latencyEwmaMs)
    {
        var modeSwitched = _mode != mode;
        if (modeSwitched)
        {
            // 首次规划或模式切换：清空稳定度，Adaptive 会因此先做一次深度思考。
            _mode = mode;
            _stableTurns = 0;
            _parseFailures = 0;
            _lastConfidence = null;
            _hasHigh = false;
        }

        _turn++;
        var limits = PlanLimits.For(mode);

        if (mode == AgentMode.Instant)
        {
            var lookaheadInstant = Math.Clamp((int)Math.Round(latencyEwmaMs * 1.05), 100, 420);
            return new ThinkingDecision(
                _turn, mode, ThinkingTier.Off, 0, InstantMaxTokens,
                "瞬时动作：跳过思考，直接输出短动作计划",
                lookaheadInstant, limits.MaxTotalMs, limits);
        }

        var firstTurn = _turn == 1 || modeSwitched;
        ThinkingTier tier;
        string reason;

        if (firstTurn)
        {
            tier = ThinkingTier.High;
            reason = "首次规划：先读懂画面、HUD 与当前目标";
        }
        else if (_parseFailures > 0)
        {
            tier = ThinkingTier.High;
            reason = "上一轮输出无效，提高预算以纠正格式与动作";
        }
        else if (_lastConfidence is { } conf && conf < 0.60)
        {
            tier = ThinkingTier.High;
            reason = $"上一轮置信度仅 {conf:F2}，需要更深入的判断";
        }
        else if (_hasHigh && nowMs - _lastHighAtMs >= PeriodicReviewIntervalMs)
        {
            tier = ThinkingTier.High;
            reason = "已稳定运行一段时间，进行周期性深度复核";
            _stableTurns = 0;
        }
        else if (_stableTurns >= 6)
        {
            tier = ThinkingTier.Minimal;
            reason = $"连续 {_stableTurns} 轮高置信度，进入省 token 的快速思考";
        }
        else if (_stableTurns >= 3)
        {
            tier = ThinkingTier.Low;
            reason = $"已连续 {_stableTurns} 轮高置信度，降低思考开销";
        }
        else
        {
            tier = ThinkingTier.Medium;
            reason = "保持标准思考强度，兼顾反应速度与判断质量";
        }

        if (tier == ThinkingTier.High)
        {
            _hasHigh = true;
            _lastHighAtMs = nowMs;
        }

        var budget = tier switch
        {
            ThinkingTier.Minimal => MinimalBudget,
            ThinkingTier.Low => LowBudget,
            ThinkingTier.High => HighBudget,
            _ => MediumBudget
        };
        var lookahead = Math.Clamp((int)Math.Round(latencyEwmaMs * 1.1), 120, 900);

        // 输出预算 = 思考预算 + JSON 计划预留 + 连续解析失败时的追加余量。
        // 推理模型的 reasoning_content 与 content 共用 max_tokens，JSON 若卡在 actions 中途会被截断，
        // 所以解析失败重试时必须明确抬高上限，而不是维持同一上限重复失败。
        var retryBonus = _parseFailures > 0 ? Math.Min(RetryBonusCap, _parseFailures * RetryBonusStep) : 0;

        return new ThinkingDecision(
            _turn, mode, tier, budget, budget + OutputReserveTokens + retryBonus, reason, lookahead, limits.MaxTotalMs, limits);
    }

    /// <summary>一轮响应解析成功后调用。</summary>
    public void RecordSuccess(double confidence)
    {
        _parseFailures = 0;
        _lastConfidence = Math.Clamp(confidence, 0, 1);
        _stableTurns = _lastConfidence >= 0.72 ? _stableTurns + 1 : 0;
    }

    /// <summary>一轮响应无法解析成合法计划时调用。</summary>
    public void RecordParseFailure()
    {
        _parseFailures++;
        _stableTurns = 0;
        _lastConfidence = 0.0;
    }
}
