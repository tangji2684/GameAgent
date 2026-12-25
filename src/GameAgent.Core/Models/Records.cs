namespace GameAgent.Core.Models;

/// <summary>720p 帧记忆中的一帧：JPEG 原始字节 + 逻辑时间戳。</summary>
public sealed record FrameRecord(long Sequence, long TimestampMs, byte[] Jpeg);

public sealed record GameProcessInfo(int Pid, string ProcessName, string WindowTitle, nint Handle, int Width, int Height)
{
    public string Key => $"{Pid}:{ProcessName}";

    public string DisplayName
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(ProcessName) ? "未知进程" : ProcessName;
            var title = string.IsNullOrWhiteSpace(WindowTitle) ? "无标题窗口" : WindowTitle;
            return $"{name} · {title}";
        }
    }
}

public sealed record ModelInfo(
    string Id,
    string? Family = null,
    string? ParameterSize = null,
    string? Quantization = null,
    long SizeBytes = 0)
{
    public string ShortMeta
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ParameterSize)) parts.Add(ParameterSize!);
            if (!string.IsNullOrWhiteSpace(Quantization)) parts.Add(Quantization!);
            if (SizeBytes > 0) parts.Add($"{SizeBytes / 1024.0 / 1024.0 / 1024.0:F1} GB");
            return string.Join(" · ", parts);
        }
    }
}

public sealed record AgentNotice(long TimeMs, NoticeLevel Level, string Message, string? Detail = null);

public sealed record RuntimeCounters(
    long FrameCount,
    int QueuedPlan,
    double LastInferenceMs,
    double InferenceEwmaMs,
    int PendingNotes);
