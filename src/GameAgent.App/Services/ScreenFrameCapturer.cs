using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GameAgent.App.Services;

public sealed class CaptureException : Exception
{
    public CaptureException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// 以 5 Hz 读取 720p 游戏画面：截取目标窗口客户区在屏幕上的可见像素（GDI CopyFromScreen），
/// 保持比例缩放并补边到 1280×720，按 JPEG(质量 85) 输出，供预览、24 秒环形缓冲与模型请求共用。
/// 复用原始位图与画布，避免高帧率下的 LOH 分配压力。
/// 注意：必须让游戏窗口处于前台（运行期间本程序会自动激活游戏并监控焦点）。
/// </summary>
public sealed class ScreenFrameCapturer : IDisposable
{
    public const int OutputWidth = 1280;
    public const int OutputHeight = 720;
    public const int JpegQuality = 85;

    private readonly int _width;
    private readonly int _height;
    private readonly int _quality;
    private readonly ImageCodecInfo _jpegEncoder;
    private readonly EncoderParameters _encoderParameters;

    private Bitmap? _rawBitmap;
    private Graphics? _rawGraphics;
    private Bitmap? _canvas;
    private Graphics? _canvasGraphics;
    private bool _disposed;

    public ScreenFrameCapturer(int width = OutputWidth, int height = OutputHeight, int jpegQuality = JpegQuality)
    {
        _width = width;
        _height = height;
        _quality = jpegQuality;
        _jpegEncoder = ImageCodecInfo.GetImageEncoders().First(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
        _encoderParameters = new EncoderParameters(1);
        _encoderParameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)jpegQuality);
    }

    public byte[] CaptureJpeg(nint hWnd)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ScreenFrameCapturer));
        if (hWnd == nint.Zero || !NativeMethods.IsWindow(hWnd))
            throw new CaptureException(Localization.T("游戏窗口已关闭。"));
        if (NativeMethods.IsIconic(hWnd))
            throw new CaptureException(Localization.T("游戏窗口已最小化，无法读取画面。"));
        if (!NativeMethods.GetClientRect(hWnd, out var rect) || rect.Width <= 0 || rect.Height <= 0)
            throw new CaptureException(Localization.T("无法读取游戏窗口的客户区尺寸。"));

        var origin = new NativeMethods.POINT { X = 0, Y = 0 };
        if (!NativeMethods.ClientToScreen(hWnd, ref origin))
            throw new CaptureException(Localization.T("无法定位游戏窗口在屏幕上的位置。"));

        EnsureRaw(rect.Width, rect.Height);
        try
        {
            _rawGraphics!.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(rect.Width, rect.Height), CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ExternalException)
        {
            throw new CaptureException(Localization.T("屏幕捕获失败：游戏窗口可能部分移出屏幕、被独占全屏覆盖或启用了受保护内容。建议使用无边框窗口模式。"), ex);
        }

        EnsureCanvas();
        var g = _canvasGraphics!;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.Clear(Color.FromArgb(9, 9, 11));

        var scale = Math.Min(_width / (double)rect.Width, _height / (double)rect.Height);
        var drawWidth = Math.Max(1, (int)Math.Round(rect.Width * scale));
        var drawHeight = Math.Max(1, (int)Math.Round(rect.Height * scale));
        var destX = (_width - drawWidth) / 2;
        var destY = (_height - drawHeight) / 2;

        g.InterpolationMode = scale < 0.999 ? InterpolationMode.HighQualityBilinear : InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.DrawImage(_rawBitmap!, new Rectangle(destX, destY, drawWidth, drawHeight), 0, 0, rect.Width, rect.Height, GraphicsUnit.Pixel);

        using var stream = new MemoryStream(160_000);
        _canvas!.Save(stream, _jpegEncoder, _encoderParameters);
        return stream.ToArray();
    }

    private void EnsureRaw(int width, int height)
    {
        if (_rawBitmap != null && _rawBitmap.Width == width && _rawBitmap.Height == height) return;
        _rawGraphics?.Dispose();
        _rawBitmap?.Dispose();
        _rawBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        _rawGraphics = Graphics.FromImage(_rawBitmap);
        _rawGraphics.CompositingMode = CompositingMode.SourceCopy;
    }

    private void EnsureCanvas()
    {
        if (_canvas != null) return;
        _canvas = new Bitmap(_width, _height, PixelFormat.Format24bppRgb);
        _canvasGraphics = Graphics.FromImage(_canvas);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _canvasGraphics?.Dispose();
        _canvas?.Dispose();
        _rawGraphics?.Dispose();
        _rawBitmap?.Dispose();
        _encoderParameters.Dispose();
    }
}
