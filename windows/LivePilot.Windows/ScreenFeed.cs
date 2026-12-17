using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LivePilot.Core;

namespace LivePilot.Windows;

/// <summary>
/// 画面を止めずに取り込み続け、いちばん新しいコマをいつでも渡せるようにしておく。
/// コマごとに粗い見本を比べて、「変化が収まったか」も分かるようにする。
/// </summary>
public sealed class ScreenFeed : IDisposable
{
    private readonly Rectangle _bounds;
    private readonly int _framesPerSecond;
    private readonly int _maxLongEdge;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private volatile bool _running = true;
    private Bitmap? _latest;
    private byte[]? _lastSignature;
    private DateTime _lastChange = DateTime.MinValue;

    public FrameMapper Mapper { get; }

    public ScreenFeed(int maxLongEdge, int framesPerSecond)
    {
        _bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        _maxLongEdge = maxLongEdge;
        _framesPerSecond = Math.Clamp(framesPerSecond, 1, 30);
        Mapper = new FrameMapper(_bounds.Width, _bounds.Height, maxLongEdge);
        _thread = new Thread(Loop) { IsBackground = true, Name = "LivePilot screen feed" };
        _thread.Start();
        Log.Write($"screen feed started {Mapper.FrameWidth}x{Mapper.FrameHeight} @{_framesPerSecond}fps");
    }

    private void Loop()
    {
        var interval = TimeSpan.FromSeconds(1.0 / _framesPerSecond);
        using var full = new Bitmap(_bounds.Width, _bounds.Height, PixelFormat.Format32bppRgb);
        using var thumb = new Bitmap(64, 36, PixelFormat.Format24bppRgb);
        while (_running)
        {
            var started = DateTime.UtcNow;
            try
            {
                using (var g = Graphics.FromImage(full))
                {
                    g.CopyFromScreen(_bounds.Location, Point.Empty, _bounds.Size);
                    DrawCursor(g);
                }
                var scaled = new Bitmap(Mapper.FrameWidth, Mapper.FrameHeight, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(full, 0, 0, scaled.Width, scaled.Height);
                }
                var signature = Signature(scaled, thumb);
                lock (_gate)
                {
                    if (_lastSignature is null || !signature.AsSpan().SequenceEqual(_lastSignature)) _lastChange = DateTime.UtcNow;
                    _lastSignature = signature;
                    _latest?.Dispose();
                    _latest = scaled;
                }
            }
            catch (Exception error)
            {
                // 画面がロックされているあいだなどは取り込めない。次のコマでまた試す。
                Log.Write($"capture failed: {error.Message}");
                Thread.Sleep(500);
            }
            var rest = interval - (DateTime.UtcNow - started);
            if (rest > TimeSpan.Zero) Thread.Sleep(rest);
        }
    }

    /// <summary>コマを小さく縮めたもの。前のコマと比べて、画面が変わったかを見る。</summary>
    private static byte[] Signature(Bitmap source, Bitmap thumb)
    {
        using (var g = Graphics.FromImage(thumb))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(source, 0, 0, thumb.Width, thumb.Height);
        }
        var data = thumb.LockBits(new Rectangle(0, 0, thumb.Width, thumb.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            // 下の 2 ビットを落として、にじみ程度の違いは同じと見なす。
            for (var i = 0; i < bytes.Length; i++) bytes[i] &= 0xFC;
            return bytes;
        }
        finally
        {
            thumb.UnlockBits(data);
        }
    }

    private void DrawCursor(Graphics g)
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info) || info.flags != 1 || info.hCursor == IntPtr.Zero) return;
        var hdc = g.GetHdc();
        try
        {
            DrawIconEx(hdc, info.ptScreenPos.X - _bounds.X, info.ptScreenPos.Y - _bounds.Y, info.hCursor, 0, 0, 0, IntPtr.Zero, 0x0003);
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
    }

    /// <summary>いちばん新しいコマ（JPEG）。</summary>
    public byte[]? LatestFrameJpeg()
    {
        Bitmap copy;
        lock (_gate)
        {
            if (_latest is null) return null;
            copy = (Bitmap)_latest.Clone();
        }
        using (copy) return Jpeg(copy, 70);
    }

    /// <summary>操作のあと、画面の変化が収まるまで待つ。</summary>
    public async Task WaitForSettleAsync(CancellationToken ct, double quiet = 0.35, double minimum = 0.15, double maximum = 1.2)
    {
        var start = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(40, ct);
            var elapsed = (DateTime.UtcNow - start).TotalSeconds;
            if (elapsed >= maximum) return;
            double sinceChange;
            lock (_gate) sinceChange = (DateTime.UtcNow - _lastChange).TotalSeconds;
            if (elapsed >= minimum && sinceChange >= quiet) return;
        }
    }

    /// <summary>画面の一部を、元の解像度で撮る（JPEG）。位置は画面のピクセル。</summary>
    public Task<byte[]?> ZoomAsync(double x0, double y0, double x1, double y1) => Task.Run<byte[]?>(() =>
    {
        try
        {
            var width = Math.Max(8, (int)(x1 - x0));
            var height = Math.Max(8, (int)(y1 - y0));
            using var region = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(region))
            {
                g.CopyFromScreen(_bounds.X + (int)x0, _bounds.Y + (int)y0, 0, 0, new Size(width, height));
            }
            var scale = Math.Min(2.0, (double)_maxLongEdge / Math.Max(width, height));
            using var output = new Bitmap(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)), PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(output))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(region, 0, 0, output.Width, output.Height);
            }
            return Jpeg(output, 80);
        }
        catch (Exception error)
        {
            Log.Write($"zoom failed: {error.Message}");
            return null;
        }
    });

    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static byte[] Jpeg(Bitmap bitmap, long quality)
    {
        using var stream = new MemoryStream();
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        bitmap.Save(stream, JpegCodec, parameters);
        return stream.ToArray();
    }

    public void Dispose()
    {
        _running = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public Point ptScreenPos;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO info);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);
}
