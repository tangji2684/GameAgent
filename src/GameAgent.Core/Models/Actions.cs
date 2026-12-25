namespace GameAgent.Core.Models;

public enum ActionOp
{
    KeyDown,
    KeyUp,
    Tap,
    Move,
    Click,
    Scroll,
    Wait,
    ReleaseAll
}

/// <summary>协议里的一个原子动作。字段语义随 Op 变化，详见 ActionPlanParser。</summary>
public sealed record ActionStep(
    ActionOp Op,
    string? Key = null,
    string? Button = null,
    int Dx = 0,
    int Dy = 0,
    int DurationMs = 0,
    int HoldMs = 0,
    int Ms = 0,
    int WheelDelta = 0);

/// <summary>一次模型响应解析出的动作计划。</summary>
public sealed record ActionPlan(
    IReadOnlyList<ActionStep> Steps,
    int DurationMs,
    string Think,
    string Memory,
    double Confidence,
    bool HadExplicitThink,
    string RawJson)
{
    public bool IsObserveOnly => Steps.Count == 0;
}

public enum InputEventKind
{
    KeyDown,
    KeyUp,
    MouseMove,
    MouseButtonDown,
    MouseButtonUp,
    MouseWheel
}

/// <summary>执行器输出的、与平台无关的输入事件；由 WinUI 层的 InputInjector 翻译成 SendInput。</summary>
/// <param name="Kind">事件类型。</param>
/// <param name="Code">键事件为虚拟键码 VK；鼠标键事件为 0=左 1=右 2=中。</param>
/// <param name="X">鼠标移动 dx；键事件时为是否扩展键（0/1）。</param>
/// <param name="Y">鼠标移动 dy。</param>
/// <param name="Value">滚轮增量（Windows 标准为 ±120 的倍数）。</param>
public sealed record InputEvent(InputEventKind Kind, int Code = 0, int X = 0, int Y = 0, int Value = 0);

/// <summary>
/// 计划执行限制。Adaptive 允许更长的动作段以便模型“想一步、做一步”；
/// Instant 限制在很短的时间片内，保证低延迟闭环。
/// </summary>
public sealed record PlanLimits(
    int MaxSteps,
    int MaxTotalMs,
    int MaxMovePixels,
    int MaxWaitMs,
    (int Min, int Max) HoldMs,
    (int Min, int Max) MoveMs,
    (int Min, int Max) ClickHoldMs,
    (int Min, int Max) WaitMs)
{
    public static PlanLimits For(AgentMode mode) => mode == AgentMode.Adaptive
        ? new PlanLimits(
            MaxSteps: 24, MaxTotalMs: 2400, MaxMovePixels: 1600, MaxWaitMs: 1200,
            HoldMs: (20, 1500), MoveMs: (30, 1000), ClickHoldMs: (20, 800), WaitMs: (10, 1200))
        : new PlanLimits(
            MaxSteps: 8, MaxTotalMs: 520, MaxMovePixels: 1200, MaxWaitMs: 450,
            HoldMs: (20, 300), MoveMs: (30, 480), ClickHoldMs: (20, 300), WaitMs: (20, 450));
}

/// <summary>日志/界面使用的动作摘要，例如 "W 按住 600ms → 鼠标 (+240, −30) · 160ms → Space 轻按 60ms → W 松开"。</summary>
public static class ActionSummaryFormatter
{
    public static string Format(ActionPlan? plan)
    {
        if (plan == null) return string.Empty;
        if (plan.Steps.Count == 0) return "仅观察，不输入";
        return string.Join("  →  ", plan.Steps.Select(FormatStep));
    }

    public static string FormatStep(ActionStep s) => s.Op switch
    {
        ActionOp.KeyDown => $"{s.Key} 按下",
        ActionOp.Tap => $"{s.Key} 轻按 {s.HoldMs}ms",
        ActionOp.Move => $"鼠标 ({Signed(s.Dx)}, {Signed(s.Dy)}) · {s.DurationMs}ms",
        ActionOp.Wait => $"等待 {s.Ms}ms",
        ActionOp.Click => $"{ButtonDisplay(s.Button)}按下 {s.HoldMs}ms",
        ActionOp.Scroll => $"滚轮 {(s.WheelDelta >= 0 ? "+" : "")}{s.WheelDelta}",
        ActionOp.KeyUp => $"{s.Key} 松开",
        ActionOp.ReleaseAll => "全部释放",
        _ => s.Op.ToString()
    };

    private static string ButtonDisplay(string? button) => button switch
    {
        "right" => "鼠标右键 ",
        "middle" => "鼠标中键 ",
        _ => "鼠标左键 "
    };

    private static string Signed(int value) => value >= 0 ? $"+{value}" : value.ToString();
}
