using GameAgent.Core.Memory;
using GameAgent.Core.Models;
using GameAgent.Core.Planning;
using GameAgent.Core.Settings;
using Xunit;

namespace GameAgent.Core.Tests;

public class FrameRingBufferTests
{
    private static FrameRecord Frame(long seq, long ts) => new(seq, ts, new byte[] { (byte)(seq % 256), 1, 2, 3 });

    [Fact]
    public void Add_EvictsFramesOlderThan24Seconds()
    {
        var buffer = new FrameRingBuffer();
        for (var i = 0; i <= 30; i++) buffer.Add(Frame(i, i * 1000));
        // 最新 30000ms，窗口 24000ms => 保留 6000..30000，共 25 帧
        Assert.Equal(25, buffer.Count);
        var all = buffer.Snapshot();
        Assert.Equal(6000, all[0].TimestampMs);
        Assert.Equal(30000, all[^1].TimestampMs);
    }

    [Fact]
    public void Add_RespectsCapacity()
    {
        var buffer = new FrameRingBuffer(windowMs: 60_000, capacity: 10);
        for (var i = 0; i < 25; i++) buffer.Add(Frame(i, i * 100));
        Assert.Equal(10, buffer.Count);
        Assert.Equal(15, buffer.Snapshot()[0].Sequence);
        Assert.Equal(24, buffer.Latest!.Sequence);
    }

    [Fact]
    public void SampleRecent_PicksSixFramesAt20SecondResolution()
    {
        var buffer = new FrameRingBuffer();
        // 5 Hz，t=0..30s，最新 t=30s
        for (var i = 0; i <= 150; i++) buffer.Add(Frame(i, i * 200));

        var snapshot = buffer.CaptureSnapshot(6, 24_000);
        Assert.NotNull(snapshot.Latest);
        Assert.Equal(30_000, snapshot.Latest!.TimestampMs);
        Assert.Equal(6, snapshot.Samples.Count);
        var offsets = snapshot.Samples.Select(s => s.OffsetMs / 1000).ToArray();
        Assert.Equal(new long[] { -24, -20, -16, -12, -8, -4 }, offsets);
        Assert.DoesNotContain(snapshot.Samples, s => s.Frame.Sequence == snapshot.Latest.Sequence);
        // 时间正序
        Assert.True(snapshot.Samples.Zip(snapshot.Samples.Skip(1)).All(p => p.First.Frame.TimestampMs < p.Second.Frame.TimestampMs));
    }

    [Fact]
    public void SampleRecent_HandlesShortHistory()
    {
        var buffer = new FrameRingBuffer();
        buffer.Add(Frame(1, 1000));
        buffer.Add(Frame(2, 1200));
        buffer.Add(Frame(3, 1400));

        var snapshot = buffer.CaptureSnapshot(6);
        Assert.Equal(3, snapshot.Latest!.Sequence);
        // 有更早帧时排除最新帧，只从旧帧里取不重复样本
        Assert.Equal(2, snapshot.Samples.Count);
        Assert.DoesNotContain(snapshot.Samples, s => s.Frame.Sequence == 3);
    }

    [Fact]
    public void Clear_EmptiesBuffer()
    {
        var buffer = new FrameRingBuffer();
        buffer.Add(Frame(1, 1000));
        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        Assert.Null(buffer.Latest);
        Assert.Empty(buffer.SampleRecent());
    }
}

public class ThoughtJournalTests
{
    private static ThoughtRecord Rec(int turn, long timeMs, string think, string memory = "", double conf = 0.85, bool ok = true) =>
        new(timeMs, turn, AgentMode.Adaptive, ThinkingTier.Medium, think, memory, conf, "W 按下 → 等待 500ms → W 松开", ok, ok ? null : "bad", 300, null, 384);

    [Fact]
    public void Add_IgnoresFailedParses_AndKeepsParsedThoughts()
    {
        var journal = new ThoughtJournal();
        journal.Add(Rec(1, 1000, "failed", ok: false), 1000);
        journal.Add(Rec(2, 2000, "ok"), 2000);
        Assert.Equal(1, journal.Count);
        Assert.Equal("ok", journal.Snapshot()[0].Think);
    }

    [Fact]
    public void SelectMemories_ReturnsRecentAndOldWithinWindow()
    {
        var journal = new ThoughtJournal(oldMinAgeMs: 30_000, oldMaxAgeMs: 300_000, retentionMs: 600_000, maxEntries: 400);
        var now = 400_000;
        // 第 1 条太老（>5 分钟），第 2..6 条在 30 秒–5 分钟之间，第 7、8 条是最近
        journal.Add(Rec(1, 40_000, "太老"), now);
        for (var i = 2; i <= 6; i++) journal.Add(Rec(i, 40_000 + (i - 1) * 50_000, $"old-{i}"), now);
        journal.Add(Rec(7, 380_000, "recent-7"), now);
        journal.Add(Rec(8, 395_000, "recent-8"), now);

        var sel = journal.SelectMemories(now, maxRecent: 2, maxOld: 3);
        Assert.Equal(new[] { "recent-7", "recent-8" }, sel.Recent.Select(r => r.Think).ToArray());
        Assert.Equal(3, sel.Old.Count);
        Assert.All(sel.Old, r => Assert.StartsWith("old-", r.Think));
        Assert.Equal(sel.Old.OrderBy(r => r.TimeMs).Select(r => r.Turn), sel.Old.Select(r => r.Turn));
        Assert.DoesNotContain(sel.Old, r => r.Think == "太老");
    }

    [Fact]
    public void LatestMemoryAnchor_FindsMostRecentMemoryWithinFiveMinutes()
    {
        var journal = new ThoughtJournal(oldMaxAgeMs: 300_000, retentionMs: 900_000);
        journal.Add(Rec(1, 10_000, "t1", memory: "旧记忆"), 10_000);
        journal.Add(Rec(2, 100_000, "t2", memory: "新记忆"), 100_000);
        journal.Add(Rec(3, 110_000, "t3", memory: ""), 110_000);

        var anchor = journal.LatestMemoryAnchor(120_000);
        Assert.NotNull(anchor);
        Assert.Equal(2, anchor!.Turn);
        Assert.Null(journal.LatestMemoryAnchor(500_000));
    }

    [Fact]
    public void Recent_WorksWithEmptyJournal()
    {
        var journal = new ThoughtJournal();
        Assert.Empty(journal.Recent(1000));
        Assert.Empty(journal.SelectMemories(1000).Recent);
        Assert.Null(journal.LatestMemoryAnchor(1000));
    }
}
