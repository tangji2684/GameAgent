using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameAgent.Core.Models;

namespace GameAgent.Core.Planning;

public sealed record PlanParseResult(
    ActionPlan? Plan,
    string? Error,
    string ExtractedJson,
    string Think,
    string Reasoning,
    string CleanedContent)
{
    public bool Success => Plan != null;
}

/// <summary>
/// 把模型输出解析成受约束的动作计划。
/// 支持：Markdown 代码块、前后解释文字、&lt;think&gt; 内联思考、reasoning_content 字段、
/// 字符串形式的数字、常见动作别名。所有数值都会被钳制到安全范围，未知动作或非法键名会明确报错。
/// </summary>
public static class ActionPlanParser
{
    private const int MaxThinkChars = 4000;
    private const int MaxMemoryChars = 500;
    private static readonly Regex ThinkBlockRegex = new(@"<think>(.*?)</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OpenThinkTagRegex = new(@"<think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static PlanParseResult Parse(string? content, string? reasoningContent, AgentMode mode)
    {
        var limits = PlanLimits.For(mode);
        var reasoning = (reasoningContent ?? string.Empty).Trim();
        var rawContent = content ?? string.Empty;

        // 1) 剥离内联  thinking 块（部分推理模型会把它放在 content 里）。
        var inlineBlocks = new StringBuilder();
        foreach (Match match in ThinkBlockRegex.Matches(rawContent))
        {
            if (inlineBlocks.Length > 0) inlineBlocks.Append('\n');
            inlineBlocks.Append(match.Groups[1].Value.Trim());
        }
        if (inlineBlocks.Length > 0) reasoning = string.IsNullOrWhiteSpace(reasoning) ? inlineBlocks.ToString() : reasoning + "\n" + inlineBlocks;
        var cleaned = ThinkBlockRegex.Replace(rawContent, string.Empty).Trim();

        // 未闭合的  thinking：模型很可能把预算都花在思考上，被 max_tokens 截断了。
        if (OpenThinkTagRegex.IsMatch(cleaned))
        {
            var idx = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            var tail = cleaned[(idx + 7)..].Trim();
            if (!string.IsNullOrWhiteSpace(tail))
                reasoning = string.IsNullOrWhiteSpace(reasoning) ? tail : reasoning + "\n" + tail;
            return Fail("思考块未闭合，动作 JSON 被截断；请提高思考预算或缩短思考内容。", string.Empty, reasoning, cleaned);
        }

        if (string.IsNullOrWhiteSpace(cleaned))
            return Fail("模型只输出了思考，没有输出动作 JSON（可能被 max_tokens 截断）。", string.Empty, reasoning, cleaned);

        // 2) 提取第一个花括号平衡的 JSON 对象。
        // 输出上限耗尽时 JSON 可能在 actions 数组中途断开：此时 ExtractFirstJsonObject 可能退而提取到
        // actions 里某一个完整的动作对象（缺少 actions 数组），所以再准备一个“截断抢救”候选。
        var extracted = ExtractFirstJsonObject(cleaned);
        var salvaged = TrySalvageTruncatedJson(cleaned);
        var candidates = new List<string>(2);
        if (extracted != null) candidates.Add(extracted);
        if (salvaged != null && !string.Equals(salvaged, extracted, StringComparison.Ordinal)) candidates.Add(salvaged);
        if (candidates.Count == 0)
            return Fail("响应中没有找到 JSON 对象。", string.Empty, reasoning, cleaned);

        PlanParseResult? firstFailure = null;
        foreach (var candidate in candidates)
        {
            var attempt = ParseJson(candidate, mode, limits, reasoning, cleaned);
            if (attempt.Success) return attempt;
            firstFailure ??= attempt;
            // 只有“截断后只提取到内部动作对象”的情况才继续尝试抢救候选；其他错误保持原有提示。
            if (!(attempt.Error?.StartsWith("JSON 缺少 actions", StringComparison.Ordinal) ?? false)) break;
        }
        return firstFailure!;
    }

    private static PlanParseResult ParseJson(string json, AgentMode mode, PlanLimits limits, string reasoning, string cleaned)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return Fail($"JSON 语法错误：{ex.Message}", json, reasoning, cleaned);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Fail("JSON 顶层必须是一个对象。", json, reasoning, cleaned);

            if (!TryGetProperty(root, "actions", out var actionsElement) || actionsElement.ValueKind != JsonValueKind.Array)
                return Fail("JSON 缺少 actions 数组。", json, reasoning, cleaned);

            var rawThink = TryGetString(root, "think", out var thinkText) ? thinkText : string.Empty;
            var memory = TryGetString(root, "memory", out var memoryText) ? memoryText : string.Empty;
            var think = !string.IsNullOrWhiteSpace(rawThink) ? rawThink.Trim() : reasoning.Trim();
            var hadExplicitThink = !string.IsNullOrWhiteSpace(rawThink) || !string.IsNullOrWhiteSpace(reasoning);

            var confidence = 0.5;
            if (TryGetProperty(root, "confidence", out var confidenceElement))
            {
                if (TryReadDouble(confidenceElement, out var c) && double.IsFinite(c))
                    confidence = Math.Clamp(c, 0.0, 1.0);
            }

            var actionCount = actionsElement.GetArrayLength();
            if (actionCount > limits.MaxSteps)
                return Fail($"actions 数量 {actionCount} 超过上限 {limits.MaxSteps}。", json, reasoning, cleaned);

            var steps = new List<ActionStep>(actionCount);
            var index = 0;
            foreach (var stepElement in actionsElement.EnumerateArray())
            {
                index++;
                if (stepElement.ValueKind != JsonValueKind.Object)
                    return Fail($"actions 第 {index} 项不是对象。", json, reasoning, cleaned);

                var parsed = ParseStep(stepElement, mode, limits, out var step, out var error);
                if (!parsed)
                    return Fail($"actions 第 {index} 项无效：{error}", json, reasoning, cleaned);
                steps.Add(step!);
            }

            var totalMs = steps.Sum(GetStepDurationMs);
            if (totalMs > limits.MaxTotalMs)
            {
                var modeName = mode == AgentMode.Adaptive ? "动态思考" : "瞬时动作";
                return Fail($"计划总时长 {totalMs}ms 超过{modeName}模式上限 {limits.MaxTotalMs}ms，请缩短计划。", json, reasoning, cleaned);
            }

            var plan = new ActionPlan(
                steps,
                totalMs,
                Clip(think, MaxThinkChars),
                Clip(memory, MaxMemoryChars),
                Math.Round(confidence, 3),
                hadExplicitThink,
                json);
            return new PlanParseResult(plan, null, json, plan.Think, reasoning, cleaned);
        }
    }

    private static PlanParseResult Fail(string error, string json, string reasoning, string cleaned) =>
        new(null, error, json, reasoning, reasoning, cleaned);

    private static bool ParseStep(JsonElement element, AgentMode mode, PlanLimits limits, out ActionStep? step, out string error)
    {
        step = null;
        error = string.Empty;

        if (!TryGetString(element, "op", out var rawOp) && !TryGetString(element, "type", out rawOp))
        {
            error = "缺少 op 字段。";
            return false;
        }

        var op = NormalizeOp(rawOp);
        if (op == null)
        {
            error = $"未知动作 \"{rawOp}\"。";
            return false;
        }

        switch (op.Value)
        {
            case ActionOp.KeyDown:
            case ActionOp.KeyUp:
            {
                if (!TryGetKey(element, out var keyName, out error)) return false;
                step = new ActionStep(op.Value, Key: keyName);
                return true;
            }
            case ActionOp.Tap:
            {
                if (!TryGetKey(element, out var keyName, out error)) return false;
                var hold = ReadInt(element, "hold_ms", limits.HoldMs.Min, limits.HoldMs.Min, limits.HoldMs.Max, aliases: new[] { "ms", "duration_ms" });
                step = new ActionStep(op.Value, Key: keyName, HoldMs: hold);
                return true;
            }
            case ActionOp.Move:
            {
                var dx = ReadInt(element, "dx", 0, -limits.MaxMovePixels, limits.MaxMovePixels, aliases: new[] { "x" });
                var dy = ReadInt(element, "dy", 0, -limits.MaxMovePixels, limits.MaxMovePixels, aliases: new[] { "y" });
                var duration = ReadInt(element, "duration_ms", 160, limits.MoveMs.Min, limits.MoveMs.Max, aliases: new[] { "ms", "time_ms" });
                if (Math.Abs(dx) > limits.MaxMovePixels || Math.Abs(dy) > limits.MaxMovePixels)
                {
                    dx = Math.Clamp(dx, -limits.MaxMovePixels, limits.MaxMovePixels);
                    dy = Math.Clamp(dy, -limits.MaxMovePixels, limits.MaxMovePixels);
                }
                step = new ActionStep(op.Value, Dx: dx, Dy: dy, DurationMs: duration);
                return true;
            }
            case ActionOp.Click:
            {
                if (!TryGetButton(element, out var button, out error)) return false;
                var hold = ReadInt(element, "hold_ms", limits.ClickHoldMs.Min, limits.ClickHoldMs.Min, limits.ClickHoldMs.Max, aliases: new[] { "ms", "duration_ms" });
                step = new ActionStep(op.Value, Button: button, HoldMs: hold);
                return true;
            }
            case ActionOp.Scroll:
            {
                var delta = ReadInt(element, "dy", -120, -2400, 2400, aliases: new[] { "delta", "amount" });
                if (delta == 0) delta = -120;
                step = new ActionStep(op.Value, WheelDelta: delta);
                return true;
            }
            case ActionOp.Wait:
            {
                var ms = ReadInt(element, "ms", 100, limits.WaitMs.Min, Math.Min(limits.MaxWaitMs, limits.MaxTotalMs), aliases: new[] { "duration_ms", "time_ms" });
                step = new ActionStep(op.Value, Ms: ms);
                return true;
            }
            case ActionOp.ReleaseAll:
            {
                step = new ActionStep(op.Value);
                return true;
            }
            default:
                error = $"不支持的动作 {op.Value}。";
                return false;
        }
    }

    private static int GetStepDurationMs(ActionStep s) => s.Op switch
    {
        ActionOp.Tap => s.HoldMs,
        ActionOp.Click => s.HoldMs,
        ActionOp.Move => s.DurationMs,
        ActionOp.Wait => s.Ms,
        _ => 0
    };

    private static ActionOp? NormalizeOp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var key = raw.Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
        return key switch
        {
            "key_down" or "keydown" or "down" => ActionOp.KeyDown,
            "key_up" or "keyup" or "up" or "release" => ActionOp.KeyUp,
            "tap" or "key_tap" or "keypress" or "key_press" or "press" => ActionOp.Tap,
            "move" or "mouse_move" or "mousemove" or "look" => ActionOp.Move,
            "click" or "mouse_click" or "mouseclick" => ActionOp.Click,
            "scroll" or "wheel" or "mouse_wheel" or "mousewheel" => ActionOp.Scroll,
            "wait" or "delay" or "sleep" => ActionOp.Wait,
            "release_all" or "releaseall" or "release_keys" => ActionOp.ReleaseAll,
            _ => null
        };
    }

    private static bool TryGetKey(JsonElement element, out string key, out string error)
    {
        key = string.Empty;
        error = string.Empty;
        if (!TryGetString(element, "key", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            error = "缺少 key 字段。";
            return false;
        }
        if (!KeyCatalog.TryMap(raw, out _))
        {
            error = $"不支持的键名 \"{raw}\"。";
            return false;
        }
        key = KeyCatalog.Canonicalize(raw);
        return true;
    }

    private static bool TryGetButton(JsonElement element, out string button, out string error)
    {
        button = "left";
        error = string.Empty;
        if (!TryGetString(element, "button", out var raw) || string.IsNullOrWhiteSpace(raw)) return true;
        var normalized = raw.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "left":
            case "l":
            case "mouse_left":
                button = "left";
                return true;
            case "right":
            case "r":
            case "mouse_right":
                button = "right";
                return true;
            case "middle":
            case "m":
            case "mouse_middle":
                button = "middle";
                return true;
            default:
                error = $"不支持的鼠标键 \"{raw}\"（可用 left/right/middle）。";
                return false;
        }
    }

    private static int ReadInt(JsonElement element, string name, int fallback, int min, int max, string[]? aliases = null)
    {
        if (!TryGetProperty(element, name, out var value) && aliases != null)
        {
            foreach (var alias in aliases)
            {
                if (TryGetProperty(element, alias, out value)) break;
            }
        }
        if (!TryReadDouble(value, out var number) || !double.IsFinite(number)) return fallback;
        var rounded = (int)Math.Round(number, MidpointRounding.AwayFromZero);
        return Math.Clamp(rounded, min, max);
    }

    private static bool TryReadDouble(JsonElement element, out double value)
    {
        value = 0;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDouble(out value);
            case JsonValueKind.String:
                return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            default:
                return false;
        }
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
        if (property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return true;
        }
        return false;
    }

    /// <summary>从任意文本中提取第一个语法上平衡的 JSON 对象（正确跳过字符串里的花括号）。</summary>
    public static string? ExtractFirstJsonObject(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var start = text.IndexOf('{');
        while (start >= 0)
        {
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var i = start; i < text.Length; i++)
            {
                var ch = text[i];
                if (inString)
                {
                    if (escaped) { escaped = false; continue; }
                    if (ch == '\\') { escaped = true; continue; }
                    if (ch == '"') inString = false;
                    continue;
                }

                if (ch == '"') { inString = true; continue; }
                if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0) return text.Substring(start, i - start + 1);
                }
            }
            start = text.IndexOf('{', start + 1);
        }
        return null;
    }

    /// <summary>
    /// 尝试修复被 max_tokens 截断的 JSON：保留 "actions": [ 之前的完整字段，
    /// 只收集数组中已经完整闭合且语法合法的动作对象，丢弃最后被截断的那一项。
    /// 前缀不合法或没有任何完整动作时返回 null。
    /// </summary>
    internal static string? TrySalvageTruncatedJson(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var start = text.IndexOf('{');
        if (start < 0) return null;

        var match = Regex.Match(text, "\"actions\"\\s*:\\s*\\[", RegexOptions.IgnoreCase);
        if (!match.Success) return null;

        var prefix = text.Substring(start, match.Index - start);
        try
        {
            using var prefixDoc = JsonDocument.Parse(prefix + "\"actions\":[]}");
            if (prefixDoc.RootElement.ValueKind != JsonValueKind.Object) return null;
        }
        catch (JsonException)
        {
            return null;
        }

        var elements = new List<string>();
        var i = match.Index + match.Length;
        while (i < text.Length)
        {
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ',')) i++;
            if (i >= text.Length || text[i] == ']' || text[i] != '{') break;
            var end = FindBalancedObjectEnd(text, i);
            if (end < 0) break;
            var element = text.Substring(i, end - i + 1);
            try
            {
                using var doc = JsonDocument.Parse(element);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) break;
            }
            catch (JsonException)
            {
                break;
            }
            elements.Add(element);
            i = end + 1;
        }

        if (elements.Count == 0) return null;
        return prefix + "\"actions\":[" + string.Join(",", elements) + "]}";
    }

    private static int FindBalancedObjectEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{' || ch == '[') depth++;
            else if (ch == '}' || ch == ']')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static string Clip(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var trimmed = text.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars].TrimEnd() + "…";
    }
}
