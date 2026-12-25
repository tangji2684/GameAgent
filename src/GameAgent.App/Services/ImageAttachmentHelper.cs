using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace GameAgent.App.Services;

/// <summary>用户附图预处理结果：发送给模型的 JPEG data URL 与用于界面预览的小缩略图。</summary>
public sealed record PreparedImageAttachment(string DataUrl, byte[] ThumbnailJpeg, int Width, int Height);

/// <summary>
/// 把用户选择或粘贴的图片统一缩放并转成 JPEG(质量 85)，生成 data URL。
/// 最长边限制为 1280（与游戏画面一致），既控制请求体大小，也减少不同模型对超大图的差异。
/// </summary>
public static class ImageAttachmentHelper
{
    public const int MaxDimension = 1280;
    public const int ThumbnailDimension = 96;
    public const int JpegQuality = 85;
    public const int ThumbnailJpegQuality = 78;
    public const long MaxFileBytes = 25 * 1024 * 1024;

    public static PreparedImageAttachment Prepare(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0) throw new InvalidDataException(Localization.T("图片数据为空。"));
        if (bytes.Length > MaxFileBytes) throw new InvalidDataException(Localization.F("图片超过 {0} MB 上限。", MaxFileBytes / 1024 / 1024));

        using var input = new MemoryStream(bytes, writable: false);
        using var decoded = new Bitmap(input);
        // 复制一份，解码流可以立即释放，避免 GDI+ 继续占用内存流。
        using var source = new Bitmap(decoded);
        if (source.Width < 1 || source.Height < 1) throw new InvalidDataException(Localization.T("图片尺寸无效。"));

        using var main = Resize(source, MaxDimension);
        var jpeg = EncodeJpeg(main, JpegQuality);
        using var thumbnail = Resize(source, ThumbnailDimension);
        var thumbnailJpeg = EncodeJpeg(thumbnail, ThumbnailJpegQuality);
        return new PreparedImageAttachment(
            "data:image/jpeg;base64," + Convert.ToBase64String(jpeg),
            thumbnailJpeg,
            main.Width,
            main.Height);
    }

    private static Bitmap Resize(Bitmap source, int maxDimension)
    {
        var scale = Math.Min(1.0, maxDimension / (double)Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        var target = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(target);
        g.InterpolationMode = scale < 0.999 ? InterpolationMode.HighQualityBicubic : InterpolationMode.Default;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.White);
        g.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
        return target;
    }

    private static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        var encoder = ImageCodecInfo.GetImageEncoders().First(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
        using var stream = new MemoryStream(120_000);
        bitmap.Save(stream, encoder, parameters);
        return stream.ToArray();
    }
}
