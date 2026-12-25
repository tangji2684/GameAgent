using System.Globalization;
using System.Text;
using GameAgent.Core.Memory;
using GameAgent.Core.Models;

namespace GameAgent.Core.Planning;

public sealed class PromptBuildRequest
{
    public required AgentSettings Settings { get; init; }
    public required ThinkingDecision Advice { get; init; }
    public required FrameRecord CurrentFrame { get; init; }
    public byte[]? MemorySheetJpeg { get; init; }
    public IReadOnlyList<SampledFrame> SheetSamples { get; init; } = Array.Empty<SampledFrame>();
    public ThoughtJournal Journal { get; init; } = new();
    public IReadOnlyList<UserNote> PendingNotes { get; init; } = Array.Empty<UserNote>();
    public string? LastError { get; init; }
    public long NowMs { get; init; }
}

public sealed record BuiltPrompt(
    IReadOnlyList<ChatMessage> Messages,
    ContextUsage Usage,
    bool SheetIncluded,
    string SystemPrompt,
    string UserText,
    int EstimatedInputTokens);

/// <summary>
/// 组装发送给 VLM 的提示词：
/// - 系统提示词定义角色、观察方式、动作协议与当前模式；
/// - 用户消息包含会话状态、游戏任务、用户补充指令、关键记忆、最近思考、数分钟前的思考摘录、
///   最近动作、画面说明与两张图（当前 720p 帧 + 24 秒记忆拼图，后者仅动态思考模式附带）。
/// 记忆内容的长度按上下文预算自动裁剪，超长时优先保留补充指令、关键记忆与最近思考。
/// </summary>
public static class PromptBuilder
{

    public static BuiltPrompt Build(PromptBuildRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = request.Settings.Clone().Normalize();
        var mode = request.Advice.Mode;
        var advice = request.Advice;
        var window = settings.ContextLengthK * 1024;

        var systemText = BuildSystemPrompt(mode, advice);
        var systemTokens = TokenEstimator.EstimateText(systemText);

        var maxPromptTokens = Math.Clamp(window / 10, 380, 2400);
        var gamePrompt = TokenEstimator.TruncateToTokens(settings.GamePrompt, maxPromptTokens);
        var promptTokens = TokenEstimator.EstimateText(gamePrompt);

        var includeSheet = mode == AgentMode.Adaptive
                           && request.MemorySheetJpeg is { Length: > 0 }
                           && request.SheetSamples.Count > 0;
        var preparedNotes = PrepareNotes(request.PendingNotes);
        var userImageCount = preparedNotes.Sum(n => n.Images.Count);
        var visionTokens = TokenEstimator.CurrentImageTokens
                           + (includeSheet ? TokenEstimator.MemorySheetTokens : 0)
                           + userImageCount * TokenEstimator.CurrentImageTokens;

        // 用户补充指令与上一轮错误信息属于“固定开销”，不参与记忆预算竞争。
        // 图 1 固定为当前画面；图 2 为记忆拼图（若附带）；用户附图依次排在后面。
        var notesBlock = BuildNotesBlock(preparedNotes, 2 + (includeSheet ? 1 : 0));
        var notesTokens = TokenEstimator.EstimateText(notesBlock);

        var errorBlock = string.Empty;
        var errorTokens = 0;
        if (!string.IsNullOrWhiteSpace(request.LastError))
        {
            errorBlock = $"【上一轮输出无效】{TokenEstimator.TruncateToTokens(request.LastError, 150)}。请修正该问题，只输出一个合法 JSON 对象。\n\n";
            errorTokens = TokenEstimator.EstimateText(errorBlock);
        }

        var availableForMemory = window - advice.MaxTokens - 360 - systemTokens - promptTokens
                                 - visionTokens - notesTokens - errorTokens - 40;
        if (availableForMemory < 500 && includeSheet)
        {
            // 上下文非常紧张时，先舍弃记忆拼图，保证当前画面、任务、用户附图与最近思考仍然可用。
            includeSheet = false;
            visionTokens -= TokenEstimator.MemorySheetTokens;
            var previousNotesTokens = notesTokens;
            notesBlock = BuildNotesBlock(preparedNotes, 2);
            notesTokens = TokenEstimator.EstimateText(notesBlock);
            availableForMemory += TokenEstimator.MemorySheetTokens + previousNotesTokens - notesTokens;
        }
        if (availableForMemory < 0) availableForMemory = 0;

        var remaining = availableForMemory;
        var historyEnabled = mode == AgentMode.Adaptive;
        var selection = historyEnabled
            ? request.Journal.SelectMemories(request.NowMs, maxRecent: 2, maxOld: 3)
            : new PromptMemorySelection(Array.Empty<ThoughtRecord>(), Array.Empty<ThoughtRecord>());

        // 1) 关键记忆：5 分钟内最近一次 memory 锚点（仅动态思考模式）。
        var anchorSection = string.Empty;
        var anchorRecord = historyEnabled ? request.Journal.LatestMemoryAnchor(request.NowMs) : null;
        if (anchorRecord != null && !string.IsNullOrWhiteSpace(anchorRecord.Memory) && remaining >= 70)
        {
            var anchorText = TokenEstimator.TruncateToTokens(anchorRecord.Memory, Math.Min(170, remaining - 28));
            var candidate = $"【关键记忆（你此前写下的长期要点）】\n[第 {anchorRecord.Turn} 轮 · {AgeLabel(request.NowMs - anchorRecord.TimeMs)}] {anchorText}\n\n";
            var estimate = TokenEstimator.EstimateText(candidate);
            if (estimate <= remaining + 10)
            {
                anchorSection = candidate;
                remaining = Math.Max(0, remaining - estimate);
            }
        }

        // 2) 最近思考（逐条按预算裁剪）。
        var recentBlocks = new List<string>();
        foreach (var record in selection.Recent)
        {
            if (remaining < 95) break;
            var thinkBudget = Math.Min(200, Math.Max(30, remaining - 68));
            var block = FormatThoughtBlock(record, request.NowMs, thinkBudget, actionBudget: 46, compact: false);
            var estimate = TokenEstimator.EstimateText(block) + 1;
            if (estimate > remaining)
            {
                thinkBudget = Math.Max(20, thinkBudget - (estimate - remaining) - 10);
                block = FormatThoughtBlock(record, request.NowMs, thinkBudget, actionBudget: 32, compact: false);
                estimate = TokenEstimator.EstimateText(block) + 1;
            }
            if (estimate > remaining) continue;
            recentBlocks.Add(block);
            remaining -= estimate;
        }
        var recentSection = recentBlocks.Count > 0 ? "【最近思考】\n" + string.Join("\n", recentBlocks) + "\n\n" : string.Empty;

        // 3) 最近执行/规划的动作摘要。
        var actionsSection = string.Empty;
        if (selection.Recent.Count > 0 && remaining >= 45)
        {
            var ab = new StringBuilder("【最近动作】\n");
            foreach (var record in selection.Recent.TakeLast(2))
            {
                ab.Append("- 第 ").Append(record.Turn).Append(" 轮（")
                  .Append(AgeLabel(request.NowMs - record.TimeMs)).Append("）：")
                  .Append(TokenEstimator.TruncateToTokens(record.ActionsSummary, 54)).Append('\n');
            }
            ab.Append('\n');
            var candidate = ab.ToString();
            var estimate = TokenEstimator.EstimateText(candidate);
            if (estimate <= remaining + 8)
            {
                actionsSection = candidate;
                remaining = Math.Max(0, remaining - estimate);
            }
        }

        // 4) 数分钟前的思考摘录：在 30 秒–5 分钟窗口里均匀抽取，最多 3 条。
        var oldBlocks = new List<string>();
        foreach (var record in selection.Old)
        {
            if (remaining < 55) break;
            var thinkBudget = Math.Min(120, Math.Max(24, remaining - 48));
            var block = FormatThoughtBlock(record, request.NowMs, thinkBudget, actionBudget: 26, compact: true);
            var estimate = TokenEstimator.EstimateText(block) + 1;
            if (estimate > remaining)
            {
                thinkBudget = Math.Max(16, thinkBudget - (estimate - remaining) - 8);
                block = FormatThoughtBlock(record, request.NowMs, thinkBudget, actionBudget: 0, compact: true);
                estimate = TokenEstimator.EstimateText(block) + 1;
            }
            if (estimate > remaining) continue;
            oldBlocks.Add(block);
            remaining -= estimate;
        }
        var oldSection = oldBlocks.Count > 0
            ? "【数分钟前的思考摘录】（来自 30 秒–5 分钟前，用于保持长期目标，不要逐字重复）\n" + string.Join("\n", oldBlocks) + "\n\n"
            : string.Empty;

        var memoryTokens = TokenEstimator.EstimateText(anchorSection)
                           + TokenEstimator.EstimateText(recentSection)
                           + TokenEstimator.EstimateText(actionsSection)
                           + TokenEstimator.EstimateText(oldSection);

        // 5) 组装用户消息正文。
        var ub = new StringBuilder();
        ub.Append("【会话状态】会话时间 ").Append(FormatDuration(request.NowMs))
          .Append(" · 第 ").Append(advice.Turn).Append(" 轮 · 模式：")
          .Append(mode.ToDisplayName()).Append("（").Append(mode.ToEnglishName()).Append("）\n");

        var imageLegend = new StringBuilder("【图像】图 1 = 当前画面");
        var nextImageNumber = 2;
        if (includeSheet) imageLegend.Append("；图 ").Append(nextImageNumber++).Append(" = 过去 24 秒记忆拼图");
        if (userImageCount > 0)
        {
            imageLegend.Append("；图 ").Append(nextImageNumber);
            if (userImageCount > 1) imageLegend.Append("–图 ").Append(nextImageNumber + userImageCount - 1);
            imageLegend.Append(" = 用户随补充指令上传的图片");
        }
        imageLegend.Append('。');
        if (!includeSheet && mode == AgentMode.Instant)
            imageLegend.Append("瞬时动作模式不附带记忆拼图和历史思考。");
        else if (!includeSheet)
            imageLegend.Append("暂时没有更早的历史画面。");
        ub.Append(imageLegend).Append("\n\n");

        ub.Append("【游戏任务（用户设定，最高优先级）】\n").Append(gamePrompt).Append("\n\n");
        if (notesBlock.Length > 0) ub.Append(notesBlock);
        if (anchorSection.Length > 0) ub.Append(anchorSection);
        if (recentSection.Length > 0) ub.Append(recentSection);
        if (oldSection.Length > 0) ub.Append(oldSection);
        if (actionsSection.Length > 0) ub.Append(actionsSection);
        if (errorBlock.Length > 0) ub.Append(errorBlock);

        ub.Append("【图像说明与限制】\n");
        ub.Append("- 图 1：当前画面，由游戏窗口客户区保持比例缩放并补边到 1280×720；HUD、准星、小地图都在其中。\n");
        if (userImageCount > 0)
            ub.Append("- 用户附图用于说明用户所指的位置、界面或目标，优先级高于对当前画面的推测；具体动作仍以图 1 的实时画面为准。\n");
        if (includeSheet)
        {
            var labels = BuildSlotLabels(request.SheetSamples);
            ub.Append("- 图 2：过去 24 秒记忆拼图（2×3 网格，从左到右、从上到下）。各格时间偏移：")
              .Append(labels).Append("；每格左下角也标有偏移，空白格表示当时还没有画面。旧画面只用于判断运动趋势与之前发生过什么，当前动作必须以图 1 为准。\n");
        }
        else if (mode == AgentMode.Instant)
        {
            ub.Append("- 本轮没有历史画面与历史思考，只根据当前画面做最短路径的即时反应。\n");
        }
        else
        {
            ub.Append("- 本轮没有记忆拼图，只根据当前画面、关键记忆与最近思考行动。\n");
        }

        ub.Append("- 本轮限制：计划总时长 ≤ ").Append(advice.PlanMaxMs).Append("ms；最多 ")
          .Append(advice.Limits.MaxSteps).Append(" 个动作。\n");
        if (mode == AgentMode.Adaptive)
        {
            ub.Append("- 本轮思考档位：").Append(advice.Tier.ToDisplayName())
              .Append("（思考预算约 ").Append(advice.ThinkingBudgetTokens).Append(" tokens；")
              .Append(advice.Reason).Append("）。\n");
            ub.Append("- 请在预算内先想清楚再规划：推荐总时长 1000–2000ms、3–10 个动作，让动作能被下一轮自然接续。\n");
        }
        else
        {
            ub.Append("- 瞬时动作：think 必须为空字符串；直接给 1–4 个即时动作，推荐总时长 200–450ms，优先保证反应速度。\n");
        }
        ub.Append("\n现在只输出本轮 JSON。");
        var userText = ub.ToString();

        // 6) 附带图像（顺序：当前帧，若有则记忆拼图，最后是用户随补充指令上传的图片；Providers 层会把图片放在文本前）。
        var images = new List<string>(2 + userImageCount)
        {
            "data:image/jpeg;base64," + Convert.ToBase64String(request.CurrentFrame.Jpeg)
        };
        if (includeSheet) images.Add("data:image/jpeg;base64," + Convert.ToBase64String(request.MemorySheetJpeg!));
        foreach (var note in preparedNotes) images.AddRange(note.Images);

        var userEstimate = TokenEstimator.EstimateText(userText);
        var framing = 24;
        var used = systemTokens + userEstimate + visionTokens + framing;
        var usage = new ContextUsage(
            UsedTokens: used,
            ContextWindowTokens: window,
            HasData: true,
            SystemTokens: systemTokens,
            PromptTokens: promptTokens,
            VisionTokens: visionTokens,
            MemoryTokens: memoryTokens,
            OutputReserveTokens: advice.MaxTokens,
            IsEstimated: true);

        var messages = new List<ChatMessage>
        {
            ChatMessage.System(systemText),
            ChatMessage.User(userText, images)
        };

        return new BuiltPrompt(messages, usage, includeSheet, systemText, userText, used);
    }

    private sealed record PreparedNote(string Text, IReadOnlyList<string> Images);

    private static List<PreparedNote> PrepareNotes(IReadOnlyList<UserNote>? notes)
    {
        var result = new List<PreparedNote>();
        if (notes == null) return result;
        foreach (var note in notes.Where(n => n != null && !n.IsEmpty).TakeLast(3))
        {
            var text = TokenEstimator.TruncateToTokens((note.Text ?? string.Empty).Trim(), 380);
            var images = note.ImageDataUrls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
            result.Add(new PreparedNote(text, images));
        }
        return result;
    }

    private static string BuildNotesBlock(IReadOnlyList<PreparedNote> notes, int firstUserImageNumber)
    {
        if (notes.Count == 0) return string.Empty;
        var nb = new StringBuilder();
        nb.Append("【用户补充指令（最高优先级，本轮必须立即体现）】\n");
        var imageNumber = firstUserImageNumber;
        for (var i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            nb.Append(i + 1).Append(". ");
            if (note.Text.Length > 0) nb.Append(note.Text);
            else nb.Append("（用户只发送了图片，请结合附图理解其意图）");
            if (note.Images.Count > 0)
            {
                nb.Append("（附图：");
                for (var k = 0; k < note.Images.Count; k++)
                {
                    if (k > 0) nb.Append('、');
                    nb.Append("图 ").Append(imageNumber++);
                }
                nb.Append('）');
            }
            nb.Append('\n');
        }
        nb.Append('\n');
        return nb.ToString();
    }

    /// <summary>按当前模式与思考档位生成系统提示词。</summary>
    public static string BuildSystemPrompt(AgentMode mode, ThinkingDecision advice)
    {
        var sb = new StringBuilder();
        sb.Append("""
你是 GameAgent，一个直接看着屏幕、用键盘鼠标游玩游戏的通用智能体。你无法调用外部工具，只能通过每轮输出一个 JSON 动作计划来影响游戏。

【任务优先级】
1. 「游戏任务」与「用户补充指令」具有最高优先级；补充指令代表用户刚刚的纠偏，本轮必须立即体现。
2. 若任务描述不完整，就按正常游玩直觉行动：先保证角色生存，再推进画面中最明确的目标（任务标记、敌人、出口、可交互物、赛道等）。

【观察方式】
- 图 1 是当前游戏窗口的实时画面：原始 16:9 客户区画面保持比例缩放并补边到 1280×720。HUD、准星、小地图、字幕都在图 1 里，决策前先读它们。
- 所有坐标与方向都以图 1 为准：向右移动鼠标（dx>0）通常向右转视角，向上移动鼠标（dy<0）通常向上看；具体灵敏度要靠动作反馈体会。
- 动态思考模式下，图 2 是过去 24 秒的记忆拼图（2×3 网格），每格标有时间偏移。它只用于判断运动趋势、敌人去向和自己刚才在做什么；当前决策必须以图 1 为准。
- 瞬态画面（爆炸、受击红屏、过场）不要过度解读；以稳定可见的地标、HUD 和角色位置为准。

【动作协议】每次只输出一个 JSON 对象，不要 Markdown 代码块，不要输出 JSON 以外的任何文字。
{"think":"思考过程","memory":"给几分钟后的自己留下的关键记忆","confidence":0.8,"actions":[...]}

actions 是按顺序执行的原子动作数组，可用 op 如下（时长单位毫秒）：
- {"op":"key_down","key":"W"}：按下并保持。
- {"op":"key_up","key":"W"}：松开。
- {"op":"tap","key":"Space","hold_ms":60}：按下 hold_ms 后松开，适合快速点按/闪避/交互。
- {"op":"move","dx":120,"dy":-30,"duration_ms":160}：相对移动鼠标，dx 右为正、dy 下为正；执行器会按输出频率平滑拆分。
- {"op":"click","button":"left","hold_ms":50}：按下再松开鼠标键，button 可用 left/right/middle。
- {"op":"scroll","dy":-120}：滚轮，负值向下/向后。
- {"op":"wait","ms":120}：等待，让游戏动画、移动或冷却完成。
- {"op":"release_all"}：立即释放所有按下的键和鼠标键。
可用键名：W A S D Q E R F G H Z X C V B N M T Y U I O P J K L、0–9、Space、Enter、Esc、Tab、Shift、Ctrl、Alt、Up、Down、Left、Right、Home、End、PageUp、PageDown、Insert、Delete、F1–F12。键名不区分大小写，推荐使用大写字母。

【动作规则】
- 动作严格按顺序执行：前一个动作完成后才开始下一个。key_down 会保持到 key_up、release_all 或本计划结束。
- 每个计划执行完毕后，所有仍按下的键和鼠标键都会被自动释放。因此跨计划持续移动（如一直按住 W）时，要在新计划开头重新 key_down。
- key_down 后必须安排有实际时长的动作（wait 或 move）再 key_up；快速点按请直接用 tap。
- 一个计划内不要按太多不同按键；不要用 release_all 代替必要的 key_up 编排，除非确实要全部松开。
- 鼠标移动是相对位移：dx/dy 绝对值单步不超过 1600（瞬时动作模式不超过 1200）。小幅瞄准用 20–200，大角度转身可用 300–1200；配合 duration_ms 控制快慢。
- 不确定操作是否生效时，先输出短动作并等待一小段 observe/反馈，再决定下一步；如果连续两次尝试没有效果，必须换一种做法。
- 每轮都要给出可继续的动作；即使需要观察，也尽量用短动作保持节奏。

【memory 与 confidence】
- memory 写给几分钟后的自己看：位置/场景、当前目标及进展、生命/弹药/资源、正在执行的长动作、失败过的做法。30–80 字（最多 100 字），具体、可执行。没有新信息时写“无变化”。
- confidence 是你对当前判断的把握（0–1）。低于 0.6 时请降低动作幅度，优先观察与试探。
""");

        if (mode == AgentMode.Adaptive)
        {
            sb.Append("\n【当前模式：动态思考 Adaptive Thinking】\n");
            sb.Append("- 先在 think 中完成必要分析，再给出动作：先读 HUD/角色状态，再判断威胁与机会，最后规划连续动作。\n");
            sb.Append("- think 保持简洁可执行（通常 2–5 句、不超过 100 字）：只写对动作有影响的判断，不要复述整张图，也不要把整段推理都写进 think。\n");
            sb.Append("- 本轮思考档位：").Append(advice.Tier.ToDisplayName())
              .Append("，预算约 ").Append(advice.ThinkingBudgetTokens).Append(" tokens（")
              .Append(advice.Reason).Append("）。\n");
            sb.Append("- 本轮动作计划上限 ").Append(advice.PlanMaxMs).Append("ms；建议规划 1000–2000ms 的连贯动作，让模型下一次响应到达前角色仍有事可做。\n");
            sb.Append("- 输出上限有限：先保证 actions 数组完整闭合，再考虑展开细节；宁可缩短 think，也不要在 actions 中途耗尽输出预算。\n");
        }
        else
        {
            sb.Append("\n【当前模式：瞬时动作 Instant】\n");
            sb.Append("- 禁止长链推理。think 必须是空字符串 \"\"，不要在 content 或独立思考字段中写任何分析。\n");
            sb.Append("- 直接输出 1–4 个即时动作，本轮动作计划上限 ").Append(advice.PlanMaxMs)
              .Append("ms，推荐 200–450ms：只做当前最紧迫的事（移动、转向、闪避、攻击、交互）。\n");
            sb.Append("- 不提供历史画面与历史思考；memory 可以留空或只写极短要点（如“敌在右”）。\n");
        }

        sb.Append("\n【输出前自检】\n");
        sb.Append("1) 只有一个 JSON 对象，双引号合法，无注释、无代码块标记；2) actions 中每个 op 与参数都合法；3) 所有时长之和不超过本轮上限；4) key_down 都有对应的 key_up 或依靠计划结束自动释放；5) think 与 memory 合计不超过约 200 字，JSON 必须完整闭合。\n");
        sb.Append("现在等待用户消息中的画面与状态，只返回 JSON。");
        return sb.ToString();
    }

    private static string FormatThoughtBlock(ThoughtRecord record, long nowMs, int thinkBudget, int actionBudget, bool compact)
    {
        var tier = record.Tier == ThinkingTier.Off ? "瞬时" : record.Tier.ToDisplayName();
        var header = $"[第 {record.Turn} 轮 · {AgeLabel(nowMs - record.TimeMs)} · {tier} · 置信度 {record.Confidence:F2}]";
        var think = TokenEstimator.TruncateToTokens(record.Think, Math.Max(10, thinkBudget));
        var sb = new StringBuilder();
        sb.Append(header).Append('\n');
        sb.Append("思考：").Append(string.IsNullOrWhiteSpace(think) ? "（无）" : think).Append('\n');
        if (actionBudget > 0 && !string.IsNullOrWhiteSpace(record.ActionsSummary))
            sb.Append("动作：").Append(TokenEstimator.TruncateToTokens(record.ActionsSummary, actionBudget)).Append('\n');
        return sb.ToString().TrimEnd();
    }

    private static string BuildSlotLabels(IReadOnlyList<SampledFrame> samples)
    {
        var labels = new List<string>(6);
        for (var i = 0; i < 6; i++)
        {
            labels.Add(i < samples.Count ? FormatOffset(samples[i].OffsetMs) : "空白");
        }
        return string.Join("、", labels);
    }

    public static string FormatOffset(long offsetMs)
    {
        if (offsetMs == 0) return "0s";
        var seconds = offsetMs / 1000.0;
        var abs = Math.Abs(seconds);
        var text = Math.Abs(abs - Math.Round(abs)) < 0.05
            ? abs.ToString("0", CultureInfo.InvariantCulture)
            : abs.ToString("0.0", CultureInfo.InvariantCulture);
        return (seconds < 0 ? "-" : "+") + text + "s";
    }

    public static string FormatDuration(long ms)
    {
        if (ms < 0) ms = 0;
        var totalSeconds = ms / 1000;
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        var tenths = (ms % 1000) / 100;
        return $"{minutes:00}:{seconds:00}.{tenths}";
    }

    public static string AgeLabel(long ageMs)
    {
        if (ageMs < 900) return "刚刚";
        var seconds = ageMs / 1000.0;
        if (seconds < 60) return $"{seconds:0.#} 秒前";
        var minutes = (int)(seconds / 60);
        var rest = (int)(seconds % 60);
        return rest == 0 ? $"{minutes} 分钟前" : $"{minutes} 分 {rest} 秒前";
    }
}
