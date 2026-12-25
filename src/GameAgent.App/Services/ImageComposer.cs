using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using GameAgent.Core.Memory;
using GameAgent.Core.Planning;

namespace GameAgent.App.Services;

/// <summary>
/// 把最近 24 秒的 1–6 张 720p 画面拼成 2×3 “记忆拼图”（每格 384×216），
/// 每格左下角标注相对当前画面的时间偏移，空白格画占位提示。
/// 只用于动态思考模式，避免把 6 张大图单独发给模型造成上下文与延迟膨胀。
/// </summary>
public static class ImageComposer
{
    public const int Columns = 3;
    public const int Rows = 2;
    public const int TileWidth = 384;
    public const int TileHeight = 216;
    public const int Gap = 10;
    public const int SheetJpegQuality = 82;

    public static byte[] ComposeMemorySheet(IReadOnlyList<SampledFrame> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var sheetWidth = Columns * TileWidth + (Columns - 1) * Gap;
        var sheetHeight = Rows * TileHeight + (Rows - 1) * Gap;

        using var sheet = new Bitmap(sheetWidth, sheetHeight, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(sheet);
        g.Clear(Color.FromArgb(18, 18, 20));
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        using var labelFont = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var emptyFont = new Font("Microsoft YaHei UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var labelBrush = new SolidBrush(Color.White);
        using var labelFill = new SolidBrush(Color.FromArgb(175, 12, 12, 14));
        using var emptyFill = new SolidBrush(Color.FromArgb(42, 43, 47));
        using var emptyBrush = new SolidBrush(Color.FromArgb(150, 150, 156));

        var slotCount = Columns * Rows;
        for (var slot = 0; slot < slotCount; slot++)
        {
            var col = slot % Columns;
            var row = slot / Columns;
            var x = col * (TileWidth + Gap);
            var y = row * (TileHeight + Gap);
            var rect = new Rectangle(x, y, TileWidth, TileHeight);

            Bitmap? frame = null;
            SampledFrame? sample = slot < samples.Count ? samples[slot] : null;
            if (sample != null)
            {
                try
                {
                    using var ms = new MemoryStream(sample.Frame.Jpeg, writable: false);
                    using var decoded = new Bitmap(ms);
                    frame = new Bitmap(decoded); // 复制一份，解码流即可立即释放
                }
                catch
                {
                    frame = null;
                }
            }

            if (frame != null)
            {
                using (frame)
                {
                    g.DrawImage(frame, rect, 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel);
                }

                var label = PromptBuilder.FormatOffset(sample!.OffsetMs);
                var textSize = g.MeasureString(label, labelFont);
                var pillWidth = (int)Math.Ceiling(textSize.Width) + 18;
                const int pillHeight = 26;
                var pill = new Rectangle(x + 10, y + TileHeight - pillHeight - 10, pillWidth, pillHeight);
                using var path = RoundedRect(pill, 9);
                g.FillPath(labelFill, path);
                g.DrawString(label, labelFont, labelBrush, pill.X + 9, pill.Y + 3);
            }
            else
            {
                g.FillRectangle(emptyFill, rect);
                var text = sample == null ? "无画面" : "无法解码";
                var size = g.MeasureString(text, emptyFont);
                g.DrawString(text, emptyFont, emptyBrush, x + (TileWidth - size.Width) / 2, y + (TileHeight - size.Height) / 2);
            }
        }

        var encoder = ImageCodecInfo.GetImageEncoders().First(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)SheetJpegQuality);
        using var output = new MemoryStream(120_000);
        sheet.Save(output, encoder, parameters);
        return output.ToArray();
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
