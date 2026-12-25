using GameAgent.Core.Models;

namespace GameAgent.Core.Memory;

/// <summary>一轮思考在记忆中的完整记录。TimeMs 为会话逻辑时间。</summary>
public sealed record ThoughtRecord(
    long TimeMs,
    int Turn,
    AgentMode Mode,
    ThinkingTier Tier,
    string Think,
    string Memory,
    double Confidence,
    string ActionsSummary,
    bool ParseOk,
    string? ParseError,
    double LatencyMs,
    string? RawSnippet = null,
    int ThinkingBudgetTokens = 0);

/// <summary>
/// 思考日志：UI 保留最近 15 分钟、最多 400 条；
/// 提示词中固定带入最近 2 条，并从 30 秒–5 分钟前均匀抽取至多 3 条“早期思考”，
/// 让模型在几分钟后仍能记起自己当初的意图与失败过的做法。
/// </summary>
public sealed class ThoughtJournal
{
    private readonly object _gate = new();
    private readonly List<ThoughtRecord> _entries = new();

    public int RetentionMs { get; }
    public int MaxEntries { get; }
    public int OldMinAgeMs { get; }
    public int OldMaxAgeMs { get; }

    public int Count { get { lock (_gate) return _entries.Count; } }

    public ThoughtJournal(
        int retentionMs = 15 * 60 * 1000,
        int maxEntries = 400,
        int oldMinAgeMs = 30_000,
        int oldMaxAgeMs = 5 * 60 * 1000)
    {
        RetentionMs = retentionMs;
        MaxEntries = maxEntries;
        OldMinAgeMs = oldMinAgeMs;
        OldMaxAgeMs = oldMaxAgeMs;
    }

    /// <summary>只记录解析成功的轮次；解析失败只在界面展示，不进入长期记忆。</summary>
    public void Add(ThoughtRecord record, long nowMs)
    {
        if (!record.ParseOk) return;
        lock (_gate)
        {
            _entries.Add(record);
            var cutoff = nowMs - RetentionMs;
            var remove = 0;
            while (remove < _entries.Count && _entries[remove].TimeMs < cutoff) remove++;
            if (remove > 0) _entries.RemoveRange(0, remove);
            while (_entries.Count > MaxEntries) _entries.RemoveAt(0);
        }
    }

    /// <summary>提示词需要的两段记忆：old 为 30 秒–5 分钟前均匀抽取的至多 maxOld 条，recent 为最后 maxRecent 条。</summary>
    public PromptMemorySelection SelectMemories(long nowMs, int maxRecent = 2, int maxOld = 3)
    {
        lock (_gate)
        {
            if (_entries.Count == 0) return new PromptMemorySelection(Array.Empty<ThoughtRecord>(), Array.Empty<ThoughtRecord>());
            var recent = _entries.Skip(Math.Max(0, _entries.Count - maxRecent)).ToArray();
            var recentSet = new HashSet<ThoughtRecord>(ReferenceEqualityComparer.Instance);
            foreach (var r in recent) recentSet.Add(r);

            var olderPool = _entries
                .Where(e => !recentSet.Contains(e))
                .Where(e =>
                {
                    var age = nowMs - e.TimeMs;
                    return age >= OldMinAgeMs && age <= OldMaxAgeMs;
                })
                .ToList();

            List<ThoughtRecord> old;
            if (olderPool.Count <= maxOld)
            {
                old = olderPool;
            }
            else
            {
                old = new List<ThoughtRecord>(maxOld);
                for (var i = 0; i < maxOld; i++)
                {
                    var index = (int)Math.Round(i * (olderPool.Count - 1) / (double)Math.Max(1, maxOld - 1));
                    old.Add(olderPool[index]);
                }
                old = old.Distinct().ToList();
            }

            return new PromptMemorySelection(old, recent);
        }
    }

    /// <summary>最近 maxRecent 条，用于单独标注“最近思考”。</summary>
    public IReadOnlyList<ThoughtRecord> Recent(long nowMs, int count = 2)
    {
        lock (_gate)
        {
            return _entries.Skip(Math.Max(0, _entries.Count - count)).ToArray();
        }
    }

    /// <summary>5 分钟内最近一次非空 memory 锚点。</summary>
    public ThoughtRecord? LatestMemoryAnchor(long nowMs)
    {
        lock (_gate)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                if (nowMs - e.TimeMs > OldMaxAgeMs) break;
                if (!string.IsNullOrWhiteSpace(e.Memory)) return e;
            }
            return null;
        }
    }

    public IReadOnlyList<ThoughtRecord> Snapshot()
    {
        lock (_gate) return _entries.ToArray();
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }
}

public sealed record PromptMemorySelection(IReadOnlyList<ThoughtRecord> Old, IReadOnlyList<ThoughtRecord> Recent);
