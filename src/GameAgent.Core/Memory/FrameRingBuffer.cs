using GameAgent.Core.Models;

namespace GameAgent.Core.Memory;

public sealed record SampledFrame(FrameRecord Frame, long OffsetMs);

public sealed record FrameMemorySnapshot(FrameRecord? Latest, IReadOnlyList<SampledFrame> Samples);

/// <summary>
/// 最近 24 秒画面环形缓冲。按逻辑时间戳淘汰，不限制必须达到某个帧率，
/// 因此 5 Hz 时约 120 帧、10 Hz 时约 240 帧（以 <see cref="Capacity"/> 封顶）。
/// </summary>
public sealed class FrameRingBuffer
{
    private readonly object _gate = new();
    private readonly List<FrameRecord> _frames = new();

    public int WindowMs { get; }
    public int Capacity { get; }
    public int Count { get { lock (_gate) return _frames.Count; } }

    public FrameRecord? Latest
    {
        get { lock (_gate) return _frames.Count == 0 ? null : _frames[^1]; }
    }

    public FrameRingBuffer(int windowMs = 24_000, int capacity = 240)
    {
        if (windowMs <= 0) throw new ArgumentOutOfRangeException(nameof(windowMs));
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        WindowMs = windowMs;
        Capacity = capacity;
    }

    public void Add(FrameRecord frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            _frames.Add(frame);
            var cutoff = frame.TimestampMs - WindowMs;
            var remove = 0;
            while (remove < _frames.Count && _frames[remove].TimestampMs < cutoff) remove++;
            if (remove > 0) _frames.RemoveRange(0, remove);
            while (_frames.Count > Capacity) _frames.RemoveAt(0);
        }
    }

    public void Clear()
    {
        lock (_gate) _frames.Clear();
    }

    public IReadOnlyList<FrameRecord> Snapshot()
    {
        lock (_gate) return _frames.ToArray();
    }

    /// <summary>
    /// 以最新帧的时间为“现在”，在最近 windowMs 内等距抽取最多 maxCount 帧（默认 6 帧：约 -24s、-20s、-16s、-12s、-8s、-4s），
    /// 并排除最新帧自身，避免记忆拼图与当前画面重复。历史不足时返回实际可用的不重复帧。
    /// </summary>
    public IReadOnlyList<SampledFrame> SampleRecent(int maxCount = 6, int? windowMs = null)
    {
        if (maxCount <= 0) return Array.Empty<SampledFrame>();
        lock (_gate)
        {
            if (_frames.Count == 0) return Array.Empty<SampledFrame>();
            var latest = _frames[^1];
            var window = Math.Min(windowMs ?? WindowMs, WindowMs);
            if (window <= 0) window = WindowMs;

            // 当前画面已单独提供；有更早的帧时，从候选池里排除最新帧。
            var poolCount = _frames.Count >= 2 ? _frames.Count - 1 : _frames.Count;
            var chosen = new List<FrameRecord>(Math.Min(maxCount, poolCount));
            var used = new bool[poolCount];

            for (var i = 0; i < maxCount && chosen.Count < poolCount; i++)
            {
                var target = latest.TimestampMs - (long)Math.Round(window * (maxCount - i) / (double)maxCount);
                var bestIndex = -1;
                long bestDistance = long.MaxValue;
                for (var j = 0; j < poolCount; j++)
                {
                    if (used[j]) continue;
                    var distance = Math.Abs(_frames[j].TimestampMs - target);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestIndex = j;
                    }
                }
                if (bestIndex < 0) break;
                used[bestIndex] = true;
                chosen.Add(_frames[bestIndex]);
            }

            chosen.Sort((a, b) => a.TimestampMs.CompareTo(b.TimestampMs));
            return chosen.Select(f => new SampledFrame(f, f.TimestampMs - latest.TimestampMs)).ToArray();
        }
    }

    /// <summary>一次性取得最新帧与记忆采样，保证两者处于同一个快照。</summary>
    public FrameMemorySnapshot CaptureSnapshot(int sampleCount = 6, int? windowMs = null)
    {
        lock (_gate)
        {
            if (_frames.Count == 0) return new FrameMemorySnapshot(null, Array.Empty<SampledFrame>());
            var latest = _frames[^1];
            var window = Math.Min(windowMs ?? WindowMs, WindowMs);
            if (window <= 0) window = WindowMs;

            var poolCount = _frames.Count >= 2 ? _frames.Count - 1 : _frames.Count;
            var chosen = new List<FrameRecord>(Math.Min(sampleCount, poolCount));
            var used = new bool[poolCount];

            for (var i = 0; i < sampleCount && chosen.Count < poolCount; i++)
            {
                var target = latest.TimestampMs - (long)Math.Round(window * (sampleCount - i) / (double)sampleCount);
                var bestIndex = -1;
                long bestDistance = long.MaxValue;
                for (var j = 0; j < poolCount; j++)
                {
                    if (used[j]) continue;
                    var distance = Math.Abs(_frames[j].TimestampMs - target);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestIndex = j;
                    }
                }
                if (bestIndex < 0) break;
                used[bestIndex] = true;
                chosen.Add(_frames[bestIndex]);
            }

            chosen.Sort((a, b) => a.TimestampMs.CompareTo(b.TimestampMs));
            var samples = chosen.Select(f => new SampledFrame(f, f.TimestampMs - latest.TimestampMs)).ToArray();
            return new FrameMemorySnapshot(latest, samples);
        }
    }
}
