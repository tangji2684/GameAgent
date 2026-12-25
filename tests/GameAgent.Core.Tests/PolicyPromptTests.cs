using GameAgent.Core.Memory;
using GameAgent.Core.Models;
using GameAgent.Core.Planning;
using Xunit;

namespace GameAgent.Core.Tests;

public class ThinkingBudgetPolicyTests
{
    [Fact]
    public void Adaptive_FirstTurn_UsesHighBudget()
    {
        var policy = new ThinkingBudgetPolicy();
        var d = policy.BeginTurn(0, AgentMode.Adaptive, latencyEwmaMs: 0);
        Assert.Equal(1, d.Turn);
        Assert.Equal(ThinkingTier.High, d.Tier);
        Assert.Equal(ThinkingBudgetPolicy.HighBudget, d.ThinkingBudgetTokens);
        Assert.Equal(ThinkingBudgetPolicy.HighBudget + ThinkingBudgetPolicy.OutputReserveTokens, d.MaxTokens);
        Assert.Equal(2400, d.PlanMaxMs);
        Assert.Contains("首次", d.Reason);
        Assert.Equal(120, d.RecommendedLookaheadMs);
    }

    [Fact]
    public void Adaptive_StableConfidence_StepsDownToMinimal_ThenPeriodicReview()
    {
        var policy = new ThinkingBudgetPolicy();
        var t = 0L;
        var tiers = new List<ThinkingTier>();
        var confidences = new[] { 0.9, 0.85, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8 };
        for (var i = 0; i < confidences.Length; i++)
        {
            var d = policy.BeginTurn(t, AgentMode.Adaptive, latencyEwmaMs: 500);
            tiers.Add(d.Tier);
            policy.RecordSuccess(confidences[i]);
            t += 2000;
        }

        Assert.Equal(new[]
        {
            ThinkingTier.High,    // turn 1 首次
            ThinkingTier.Medium,  // stable=1
            ThinkingTier.Medium,  // stable=2
            ThinkingTier.Low,     // stable=3
            ThinkingTier.Low,     // stable=4
            ThinkingTier.Low,     // stable=5
            ThinkingTier.Minimal, // stable=6
            ThinkingTier.Minimal, // stable=7
        }, tiers);

        // 再推进到 25 秒之后触发周期性深度复核
        t = ThinkingBudgetPolicy.PeriodicReviewIntervalMs + 1000;
        var review = policy.BeginTurn(t, AgentMode.Adaptive, latencyEwmaMs: 500);
        Assert.Equal(ThinkingTier.High, review.Tier);
        Assert.Contains("周期性", review.Reason);
        // 复核后稳定度清零，下一轮回到 Medium
        policy.RecordSuccess(0.9);
        var after = policy.BeginTurn(t + 1000, AgentMode.Adaptive, latencyEwmaMs: 500);
        Assert.Equal(ThinkingTier.Medium, after.Tier);
    }

    [Fact]
    public void LowConfidence_EscalatesToHigh()
    {
        var policy = new ThinkingBudgetPolicy();
        var first = policy.BeginTurn(0, AgentMode.Adaptive, 300);
        Assert.Equal(ThinkingTier.High, first.Tier);
        policy.RecordSuccess(0.5);
        var second = policy.BeginTurn(1000, AgentMode.Adaptive, 300);
        Assert.Equal(ThinkingTier.High, second.Tier);
        Assert.Contains("置信度", second.Reason);
    }

    [Fact]
    public void ParseFailure_EscalatesToHigh_AndResetsStableCount()
    {
        var policy = new ThinkingBudgetPolicy();
        policy.BeginTurn(0, AgentMode.Adaptive, 300);
        policy.RecordSuccess(0.9);
        policy.RecordSuccess(0.9);
        policy.RecordSuccess(0.9);
        Assert.Equal(3, policy.StableTurns);

        policy.RecordParseFailure();
        var d = policy.BeginTurn(1000, AgentMode.Adaptive, 300);
        Assert.Equal(ThinkingTier.High, d.Tier);
        Assert.Contains("输出无效", d.Reason);
        Assert.Equal(0, policy.StableTurns);
        Assert.Equal(1, policy.ParseFailures);
        // 重试时必须抬高输出上限，避免同一上限再次截断。
        Assert.Equal(
            ThinkingBudgetPolicy.HighBudget + ThinkingBudgetPolicy.OutputReserveTokens + ThinkingBudgetPolicy.RetryBonusStep,
            d.MaxTokens);

        policy.RecordSuccess(0.9);
        Assert.Equal(0, policy.ParseFailures);
    }

    [Fact]
    public void Instant_AlwaysOff_WithShortLookaheadAndSmallCap()
    {
        var policy = new ThinkingBudgetPolicy();
        for (var i = 0; i < 5; i++)
        {
            var d = policy.BeginTurn(i * 100, AgentMode.Instant, latencyEwmaMs: 800);
            Assert.Equal(ThinkingTier.Off, d.Tier);
            Assert.Equal(0, d.ThinkingBudgetTokens);
            Assert.Equal(ThinkingBudgetPolicy.InstantMaxTokens, d.MaxTokens);
            Assert.Equal(420, d.RecommendedLookaheadMs);
            Assert.Equal(520, d.PlanMaxMs);
            policy.RecordSuccess(0.95);
        }
    }

    [Fact]
    public void ModeSwitch_ResetsAdaptiveStability_AndForcesHigh()
    {
        var policy = new ThinkingBudgetPolicy();
        policy.BeginTurn(0, AgentMode.Adaptive, 300);
        for (var i = 0; i < 8; i++) policy.RecordSuccess(0.95);
        Assert.Equal(8, policy.StableTurns);

        policy.BeginTurn(1000, AgentMode.Instant, 200);
        var back = policy.BeginTurn(2000, AgentMode.Adaptive, 300);
        Assert.Equal(ThinkingTier.High, back.Tier);
        Assert.Equal(0, policy.StableTurns);
    }

    [Fact]
    public void Lookahead_GrowsWithLatencyAndIsClamped()
    {
        var policy = new ThinkingBudgetPolicy();
        Assert.Equal(120, policy.BeginTurn(0, AgentMode.Adaptive, 0).RecommendedLookaheadMs);
        Assert.Equal(550, policy.BeginTurn(1000, AgentMode.Adaptive, 500).RecommendedLookaheadMs);
        Assert.Equal(900, policy.BeginTurn(2000, AgentMode.Adaptive, 5000).RecommendedLookaheadMs);
    }
}

public class PromptBuilderTests
{
    private static AgentSettings Settings(AgentMode mode = AgentMode.Adaptive, int contextK = 168) => new AgentSettings()
    {
        Mode = mode,
        ContextLengthK = contextK,
        ObserveHz = 5,
        ActionHz = 30,
        GamePrompt = "击败桥上的守卫，然后进入城堡。",
        BaseUrl = "http://127.0.0.1:11434"
    }.Normalize();

    private static FrameRecord Frame(long ts, byte fill = 7) => new(1, ts, Enumerable.Repeat(fill, 64).ToArray());

    private static (ThoughtJournal journal, long now) JournalWithHistory()
    {
        var journal = new ThoughtJournal(oldMinAgeMs: 30_000, oldMaxAgeMs: 300_000);
        var now = 240_000;
        journal.Add(new ThoughtRecord(20_000, 2, AgentMode.Adaptive, ThinkingTier.Medium, "两分多钟前在城门口观察守卫，发现正门有两个敌人。", "城门正门有两个守卫，不能硬闯。", 0.8, "W 按下 → 等待 500ms → W 松开", true, null, 420, null, 384), now);
        journal.Add(new ThoughtRecord(150_000, 5, AgentMode.Adaptive, ThinkingTier.Low, "绕到左侧城墙缺口，那里没有守卫。", "左侧缺口可以上楼。", 0.85, "鼠标 (+300, -20) · 250ms", true, null, 380, null, 160), now);
        journal.Add(new ThoughtRecord(232_000, 6, AgentMode.Adaptive, ThinkingTier.Medium, "现在在木箱后面，准备冲刺到楼梯。", "木箱后 → 楼梯", 0.9, "S 按下 → 等待 200ms → S 松开", true, null, 350, null, 384), now);
        journal.Add(new ThoughtRecord(238_000, 7, AgentMode.Adaptive, ThinkingTier.Medium, "守卫转身了，抓住机会向右前方冲刺。", "守卫转身，向右前冲刺", 0.88, "W 按下 → 鼠标 (+120, 0) · 160ms", true, null, 360, null, 384), now);
        return (journal, now);
    }

    private static IReadOnlyList<SampledFrame> Samples()
    {
        var list = new List<SampledFrame>();
        long[] offsets = { -24_000, -20_000, -16_000, -12_000, -8_000, -4_000 };
        for (var i = 0; i < offsets.Length; i++)
            list.Add(new SampledFrame(Frame(240_000 + offsets[i], (byte)(i + 1)), offsets[i]));
        return list;
    }

    [Fact]
    public void Adaptive_IncludesCurrentFrame_Sheet_History_AndNotes()
    {
        var (journal, now) = JournalWithHistory();
        var settings = Settings(AgentMode.Adaptive);
        var advice = new ThinkingBudgetPolicy().BeginTurn(now, AgentMode.Adaptive, 400);
        var request = new PromptBuildRequest
        {
            Settings = settings,
            Advice = advice,
            CurrentFrame = Frame(now, 99),
            MemorySheetJpeg = new byte[] { 1, 2, 3, 4 },
            SheetSamples = Samples(),
            Journal = journal,
            PendingNotes = new[] { UserNote.FromText("先别管守卫，优先捡起左边发光的钥匙！") },
            LastError = "actions 第 2 项无效：缺少 key 字段。",
            NowMs = now
        };

        var built = PromptBuilder.Build(request);

        Assert.True(built.SheetIncluded);
        Assert.Equal(2, built.Messages.Count);
        Assert.Equal("system", built.Messages[0].Role);
        Assert.Equal("user", built.Messages[1].Role);
        Assert.Equal(2, built.Messages[1].ImageDataUrls.Count);
        Assert.All(built.Messages[1].ImageDataUrls, u => Assert.StartsWith("data:image/jpeg;base64,", u));

        var text = built.UserText;
        Assert.Contains("击败桥上的守卫，然后进入城堡。", text);
        Assert.Contains("先别管守卫，优先捡起左边发光的钥匙", text);
        Assert.Contains("【关键记忆", text);
        Assert.Contains("守卫转身，向右前冲刺", text);          // 最近思考
        Assert.Contains("【数分钟前的思考摘录】", text);
        Assert.Contains("两分多钟前在城门口", text);            // 约 3.7 分钟前的旧思考
        Assert.Contains("【最近动作】", text);
        Assert.Contains("【上一轮输出无效】", text);
        Assert.Contains("-24s、-20s、-16s、-12s、-8s、-4s", text);
        Assert.Contains("会话时间 04:00.0", text);

        // 系统提示词包含完整协议与动态思考模式说明
        Assert.Contains("\"op\":\"move\"", built.SystemPrompt);
        Assert.Contains("动态思考 Adaptive Thinking", built.SystemPrompt);
        Assert.Contains("深度", built.SystemPrompt);

        // 上下文统计
        Assert.Equal(168 * 1024, built.Usage.ContextWindowTokens);
        Assert.Equal(TokenEstimator.CurrentImageTokens + TokenEstimator.MemorySheetTokens, built.Usage.VisionTokens);
        Assert.True(built.Usage.MemoryTokens > 100);
        Assert.Equal(advice.MaxTokens, built.Usage.OutputReserveTokens);
        Assert.True(built.Usage.UsedTokens > 0);
        Assert.True(built.Usage.UsedTokens < built.Usage.ContextWindowTokens);
        Assert.True(built.Usage.IsEstimated);
        Assert.True(built.Usage.MemoryTokens < 2000);
    }

    [Fact]
    public void Instant_OmitsSheetAndHistory_EvenIfSheetBytesProvided()
    {
        var (journal, now) = JournalWithHistory();
        var settings = Settings(AgentMode.Instant);
        var advice = new ThinkingBudgetPolicy().BeginTurn(now, AgentMode.Instant, 200);
        var built = PromptBuilder.Build(new PromptBuildRequest
        {
            Settings = settings,
            Advice = advice,
            CurrentFrame = Frame(now),
            MemorySheetJpeg = new byte[] { 1, 2, 3 },
            SheetSamples = Samples(),
            Journal = journal,
            NowMs = now
        });

        Assert.False(built.SheetIncluded);
        Assert.Single(built.Messages[1].ImageDataUrls);
        Assert.DoesNotContain("数分钟前", built.UserText);
        Assert.DoesNotContain("最近思考", built.UserText);
        Assert.DoesNotContain("关键记忆", built.UserText);
        Assert.Contains("不附带记忆拼图", built.UserText);
        Assert.Contains("瞬时动作 Instant", built.SystemPrompt);
        Assert.Contains("think 必须是空字符串", built.SystemPrompt);
        Assert.Equal(TokenEstimator.CurrentImageTokens, built.Usage.VisionTokens);
        Assert.Equal(0, built.Usage.MemoryTokens);
        Assert.True(built.Usage.UsedTokens < 4096);
    }

    [Fact]
    public void SmallContextBudget_TrimsPromptAndMemories_ToStayWithinWindow()
    {
        var (journal, now) = JournalWithHistory();
        for (var i = 0; i < 40; i++)
        {
            journal.Add(new ThoughtRecord(100_000 + i * 2000, 100 + i, AgentMode.Adaptive, ThinkingTier.Medium,
                string.Join("，", Enumerable.Repeat("这里是一段很长的思考内容用于测试上下文预算裁剪是否正确", 8)),
                "记忆锚点" + i, 0.9, string.Join(" → ", Enumerable.Repeat("鼠标 (+120, -30) · 160ms", 8)), true, null, 300, null, 384), now);
        }

        var settings = Settings(AgentMode.Adaptive, contextK: 8);
        settings.GamePrompt = string.Join("\n", Enumerable.Repeat("很长的游戏任务描述：先探索地图，再击败敌人，最后到达终点。", 60));
        settings.Normalize();
        var advice = new ThinkingBudgetPolicy().BeginTurn(now, AgentMode.Adaptive, 500);
        var built = PromptBuilder.Build(new PromptBuildRequest
        {
            Settings = settings,
            Advice = advice,
            CurrentFrame = Frame(now),
            MemorySheetJpeg = new byte[] { 1, 2, 3 },
            SheetSamples = Samples(),
            Journal = journal,
            PendingNotes = new[] { UserNote.FromText("优先保命，不要贪刀。") },
            NowMs = now
        });

        var window = 8 * 1024;
        Assert.True(built.Usage.UsedTokens <= window, $"used={built.Usage.UsedTokens}, window={window}");
        Assert.True(built.Usage.UsedTokens + built.Usage.OutputReserveTokens <= window);
        Assert.Contains("优先保命，不要贪刀", built.UserText);
        Assert.Contains("【游戏任务", built.UserText);
        // 长任务描述被截断到预算内
        Assert.True(built.UserText.Length < 7000);
        // 记忆锚点优先于旧思考保留下来
        Assert.Contains("【关键记忆", built.UserText);
    }

    [Fact]
    public void UserNotes_WithImages_AreAppendedWithMatchingLegend()
    {
        var (_, now) = JournalWithHistory();
        var settings = Settings(AgentMode.Adaptive);
        var advice = new ThinkingBudgetPolicy().BeginTurn(now, AgentMode.Adaptive, 400);
        var firstImage = "data:image/jpeg;base64,AAAA";
        var secondImage = "data:image/jpeg;base64,BBBB";
        var built = PromptBuilder.Build(new PromptBuildRequest
        {
            Settings = settings,
            Advice = advice,
            CurrentFrame = Frame(now),
            MemorySheetJpeg = new byte[] { 1, 2, 3 },
            SheetSamples = Samples(),
            PendingNotes = new[]
            {
                UserNote.FromImages("看这个界面里的红色按钮", new[] { firstImage }),
                UserNote.FromImages("  ", new[] { secondImage })
            },
            NowMs = now
        });

        Assert.True(built.SheetIncluded);
        Assert.Equal(4, built.Messages[1].ImageDataUrls.Count);
        Assert.Equal(firstImage, built.Messages[1].ImageDataUrls[2]);
        Assert.Equal(secondImage, built.Messages[1].ImageDataUrls[3]);
        Assert.Contains("图 3–图 4 = 用户随补充指令上传的图片", built.UserText);
        Assert.Contains("看这个界面里的红色按钮（附图：图 3）", built.UserText);
        Assert.Contains("（用户只发送了图片，请结合附图理解其意图）（附图：图 4）", built.UserText);
        Assert.Contains("用户附图用于说明", built.UserText);
        Assert.True(built.Usage.VisionTokens >= TokenEstimator.CurrentImageTokens * 3);
    }

    [Fact]
    public void UserNote_WithoutSheet_NumbersImagesDirectlyAfterCurrentFrame()
    {
        var (_, now) = JournalWithHistory();
        var settings = Settings(AgentMode.Instant);
        var advice = new ThinkingBudgetPolicy().BeginTurn(now, AgentMode.Instant, 0);
        var image = "data:image/jpeg;base64,CCCC";
        var built = PromptBuilder.Build(new PromptBuildRequest
        {
            Settings = settings,
            Advice = advice,
            CurrentFrame = Frame(now),
            PendingNotes = new[] { UserNote.FromImages("看这里", new[] { image }) },
            NowMs = now
        });

        Assert.False(built.SheetIncluded);
        Assert.Equal(2, built.Messages[1].ImageDataUrls.Count);
        Assert.Equal(image, built.Messages[1].ImageDataUrls[1]);
        Assert.Contains("图 2 = 用户随补充指令上传的图片", built.UserText);
        Assert.Contains("（附图：图 2）", built.UserText);
    }

    [Fact]
    public void TokenEstimator_BehavesReasonably()
    {
        Assert.Equal(0, TokenEstimator.EstimateText(""));
        Assert.InRange(TokenEstimator.EstimateText("你好世界"), 3, 5);
        Assert.InRange(TokenEstimator.EstimateText("hello world"), 2, 5);
        var cjk = TokenEstimator.EstimateText(new string('测', 1000));
        var ascii = TokenEstimator.EstimateText(new string('a', 1000));
        Assert.True(cjk > ascii);

        var truncated = TokenEstimator.TruncateToTokens(new string('测', 1000), 100);
        Assert.True(TokenEstimator.EstimateText(truncated) <= 100);
        Assert.EndsWith("…", truncated);
        Assert.Equal("short", TokenEstimator.TruncateToTokens("short", 100));
    }

    [Theory]
    [InlineData(-24_000, "-24s")]
    [InlineData(-19_800, "-19.8s")]
    [InlineData(-4_000, "-4s")]
    [InlineData(0, "0s")]
    public void FormatOffset_FormatsSampleLabels(long offset, string expected) => Assert.Equal(expected, PromptBuilder.FormatOffset(offset));

    [Fact]
    public void FormatDuration_AndAgeLabel()
    {
        Assert.Equal("00:42.3", PromptBuilder.FormatDuration(42_300));
        Assert.Equal("02:05.0", PromptBuilder.FormatDuration(125_000));
        Assert.Equal("刚刚", PromptBuilder.AgeLabel(300));
        Assert.Equal("12.4 秒前", PromptBuilder.AgeLabel(12_400));
        Assert.Equal("2 分 5 秒前", PromptBuilder.AgeLabel(125_000));
        Assert.Equal("3 分钟前", PromptBuilder.AgeLabel(180_000));
    }
}
