using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Glider.Core;

namespace Glider.Windows;

public sealed record BgraLayer(BgraFrame Image, double OriginX, double OriginY, PixelRect KeepRect);

/// <summary>
/// Pure packed 32-bit BGRA bitmap helpers matching upstream clients/windows/src/frame.rs:
/// black-canvas Private-mode composition, physical password rect redaction BEFORE JPEG encoding,
/// long-edge downscaling (&lt;= 1920 px), and WIC JPEG encoding via WPF BitmapSource/JpegBitmapEncoder.
/// </summary>
public sealed class BgraFrame
{
    public const int MaxEdge = 1920;
    public const int JpegQuality = 70;

    public int Width { get; }
    public int Height { get; }
    public byte[] Data { get; }

    public BgraFrame(int width, int height, byte[] data)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (data.Length < width * height * 4) throw new ArgumentException("Buffer smaller than width*height*4.", nameof(data));
        Width = width;
        Height = height;
        Data = data;
    }

    public static BgraFrame CreateBlack(int width, int height)
    {
        var data = new byte[width * height * 4];
        for (var i = 3; i < data.Length; i += 4)
        {
            data[i] = 255;
        }
        return new BgraFrame(width, height, data);
    }

    public static BgraFrame? Crop(BgraFrame src, double originX, double originY, double[] region)
    {
        var rx = (int)Math.Floor(region[0] - originX);
        var ry = (int)Math.Floor(region[1] - originY);
        var rw = (int)Math.Ceiling(region[0] + region[2] - originX) - rx;
        var rh = (int)Math.Ceiling(region[1] + region[3] - originY) - ry;

        var x0 = Math.Max(0, rx);
        var y0 = Math.Max(0, ry);
        var x1 = Math.Min(src.Width, rx + rw);
        var y1 = Math.Min(src.Height, ry + rh);
        if (x1 <= x0 || y1 <= y0) return null;

        var w = x1 - x0;
        var h = y1 - y0;
        var outData = new byte[w * h * 4];
        var srcStride = src.Width * 4;
        var dstStride = w * 4;
        for (var row = 0; row < h; row++)
        {
            Buffer.BlockCopy(src.Data, (y0 + row) * srcStride + x0 * 4, outData, row * dstStride, dstStride);
        }
        return new BgraFrame(w, h, outData);
    }

    /// <summary>
    /// Private mode: paint only the bound target's windows in bottom-to-top paint order onto black.
    /// Pixels outside target windows never enter the buffer.
    /// </summary>
    public static BgraFrame CompositePrivateLayers(double[] region, IReadOnlyList<BgraLayer> layers)
    {
        var w = Math.Max(1, (int)Math.Round(region[2]));
        var h = Math.Max(1, (int)Math.Round(region[3]));
        var canvas = CreateBlack(w, h);
        var dstStride = canvas.Width * 4;

        foreach (var layer in layers)
        {
            var src = layer.Image;
            var keep = layer.KeepRect;
            var dstX0 = Math.Max(0, (int)Math.Floor(keep.X - region[0]));
            var dstY0 = Math.Max(0, (int)Math.Floor(keep.Y - region[1]));
            var dstX1 = Math.Min(w, (int)Math.Ceiling(keep.X + keep.Width - region[0]));
            var dstY1 = Math.Min(h, (int)Math.Ceiling(keep.Y + keep.Height - region[1]));

            var offsetX = (int)Math.Round(region[0] - layer.OriginX);
            var offsetY = (int)Math.Round(region[1] - layer.OriginY);

            var copyX0 = Math.Max(dstX0, -offsetX);
            var copyY0 = Math.Max(dstY0, -offsetY);
            var copyX1 = Math.Min(dstX1, src.Width - offsetX);
            var copyY1 = Math.Min(dstY1, src.Height - offsetY);

            if (copyX1 <= copyX0 || copyY1 <= copyY0) continue;

            var rowBytes = (copyX1 - copyX0) * 4;
            var srcStride = src.Width * 4;
            for (var y = copyY0; y < copyY1; y++)
            {
                var sy = y + offsetY;
                var sx = copyX0 + offsetX;
                Buffer.BlockCopy(src.Data, sy * srcStride + sx * 4, canvas.Data, y * dstStride + copyX0 * 4, rowBytes);
            }
        }

        return canvas;
    }

    /// <summary>
    /// Redact password boxes in physical pixel coordinates relative to `region` BEFORE downscaling/JPEG.
    /// </summary>
    public static void RedactPasswordRects(BgraFrame frame, double[] region, IReadOnlyList<PixelRect>? passwordRects)
    {
        if (passwordRects is null || passwordRects.Count == 0) return;
        var stride = frame.Width * 4;
        foreach (var r in passwordRects)
        {
            if (r.Width <= 0 || r.Height <= 0) continue;
            var x0 = Math.Max(0, (int)Math.Floor(r.X - region[0]) - 2);
            var y0 = Math.Max(0, (int)Math.Floor(r.Y - region[1]) - 2);
            var x1 = Math.Min(frame.Width, (int)Math.Ceiling(r.X + r.Width - region[0]) + 2);
            var y1 = Math.Min(frame.Height, (int)Math.Ceiling(r.Y + r.Height - region[1]) + 2);
            if (x1 <= x0 || y1 <= y0) continue;

            for (var y = y0; y < y1; y++)
            {
                var rowOff = y * stride;
                for (var x = x0; x < x1; x++)
                {
                    var idx = rowOff + x * 4;
                    frame.Data[idx] = 0;
                    frame.Data[idx + 1] = 0;
                    frame.Data[idx + 2] = 0;
                    frame.Data[idx + 3] = 255;
                }
            }
        }
    }

    public static BgraFrame FitLongEdge(BgraFrame src, int maxEdge = MaxEdge)
    {
        var edge = Math.Max(1, maxEdge);
        var longer = Math.Max(src.Width, src.Height);
        if (longer <= edge) return src;

        var scale = (double)edge / longer;
        var dstW = Math.Max(1, (int)Math.Round(src.Width * scale));
        var dstH = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dst = new byte[dstW * dstH * 4];
        var srcStride = src.Width * 4;
        var dstStride = dstW * 4;

        for (var dy = 0; dy < dstH; dy++)
        {
            var sy = Math.Min(src.Height - 1, (int)((long)dy * src.Height / dstH));
            var sRow = sy * srcStride;
            var dRow = dy * dstStride;
            for (var dx = 0; dx < dstW; dx++)
            {
                var sx = Math.Min(src.Width - 1, (int)((long)dx * src.Width / dstW));
                var sIdx = sRow + sx * 4;
                var dIdx = dRow + dx * 4;
                dst[dIdx] = src.Data[sIdx];
                dst[dIdx + 1] = src.Data[sIdx + 1];
                dst[dIdx + 2] = src.Data[sIdx + 2];
                dst[dIdx + 3] = src.Data[sIdx + 3];
            }
        }
        return new BgraFrame(dstW, dstH, dst);
    }

    public byte[] EncodeJpeg(int quality = JpegQuality)
    {
        var bmp = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, Data, Width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
