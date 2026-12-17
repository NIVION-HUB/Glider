using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Glider.Core;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfBrushes = System.Windows.Media.Brushes;

namespace Glider.App;

public static class GliderPalette
{
    public static readonly WpfColor Teal = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#14B8A6");
    public static readonly WpfColor BrightTeal = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#2DD4BF");
    public static readonly WpfColor DeepTeal = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#0D9488");
    public static readonly WpfColor ActionTeal = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#0F766E");
    public static readonly WpfColor Amber = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#F59E0B");
    public static readonly WpfColor AmberDeep = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#B45309");
    public static readonly WpfColor ErrorRed = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444");
    public static readonly WpfColor ErrorDeep = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#B91C1C");
    public static readonly WpfColor White = WpfColor.FromRgb(255, 255, 255);
    public static readonly WpfColor Ink = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#12181B");
    public static readonly WpfColor Ink2 = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#526066");
    public static readonly WpfColor Ink3 = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#839199");
    public static readonly WpfColor Hairline = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#D8E0E3");
    public static readonly WpfColor Surface = White;
    public static readonly WpfColor SurfaceSunken = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString("#F3F6F7");
}

/// <summary>
/// Canonical asymmetric swept teal delta / paper-plane cursor vector geometry (Image 1)
/// and 7-state visual treatment (Image 2), anchored at nose tip (3.5, 3.5) in a 28x28 box.
/// </summary>
public static class GliderVectorRenderer
{
    public static PathGeometry CreateOuterWingGeometry(double k = 1.0)
    {
        var g = new PathGeometry();
        var f = new PathFigure { StartPoint = new WpfPoint(3.5 * k, 3.5 * k), IsClosed = true };
        f.Segments.Add(new LineSegment(new WpfPoint(24.5 * k, 11.4 * k), true));
        f.Segments.Add(new QuadraticBezierSegment(new WpfPoint(15.5 * k, 15.5 * k), new WpfPoint(11.4 * k, 24.5 * k), true));
        g.Figures.Add(f);
        g.Freeze();
        return g;
    }

    public static PathGeometry CreateLowerShadeFacetGeometry(double k = 1.0)
    {
        // Split diagonal from nose tip (3.5, 3.5) to curve notch (15.5, 15.5) shading bottom-right facet.
        var g = new PathGeometry();
        var f = new PathFigure { StartPoint = new WpfPoint(3.5 * k, 3.5 * k), IsClosed = true };
        f.Segments.Add(new LineSegment(new WpfPoint(15.5 * k, 15.5 * k), true));
        f.Segments.Add(new LineSegment(new WpfPoint(11.4 * k, 24.5 * k), true));
        g.Figures.Add(f);
        g.Freeze();
        return g;
    }

    public static (WpfColor LightFacet, WpfColor DarkFacet, WpfColor Spine) ColorsForState(CompanionVisualState state) => state switch
    {
        CompanionVisualState.Paused => (GliderPalette.Amber, GliderPalette.AmberDeep, GliderPalette.AmberDeep),
        CompanionVisualState.Error => (GliderPalette.ErrorRed, GliderPalette.ErrorDeep, GliderPalette.ErrorDeep),
        CompanionVisualState.Thinking => (GliderPalette.BrightTeal, GliderPalette.Teal, GliderPalette.DeepTeal),
        _ => (GliderPalette.BrightTeal, GliderPalette.Teal, GliderPalette.DeepTeal)
    };

    public static void RenderCursor(
        DrawingContext dc,
        double tipX,
        double tipY,
        double size,
        CompanionVisualState state,
        double micRms,
        double timeSec,
        double breathPhase = 0,
        double? donePulseAge = null,
        double? errorShakeOffset = null)
    {
        var k = size / 28.0;
        var ox = tipX - 3.5 * k + (errorShakeOffset ?? 0);
        var oy = tipY - 3.5 * k - 1.2 * breathPhase;
        var cx = ox + 14.0 * k;
        var cy = oy + 14.0 * k;

        // Ambient state rings (Listening / Working / Done)
        if (state == CompanionVisualState.Listening)
        {
            for (var i = 0; i < 2; i++)
            {
                var r = (10.5 + i * 3.5 + micRms * (5.0 + i * 3.0)) * k;
                var alpha = (byte)(150 - i * 65);
                var pen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(alpha, GliderPalette.Teal.R, GliderPalette.Teal.G, GliderPalette.Teal.B)), 1.4 * k);
                dc.DrawEllipse(null, pen, new WpfPoint(cx, cy), r, r);
            }
        }
        else if (state == CompanionVisualState.Working)
        {
            foreach (var (r, a) in new[] { (5.5, (byte)155), (9.0, (byte)75) })
            {
                var pen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(a, GliderPalette.Teal.R, GliderPalette.Teal.G, GliderPalette.Teal.B)), 1.3 * k);
                dc.DrawEllipse(null, pen, new WpfPoint(tipX, tipY), r * k, r * k);
            }
        }
        else if (state == CompanionVisualState.Done)
        {
            var prog = Math.Clamp((donePulseAge ?? 0.25) / 0.8, 0.0, 1.0);
            var r = (11.0 + prog * 9.0) * k;
            var alpha = (byte)((1.0 - prog) * 180);
            var pen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(alpha, GliderPalette.Teal.R, GliderPalette.Teal.G, GliderPalette.Teal.B)), 1.5 * k);
            dc.DrawEllipse(null, pen, new WpfPoint(cx, cy), r, r);
        }
        else if (state == CompanionVisualState.Thinking)
        {
            // Subtle shimmer sparkles around nose/wing (Image 2 Thinking)
            var pulse = 0.5 + 0.5 * Math.Sin(timeSec * 6.0);
            var alpha = (byte)(120 + pulse * 115);
            var sparkBrush = new SolidColorBrush(WpfColor.FromArgb(alpha, GliderPalette.BrightTeal.R, GliderPalette.BrightTeal.G, GliderPalette.BrightTeal.B));
            dc.DrawEllipse(sparkBrush, null, new WpfPoint(ox + 22.0 * k, oy + 6.0 * k), 1.8 * k, 1.8 * k);
            dc.DrawEllipse(sparkBrush, null, new WpfPoint(ox + 7.5 * k, oy + 20.5 * k), 1.4 * k, 1.4 * k);
        }

        dc.PushTransform(new TranslateTransform(ox, oy));
        var (lightCol, darkCol, _) = ColorsForState(state);

        // Soft drop shadow
        dc.PushTransform(new TranslateTransform(0.6 * k, 1.4 * k));
        dc.DrawGeometry(new SolidColorBrush(WpfColor.FromArgb(42, 0, 0, 0)), null, CreateOuterWingGeometry(k));
        dc.Pop();

        // Thick white sticker border
        var stickerBorder = new WpfPen(WpfBrushes.White, 2.4 * k) { LineJoin = PenLineJoin.Round };
        var bodyBrush = new LinearGradientBrush(lightCol, darkCol, new WpfPoint(0, 0), new WpfPoint(1, 1));
        dc.DrawGeometry(bodyBrush, stickerBorder, CreateOuterWingGeometry(k));

        // Darker right/bottom delta facet + spine seam
        dc.DrawGeometry(new SolidColorBrush(WpfColor.FromArgb(80, darkCol.R, darkCol.G, darkCol.B)), null, CreateLowerShadeFacetGeometry(k));
        var spinePen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(110, 0, 60, 52)), 0.9 * k);
        dc.DrawLine(spinePen, new WpfPoint(3.5 * k, 3.5 * k), new WpfPoint(15.5 * k, 15.5 * k));

        // Specular highlight along left edge (Image 1)
        var highlightPen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(170, 220, 255, 250)), 1.2 * k)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawLine(highlightPen, new WpfPoint(6.4 * k, 8.8 * k), new WpfPoint(9.2 * k, 16.5 * k));

        // State glyphs matching Image 2 (|| in Paused, ! in Error, checkmark in Done)
        var glyphPen = new WpfPen(WpfBrushes.White, 1.6 * k) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (state == CompanionVisualState.Paused)
        {
            dc.DrawLine(glyphPen, new WpfPoint(13.2 * k, 11.4 * k), new WpfPoint(13.2 * k, 15.6 * k));
            dc.DrawLine(glyphPen, new WpfPoint(16.2 * k, 11.4 * k), new WpfPoint(16.2 * k, 15.6 * k));
        }
        else if (state == CompanionVisualState.Error)
        {
            dc.DrawLine(glyphPen, new WpfPoint(14.5 * k, 10.6 * k), new WpfPoint(14.5 * k, 14.3 * k));
            dc.DrawEllipse(WpfBrushes.White, null, new WpfPoint(14.5 * k, 16.5 * k), 0.9 * k, 0.9 * k);
        }
        else if (state == CompanionVisualState.Done)
        {
            dc.DrawLine(glyphPen, new WpfPoint(11.8 * k, 13.8 * k), new WpfPoint(13.9 * k, 15.9 * k));
            dc.DrawLine(glyphPen, new WpfPoint(13.9 * k, 15.9 * k), new WpfPoint(17.6 * k, 11.6 * k));
        }

        dc.Pop();
    }

    public static Icon CreateTrayIcon(CompanionVisualState state = CompanionVisualState.Idle)
    {
        const int sz = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            RenderCursor(dc, 5.0, 5.0, 24.0, state, 0, 0);
        }

        var rtb = new RenderTargetBitmap(sz, sz, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        enc.Save(ms);
        ms.Position = 0;
        using var bmp = new Bitmap(ms);
        return Icon.FromHandle(bmp.GetHicon());
    }
}
