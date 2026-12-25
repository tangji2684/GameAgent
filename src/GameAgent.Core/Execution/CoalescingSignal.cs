namespace GameAgent.Core.Execution;

/// <summary>
/// 容量为 1 的合并唤醒信号：多次 Signal 在未被消费时合并成一次，避免生产快于消费时无限堆积。
/// </summary>
public sealed class CoalescingSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);
    private volatile bool _disposed;

    public void Signal()
    {
        if (_disposed) return;
        try
        {
            _semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已有一个未消费的信号，直接合并。
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _disposed = true;
        _semaphore.Dispose();
    }
}
