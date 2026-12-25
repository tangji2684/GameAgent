using System.Text.Json;
using GameAgent.Core.Execution;
using GameAgent.Core.Models;
using GameAgent.Core.Planning;
using Xunit;

namespace GameAgent.Core.Tests;

public class ActionPlanParserTests
{
    private const string ValidJson = """
    {
      "think": "角色在平台边缘，前方有敌人。先向左移动并跳过去。",
      "memory": "位于第二关起始平台，左侧有缺口。",
      "confidence": 0.82,
      "actions": [
        {"op": "key_down", "key": "a"},
        {"op": "move", "dx": 180, "dy": -20, "duration_ms": 150},
        {"op": "tap", "key": "Space", "hold_ms": 60},
        {"op": "wait", "ms": 120},
        {"op": "key_up", "key": "a"}
      ]
    }
    """;

    [Fact]
    public void Parse_ValidPlan()
    {
        var result = ActionPlanParser.Parse(ValidJson, null, AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        var plan = result.Plan!;
        Assert.Equal(5, plan.Steps.Count);
        Assert.Equal(330, plan.DurationMs);
        Assert.Equal("A", plan.Steps[0].Key);
        Assert.Equal(180, plan.Steps[1].Dx);
        Assert.Equal(150, plan.Steps[1].DurationMs);
        Assert.Equal(60, plan.Steps[2].HoldMs);
        Assert.Equal(0.82, plan.Confidence, 3);
        Assert.Contains("平台边缘", plan.Think);
        Assert.Equal("位于第二关起始平台，左侧有缺口。", plan.Memory);
        Assert.True(plan.HadExplicitThink);
        Assert.False(plan.IsObserveOnly);
    }

    [Fact]
    public void Parse_HandlesFencesAndSurroundingText()
    {
        var content = "好的，下面是计划：\n```json\n" + ValidJson + "\n```\n执行吧。";
        var result = ActionPlanParser.Parse(content, null, AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.ExtractedJson);
        Assert.StartsWith("{", result.ExtractedJson);
        Assert.EndsWith("}", result.ExtractedJson);
    }

    [Fact]
    public void Parse_StripsInlineThinkBlock_AndUsesReasoningAsThink()
    {
        var content = "\u003cthink\u003e我先观察敌人位置，再决定向左跳。\u003c/think\u003e\n" + ValidJson.Replace("\"think\": \"角色在平台边缘，前方有敌人。先向左移动并跳过去。\",", "\"think\": \"\",");
        var result = ActionPlanParser.Parse(content, null, AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        Assert.Equal("我先观察敌人位置，再决定向左跳。", result.Plan!.Think);
        Assert.Contains("我先观察", result.Reasoning);
        Assert.True(result.Plan.HadExplicitThink);
        Assert.DoesNotContain("think", result.CleanedContent[..1]);
        Assert.StartsWith("{", result.CleanedContent);
    }

    [Fact]
    public void Parse_UnclosedThinkBlock_ReportsTruncation()
    {
        var result = ActionPlanParser.Parse("\u003cthink\u003e思考中…… {\"actions\": []", null, AgentMode.Adaptive);
        Assert.False(result.Success);
        Assert.Contains("未闭合", result.Error);
    }

    [Fact]
    public void Parse_UsesSeparateReasoningContent()
    {
        var content = ValidJson.Replace("\"think\": \"角色在平台边缘，前方有敌人。先向左移动并跳过去。\",", "\"think\": \"\",");
        var result = ActionPlanParser.Parse(content, "独立的 reasoning 内容", AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        Assert.Equal("独立的 reasoning 内容", result.Plan!.Think);
        Assert.True(result.Plan.HadExplicitThink);
    }

    [Theory]
    [InlineData("not json at all", "没有找到 JSON")]
    [InlineData("{ broken", "没有找到 JSON")]
    [InlineData("{\"actions\": \"key_down\"}", "actions 数组")]
    [InlineData("{\"think\": \"x\"}", "actions")]
    [InlineData("{\"actions\": [{\"op\": \"fly\", \"key\": \"W\"}]}", "未知动作")]
    [InlineData("{\"actions\": [{\"op\": \"tap\", \"key\": \"Hyper\"}]}", "不支持的键名")]
    [InlineData("{\"actions\": [{\"op\": \"click\", \"button\": \"side\"}]}", "不支持的鼠标键")]
    [InlineData("{\"actions\": 5}", "actions")]
    public void Parse_ReportsSpecificErrors(string content, string expected)
    {
        var result = ActionPlanParser.Parse(content, null, AgentMode.Adaptive);
        Assert.False(result.Success);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public void Parse_RejectsTooManySteps()
    {
        var steps = string.Join(",", Enumerable.Repeat("{\"op\":\"wait\",\"ms\":10}", 25));
        var result = ActionPlanParser.Parse("{\"actions\":[" + steps + "]}", null, AgentMode.Adaptive);
        Assert.False(result.Success);
        Assert.Contains("超过上限 24", result.Error);
    }

    [Fact]
    public void Parse_RejectsTotalDurationOverModeLimit()
    {
        var adaptive = ActionPlanParser.Parse("{\"actions\":[{\"op\":\"wait\",\"ms\":1200},{\"op\":\"wait\",\"ms\":1200},{\"op\":\"wait\",\"ms\":100}]}", null, AgentMode.Adaptive);
        Assert.False(adaptive.Success);
        Assert.Contains("2500ms", adaptive.Error);
        Assert.Contains("2400ms", adaptive.Error);

        // 同样的计划在瞬时动作模式下更不可能通过
        var instant = ActionPlanParser.Parse("{\"actions\":[{\"op\":\"move\",\"dx\":400,\"duration_ms\":480},{\"op\":\"wait\",\"ms\":100}]}", null, AgentMode.Instant);
        Assert.False(instant.Success);
        Assert.Contains("瞬时动作", instant.Error);
        Assert.Contains("520ms", instant.Error);
    }

    [Fact]
    public void Parse_ClampsValuesWithinSafeRanges()
    {
        var json = """
        {"confidence": 3.2, "actions": [
          {"op": "move", "dx": 99999, "dy": -99999, "duration_ms": 99999},
          {"op": "wait", "ms": 1},
          {"op": "click", "button": "right", "hold_ms": 5},
          {"op": "scroll", "dy": 0}
        ]}
        """;
        var result = ActionPlanParser.Parse(json, null, AgentMode.Instant);
        Assert.True(result.Success, result.Error);
        var plan = result.Plan!;
        Assert.Equal(1.0, plan.Confidence, 3);
        Assert.Equal(1200, plan.Steps[0].Dx);
        Assert.Equal(-1200, plan.Steps[0].Dy);
        Assert.Equal(480, plan.Steps[0].DurationMs);
        Assert.Equal(20, plan.Steps[1].Ms);
        Assert.Equal(20, plan.Steps[2].HoldMs);
        Assert.Equal("right", plan.Steps[2].Button);
        Assert.Equal(-120, plan.Steps[3].WheelDelta);
    }

    [Fact]
    public void Parse_EmptyActions_IsObserveOnly()
    {
        var result = ActionPlanParser.Parse("{\"think\":\"先看看\",\"confidence\":0.4,\"actions\":[]}", null, AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        Assert.True(result.Plan!.IsObserveOnly);
        Assert.Equal(0, result.Plan.DurationMs);
        Assert.Equal(0.4, result.Plan.Confidence, 3);
    }

    [Fact]
    public void Parse_HandlesStringNumbersAndAliases()
    {
        var json = """
        {"confidence": "0.65", "actions": [
          {"type": "mouse_move", "x": "100", "y": "-50", "ms": "200"},
          {"op": "keypress", "key": "Escape", "duration_ms": "80"},
          {"op": "releaseall"}
        ]}
        """;
        var result = ActionPlanParser.Parse(json, null, AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        Assert.Equal(100, result.Plan!.Steps[0].Dx);
        Assert.Equal(200, result.Plan.Steps[0].DurationMs);
        Assert.Equal("Esc", result.Plan.Steps[1].Key);
        Assert.Equal(80, result.Plan.Steps[1].HoldMs);
        Assert.Equal(ActionOp.ReleaseAll, result.Plan.Steps[2].Op);
    }

    [Fact]
    public void ExtractFirstJsonObject_IgnoresBracesInsideStrings()
    {
        var text = "prefix {\"think\": \"a } b { c\", \"actions\": []} suffix {ignored}";
        var json = ActionPlanParser.ExtractFirstJsonObject(text);
        Assert.Equal("{\"think\": \"a } b { c\", \"actions\": []}", json);
        using var doc = JsonDocument.Parse(json!);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    [Fact]
    public void Parse_SalvagesCompleteActions_FromTruncatedJson()
    {
        // 模拟 max_tokens 截断在 actions 数组中途：动作 1、2 完整，第 3 个只输出到一半。
        var truncated = "{\"think\":\"先向左移动并跳过去。\",\"memory\":\"位于平台边缘。\",\"confidence\":0.6," +
                        "\"actions\":[{\"op\":\"key_down\",\"key\":\"A\"},{\"op\":\"move\",\"dx\":120,\"dy\":-20,\"duration_ms\":150}," +
                        "{\"op\":\"tap\",\"key\":\"Spa";
        var result = ActionPlanParser.Parse(truncated, null, AgentMode.Adaptive);
        Assert.True(result.Success, result.Error);
        var plan = result.Plan!;
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal(ActionOp.KeyDown, plan.Steps[0].Op);
        Assert.Equal("A", plan.Steps[0].Key);
        Assert.Equal(120, plan.Steps[1].Dx);
        Assert.Equal(0.6, plan.Confidence, 3);
        Assert.Contains("先向左移动", plan.Think);
        Assert.Equal("位于平台边缘。", plan.Memory);
    }

    [Fact]
    public void Parse_RejectsTruncatedJson_WhenNoCompleteActionOrUnclosedPrefix()
    {
        // 连 actions 键名都没写完：无法抢救。
        var noActions = "{\"think\":\"长思考\",\"memory\":\"记忆\",\"confidence\":0.6,\"act";
        var result = ActionPlanParser.Parse(noActions, null, AgentMode.Adaptive);
        Assert.False(result.Success);
        Assert.Contains("没有找到 JSON 对象", result.Error);

        // think 字符串本身未闭合：前缀不合法，不能拼接。
        var unclosedThink = "{\"think\":\"还没写完的思考, \"actions\":[{\"op\":\"wait\",\"ms\":120}]";
        var second = ActionPlanParser.Parse(unclosedThink, null, AgentMode.Adaptive);
        Assert.False(second.Success);

        // actions 数组里没有任何完整对象。
        var zeroActions = "{\"think\":\"x\",\"actions\":[{\"op\":\"key";
        var third = ActionPlanParser.Parse(zeroActions, null, AgentMode.Adaptive);
        Assert.False(third.Success);
        Assert.Contains("没有找到 JSON 对象", third.Error);
    }
}

public class ActionPlanExecutorTests
{
    private static ActionStep Down(string key) => new(ActionOp.KeyDown, Key: key);
    private static ActionStep Up(string key) => new(ActionOp.KeyUp, Key: key);
    private static ActionStep Tap(string key, int hold) => new(ActionOp.Tap, Key: key, HoldMs: hold);
    private static ActionStep Move(int dx, int dy, int ms) => new(ActionOp.Move, Dx: dx, Dy: dy, DurationMs: ms);
    private static ActionStep Wait(int ms) => new(ActionOp.Wait, Ms: ms);
    private static ActionStep Click(string button, int hold) => new(ActionOp.Click, Button: button, HoldMs: hold);

    private static ActionPlan Plan(int durationMs, params ActionStep[] steps) =>
        new(steps, durationMs, "", "", 0.9, false, "{}");

    [Fact]
    public void Move_IsLinearAndSumsToExactDelta_At30Hz()
    {
        var executor = new ActionPlanExecutor();
        var plan = Plan(160, Move(240, -80, 160));
        executor.LoadPlan(plan, 0);

        var moves = new List<(int x, int y)>();
        ActionPlan? completed = null;
        for (var t = 0; t <= 200; t += 33)
        {
            var tick = executor.Tick(t);
            foreach (var ev in tick.Events.Where(e => e.Kind == InputEventKind.MouseMove)) moves.Add((ev.X, ev.Y));
            if (tick.CompletedPlan != null) { completed = tick.CompletedPlan; break; }
        }

        Assert.NotNull(completed);
        Assert.True(moves.Count >= 4);
        Assert.Equal(240, moves.Sum(m => m.x));
        Assert.Equal(-80, moves.Sum(m => m.y));
        // 单调、平滑（不会一股脑在最后一拍才移动）
        Assert.All(moves, m => Assert.InRange(m.x, 40, 70));
        Assert.False(executor.IsActive);
        Assert.Equal(0, executor.RemainingMs(200));
    }

    [Fact]
    public void FullPlan_ProducesExpectedEventsAndAutoReleasesHeldKey()
    {
        var executor = new ActionPlanExecutor();
        var plan = Plan(330, Down("W"), Move(100, 0, 100), Tap("Space", 60), Wait(120), Up("W"));
        executor.LoadPlan(plan, 0);

        var all = new List<(int t, InputEvent ev)>();
        ActionPlan? completed = null;
        for (var t = 0; t <= 500; t += 33)
        {
            var tick = executor.Tick(t);
            all.AddRange(tick.Events.Select(e => (t, e)));
            if (tick.CompletedPlan != null) { completed = tick.CompletedPlan; break; }
        }

        Assert.NotNull(completed);
        Assert.Equal(InputEventKind.KeyDown, all[0].ev.Kind);
        Assert.Equal((int)'W', all[0].ev.Code);
        Assert.Equal(1, all.Count(x => x.ev.Kind == InputEventKind.KeyDown && x.ev.Code == (int)'W'));
        // W 在计划中间只松开一次（最后的 key_up），没有多余的自动释放
        Assert.Equal(1, all.Count(x => x.ev.Kind == InputEventKind.KeyUp && x.ev.Code == (int)'W'));
        // Space tap：一次 down、一次 up
        Assert.Equal(1, all.Count(x => x.ev.Kind == InputEventKind.KeyDown && x.ev.Code == 0x20));
        Assert.Equal(1, all.Count(x => x.ev.Kind == InputEventKind.KeyUp && x.ev.Code == 0x20));
        // 总移动恰好 100
        Assert.Equal(100, all.Where(x => x.ev.Kind == InputEventKind.MouseMove).Sum(x => x.ev.X));
        // 时序：W down 最早，Space up 晚于 Space down，W up 在最后
        var downT = all.First(x => x.ev.Kind == InputEventKind.KeyUp && x.ev.Code == 0x20).t;
        var upT = all.First(x => x.ev.Kind == InputEventKind.KeyDown && x.ev.Code == 0x20).t;
        Assert.True(downT > upT);
        Assert.Equal(InputEventKind.KeyUp, all[^1].ev.Kind);
        Assert.Equal((int)'W', all[^1].ev.Code);
    }

    [Fact]
    public void PlanEnd_AutoReleasesStillHeldKey()
    {
        var executor = new ActionPlanExecutor();
        executor.LoadPlan(Plan(100, Down("W"), Wait(100)), 0);
        var events = new List<InputEvent>();
        ActionPlan? completed = null;
        for (var t = 0; t <= 132; t += 33)
        {
            var tick = executor.Tick(t);
            events.AddRange(tick.Events);
            if (tick.CompletedPlan != null) { completed = tick.CompletedPlan; break; }
        }
        Assert.NotNull(completed);
        Assert.Equal(InputEventKind.KeyDown, events[0].Kind);
        Assert.Contains(events, e => e.Kind == InputEventKind.KeyUp && e.Code == (int)'W');
        Assert.Equal(0, executor.HeldKeyCount);
    }

    [Fact]
    public void LoadPlan_WhileActive_ReturnsReleaseEventsForHeldKeysBeforeNewPlan()
    {
        var executor = new ActionPlanExecutor();
        executor.LoadPlan(Plan(1000, Down("W"), Move(200, 0, 500)), 0);
        var t1 = executor.Tick(0);
        var t2 = executor.Tick(50);
        Assert.Contains(t2.Events, e => e.Kind == InputEventKind.MouseMove);
        Assert.True(executor.IsActive);

        var releases = executor.LoadPlan(Plan(160, Up("W"), Move(0, 0, 100), Wait(60)), 60);
        Assert.Contains(releases, e => e.Kind == InputEventKind.KeyUp && e.Code == (int)'W');
        Assert.True(executor.IsActive);
        Assert.Equal(160, executor.RemainingMs(60));
        // 被替换计划的剩余位移不会补发
        var next = executor.Tick(60);
        Assert.DoesNotContain(next.Events, e => e.Kind == InputEventKind.MouseMove);
    }

    [Fact]
    public void Abort_ReleasesEverythingAndClearsPlan()
    {
        var executor = new ActionPlanExecutor();
        executor.LoadPlan(Plan(500, Down("W"), Down("Shift"), Click("left", 300), Wait(200)), 0);
        var tick = executor.Tick(0);
        Assert.Contains(tick.Events, e => e.Kind == InputEventKind.MouseButtonDown && e.Code == 0);
        Assert.Equal(2, executor.HeldKeyCount);

        var releases = executor.Abort();
        Assert.False(executor.IsActive);
        Assert.Equal(0, executor.HeldKeyCount);
        Assert.Equal(0, executor.HeldButtonCount);
        Assert.Contains(releases, e => e.Kind == InputEventKind.KeyUp && e.Code == (int)'W');
        Assert.Contains(releases, e => e.Kind == InputEventKind.KeyUp && e.Code == (int)'W' && e.X == 0);
        Assert.Contains(releases, e => e.Kind == InputEventKind.MouseButtonUp && e.Code == 0);
        Assert.Empty(executor.Tick(100).Events);
    }

    [Fact]
    public void ExtendedKeys_AreMarkedInEvents()
    {
        var executor = new ActionPlanExecutor();
        executor.LoadPlan(Plan(60, Tap("Up", 40), Wait(20)), 0);
        var events = new List<InputEvent>();
        for (var t = 0; t <= 100; t += 20) events.AddRange(executor.Tick(t).Events);
        var down = events.First(e => e.Kind == InputEventKind.KeyDown);
        Assert.Equal(0x26, down.Code);
        Assert.Equal(1, down.X);
        var up = events.First(e => e.Kind == InputEventKind.KeyUp);
        Assert.Equal(1, up.X);
    }

    [Fact]
    public void ScrollAndClick_AreEmittedAsExpected()
    {
        var executor = new ActionPlanExecutor();
        executor.LoadPlan(Plan(300, new ActionStep(ActionOp.Scroll, WheelDelta: -120), Click("right", 120), Wait(180)), 0);
        var events = new List<InputEvent>();
        for (var t = 0; t <= 400; t += 33)
        {
            var tick = executor.Tick(t);
            events.AddRange(tick.Events);
            if (tick.CompletedPlan != null) break;
        }
        Assert.Contains(events, e => e.Kind == InputEventKind.MouseWheel && e.Value == -120);
        Assert.Contains(events, e => e.Kind == InputEventKind.MouseButtonDown && e.Code == 1);
        Assert.Contains(events, e => e.Kind == InputEventKind.MouseButtonUp && e.Code == 1);
    }

    [Fact]
    public void ImmediateOnlyPlan_CompletesOnFirstTick()
    {
        var executor = new ActionPlanExecutor();
        executor.LoadPlan(Plan(0, Down("W"), Up("W")), 0);
        var tick = executor.Tick(0);
        Assert.NotNull(tick.CompletedPlan);
        Assert.Equal(new[] { InputEventKind.KeyDown, InputEventKind.KeyUp }, tick.Events.Select(e => e.Kind).ToArray());
        Assert.False(executor.IsActive);
    }
}
