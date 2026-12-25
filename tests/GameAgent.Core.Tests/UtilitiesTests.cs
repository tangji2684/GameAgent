using GameAgent.Core.Execution;
using Xunit;

namespace GameAgent.Core.Tests;

public class SessionClockTests
{
    [Fact]
    public async Task Pause_FreezesLogicalTime_ResumeContinues()
    {
        var clock = new SessionClock(startRunning: true);
        await Task.Delay(60);
        var before = clock.NowMs;
        Assert.True(before >= 40);

        clock.Pause();
        var atPause = clock.NowMs;
        await Task.Delay(80);
        var afterPause = clock.NowMs;
        Assert.Equal(atPause, afterPause);

        clock.Resume();
        await Task.Delay(60);
        var afterResume = clock.NowMs;
        // 暂停的 80ms 没有计入；恢复后的时间继续增长
        Assert.InRange(afterResume, before + 30, before + 260);
        Assert.True(afterResume > afterPause);
    }

    [Fact]
    public async Task CoalescingSignal_MergesMultipleSignals_AndStaysUsable()
    {
        using var signal = new CoalescingSignal();
        signal.Signal();
        signal.Signal();
        signal.Signal();

        using var cts = new CancellationTokenSource(1000);
        await signal.WaitAsync(cts.Token); // 第一次立即返回
        // 已被合并成一次：第二次等待必须等到新的 Signal
        var second = signal.WaitAsync(cts.Token);
        await Task.Delay(40);
        Assert.False(second.IsCompleted);
        signal.Signal();
        await second;
    }
}
