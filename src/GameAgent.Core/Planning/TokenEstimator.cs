using System.Text;

namespace GameAgent.Core.Planning;

/// <summary>
/// 轻量 token 估算器（不依赖具体分词器，偏保守，用于 UI 圆环与上下文预算裁剪）。
/// 中文字符约 0.95 token/字，ASCII 约 0.28 token/字符。
/// </summary>
public static class TokenEstimator
{
    /// <summary>一帧 1280×720 图像在各主流 VLM 中的大致视觉 token 数（取中位偏保守）。</summary>
    public const int CurrentImageTokens = 1100;

    /// <summary>2×3 记忆拼图（每格 384×216）的估计视觉 token 数。</summary>
    public const int MemorySheetTokens = 900;

    public static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double tokens = 0;
        var span = text.AsSpan();
        var index = 0;
        while (index < span.Length)
        {
            var status = Rune.DecodeFromUtf16(span[index..], out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done)
            {
                tokens += 0.8;
                index += Math.Max(1, consumed);
                continue;
            }

            var value = rune.Value;
            if (IsCjk(value)) tokens += 0.95;
            else if (value == '\n' || value == '\r') tokens += 0.6;
            else if (value == ' ' || value == '\t') tokens += 0.15;
            else if (value < 128) tokens += 0.28;
            else tokens += 0.7;
            index += consumed;
        }
        return (int)Math.Ceiling(tokens);
    }

    public static bool IsCjk(int rune) =>
        (rune >= 0x4E00 && rune <= 0x9FFF) ||   // CJK Unified Ideographs
        (rune >= 0x3400 && rune <= 0x4DBF) ||   // Extension A
        (rune >= 0x20000 && rune <= 0x2A6DF) || // Extension B
        (rune >= 0x3000 && rune <= 0x303F) ||   // CJK punctuation
        (rune >= 0xFF00 && rune <= 0xFFEF) ||   // Full-width forms
        (rune >= 0x3040 && rune <= 0x30FF) ||   // Kana
        (rune >= 0xAC00 && rune <= 0xD7AF);     // Hangul

    /// <summary>按估算 token 截断文本，超出时追加省略号。</summary>
    public static string TruncateToTokens(string? text, int maxTokens, string suffix = "…")
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (maxTokens <= 0) return string.Empty;
        if (EstimateText(text) <= maxTokens) return text;

        var suffixTokens = EstimateText(suffix);
        var budget = Math.Max(0, maxTokens - suffixTokens);
        double tokens = 0;
        var builder = new StringBuilder();
        var span = text.AsSpan();
        var index = 0;
        while (index < span.Length)
        {
            var status = Rune.DecodeFromUtf16(span[index..], out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) break;
            double weight = IsCjk(rune.Value) ? 0.95
                : rune.Value == '\n' || rune.Value == '\r' ? 0.6
                : rune.Value is ' ' or '\t' ? 0.15
                : rune.Value < 128 ? 0.28 : 0.7;
            if (tokens + weight > budget) break;
            tokens += weight;
            builder.Append(span.Slice(index, consumed));
            index += consumed;
        }
        return builder.ToString().TrimEnd() + suffix;
    }
}
