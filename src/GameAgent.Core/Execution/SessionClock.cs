using System.Diagnostics;

namespace GameAgent.Core.Execution;

/// <summary>
/// 会话逻辑时钟：暂停期间不前进，因此短暂暂停不会让“最近 24 秒画面”和“几分钟前的思考”过期。
/// </summary>
public sealed class SessionClock
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private long _accumulatedMs;
    private long _runningSinceMs;
    private bool _running;

    public SessionClock(bool startRunning = true)
    {
        _running = startRunning;
        _runningSinceMs = 0;
    }

    public bool IsRunning => _running;

    public long NowMs => _running
        ? _accumulatedMs + (_stopwatch.ElapsedMilliseconds - _runningSinceMs)
        : _accumulatedMs;

    public void Pause()
    {
        if (!_running) return;
        _accumulatedMs += _stopwatch.ElapsedMilliseconds - _runningSinceMs;
        _running = false;
    }

    public void Resume()
    {
        if (_running) return;
        _runningSinceMs = _stopwatch.ElapsedMilliseconds;
        _running = true;
    }

    public void Reset()
    {
        _accumulatedMs = 0;
        _runningSinceMs = _stopwatch.ElapsedMilliseconds;
    }
}
