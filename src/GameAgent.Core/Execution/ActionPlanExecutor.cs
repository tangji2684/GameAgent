using GameAgent.Core.Models;

namespace GameAgent.Core.Execution;

public sealed record ExecutionTick(IReadOnlyList<InputEvent> Events, ActionPlan? CompletedPlan);

/// <summary>
/// 平台无关的动作执行器：按时间戳推进计划，把动作展开为离散的输入事件序列。
/// 把鼠标 move 按计划时长线性插值，因此 30 Hz 输出时也能得到平滑的视角移动；
/// 每个计划结束或被替换时，自动释放所有仍按下的键与鼠标键，避免“卡键”。
/// </summary>
public sealed class ActionPlanExecutor
{
    private ActionPlan? _plan;
    private long _planStartMs;
    private int _stepIndex;
    private long _stepStartMs;
    private bool _downSent;
    private int _moveSentX;
    private int _moveSentY;
    private readonly Dictionary<int, int> _heldKeys = new(); // vk -> extended (0/1)
    private readonly HashSet<int> _heldButtons = new();

    public bool IsActive => _plan != null;
    public ActionPlan? CurrentPlan => _plan;
    public int TotalDurationMs => _plan?.DurationMs ?? 0;
    public int HeldKeyCount => _heldKeys.Count;
    public int HeldButtonCount => _heldButtons.Count;

    public int RemainingMs(long nowMs)
    {
        if (_plan == null) return 0;
        return (int)Math.Max(0, _plan.DurationMs - (nowMs - _planStartMs));
    }

    /// <summary>
    /// 装载新计划。若此前仍有按下的键/鼠标键（包括被打断的 tap/move 等），先返回它们的释放事件，
    /// 调用方必须在同一节拍内先注入这些释放事件，再注入 Tick 返回的事件。
    /// </summary>
    public IReadOnlyList<InputEvent> LoadPlan(ActionPlan plan, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var releases = ReleaseHeldEvents();
        _plan = plan;
        _planStartMs = nowMs;
        _stepIndex = 0;
        _stepStartMs = 0;
        _downSent = false;
        _moveSentX = 0;
        _moveSentY = 0;
        return releases;
    }

    /// <summary>中止当前计划并返回全部释放事件。</summary>
    public IReadOnlyList<InputEvent> Abort()
    {
        _plan = null;
        _stepIndex = 0;
        _stepStartMs = 0;
        _downSent = false;
        _moveSentX = 0;
        _moveSentY = 0;
        return ReleaseHeldEvents();
    }

    public ExecutionTick Tick(long nowMs)
    {
        if (_plan == null) return new ExecutionTick(Array.Empty<InputEvent>(), null);

        var plan = _plan;
        var events = new List<InputEvent>();
        var elapsed = Math.Max(0, nowMs - _planStartMs);
        var finishedSteps = false;

        while (_stepIndex < plan.Steps.Count)
        {
            var step = plan.Steps[_stepIndex];
            var stepElapsed = elapsed - _stepStartMs;

            switch (step.Op)
            {
                case ActionOp.KeyDown:
                    PressKey(step.Key, events);
                    _stepIndex++;
                    break;

                case ActionOp.KeyUp:
                    ReleaseKey(step.Key, events);
                    _stepIndex++;
                    break;

                case ActionOp.ReleaseAll:
                    events.AddRange(ReleaseHeldEvents());
                    _stepIndex++;
                    break;

                case ActionOp.Scroll:
                    events.Add(new InputEvent(InputEventKind.MouseWheel, Value: step.WheelDelta));
                    _stepIndex++;
                    break;

                case ActionOp.Wait:
                    if (stepElapsed >= step.Ms)
                    {
                        _stepIndex++;
                        _stepStartMs += step.Ms;
                        break;
                    }
                    finishedSteps = true;
                    break;

                case ActionOp.Tap:
                    if (!_downSent)
                    {
                        if (stepElapsed < 0) { finishedSteps = true; break; }
                        PressKey(step.Key, events);
                        _downSent = true;
                    }
                    if (elapsed >= _stepStartMs + step.HoldMs)
                    {
                        ReleaseKey(step.Key, events);
                        _stepIndex++;
                        _stepStartMs += step.HoldMs;
                        _downSent = false;
                        break;
                    }
                    finishedSteps = true;
                    break;

                case ActionOp.Click:
                    if (!_downSent)
                    {
                        if (stepElapsed < 0) { finishedSteps = true; break; }
                        PressButton(step.Button, events);
                        _downSent = true;
                    }
                    if (elapsed >= _stepStartMs + step.HoldMs)
                    {
                        ReleaseButton(step.Button, events);
                        _stepIndex++;
                        _stepStartMs += step.HoldMs;
                        _downSent = false;
                        break;
                    }
                    finishedSteps = true;
                    break;

                case ActionOp.Move:
                    if (stepElapsed < 0) { finishedSteps = true; break; }
                    var progress = step.DurationMs <= 0
                        ? 1.0
                        : Math.Clamp(stepElapsed / (double)step.DurationMs, 0.0, 1.0);
                    var wantX = (int)Math.Round(step.Dx * progress, MidpointRounding.AwayFromZero);
                    var wantY = (int)Math.Round(step.Dy * progress, MidpointRounding.AwayFromZero);
                    var deltaX = wantX - _moveSentX;
                    var deltaY = wantY - _moveSentY;
                    if (deltaX != 0 || deltaY != 0)
                    {
                        events.Add(new InputEvent(InputEventKind.MouseMove, X: deltaX, Y: deltaY));
                        _moveSentX = wantX;
                        _moveSentY = wantY;
                    }
                    if (progress >= 1.0)
                    {
                        _stepIndex++;
                        _stepStartMs += step.DurationMs;
                        _moveSentX = 0;
                        _moveSentY = 0;
                        break;
                    }
                    finishedSteps = true;
                    break;

                default:
                    _stepIndex++;
                    break;
            }

            if (finishedSteps) break;
        }

        if (_stepIndex >= plan.Steps.Count)
        {
            // 计划结束：自动释放所有仍按下的键和鼠标键。
            events.AddRange(ReleaseHeldEvents());
            _plan = null;
            _stepIndex = 0;
            _stepStartMs = 0;
            _downSent = false;
            _moveSentX = 0;
            _moveSentY = 0;
            return new ExecutionTick(events, plan);
        }

        return new ExecutionTick(events, null);
    }

    private void PressKey(string? key, List<InputEvent> events)
    {
        if (!KeyCatalog.TryMap(key, out var vk)) return;
        var extended = KeyCatalog.IsExtendedKey(vk) ? 1 : 0;
        if (_heldKeys.ContainsKey(vk)) return;
        _heldKeys[vk] = extended;
        events.Add(new InputEvent(InputEventKind.KeyDown, Code: vk, X: extended));
    }

    private void ReleaseKey(string? key, List<InputEvent> events)
    {
        if (!KeyCatalog.TryMap(key, out var vk)) return;
        var extended = _heldKeys.TryGetValue(vk, out var ext) ? ext : (KeyCatalog.IsExtendedKey(vk) ? 1 : 0);
        if (!_heldKeys.Remove(vk)) return;
        events.Add(new InputEvent(InputEventKind.KeyUp, Code: vk, X: extended));
    }

    private void PressButton(string? button, List<InputEvent> events)
    {
        var code = ButtonCode(button);
        if (!_heldButtons.Add(code)) return;
        events.Add(new InputEvent(InputEventKind.MouseButtonDown, Code: code));
    }

    private void ReleaseButton(string? button, List<InputEvent> events)
    {
        var code = ButtonCode(button);
        if (!_heldButtons.Remove(code)) return;
        events.Add(new InputEvent(InputEventKind.MouseButtonUp, Code: code));
    }

    private static int ButtonCode(string? button) => button?.ToLowerInvariant() switch
    {
        "right" => 1,
        "middle" => 2,
        _ => 0
    };

    private List<InputEvent> ReleaseHeldEvents()
    {
        var events = new List<InputEvent>();
        if (_heldKeys.Count > 0)
        {
            foreach (var pair in _heldKeys.OrderBy(p => p.Key))
                events.Add(new InputEvent(InputEventKind.KeyUp, Code: pair.Key, X: pair.Value));
            _heldKeys.Clear();
        }
        if (_heldButtons.Count > 0)
        {
            foreach (var button in _heldButtons.OrderBy(b => b))
                events.Add(new InputEvent(InputEventKind.MouseButtonUp, Code: button));
            _heldButtons.Clear();
        }
        return events;
    }
}
