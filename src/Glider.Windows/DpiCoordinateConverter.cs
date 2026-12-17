using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Glider.Core;
using Glider.Protocol;

namespace Glider.Windows;

public sealed record PhysicalMonitor(nint HMonitor, bool IsPrimary, PixelRect Bounds);

/// <summary>
/// PerMonitorV2 DPI conversion between Win32 physical pixels and WPF DIPs,
/// handling negative virtual-desktop origins, portrait monitors, and mixed 100%-200% scaling.
/// </summary>
public sealed class DpiCoordinateConverter : IFlyCoordinateMapper
{
    public static IReadOnlyList<PhysicalMonitor> EnumerateMonitors()
    {
        var list = new List<PhysicalMonitor>();
        Win32Native.EnumDisplayMonitors(0, 0, (nint hMon, nint hdc, ref Win32Native.RECT _, nint _) =>
        {
            var mi = new Win32Native.MONITORINFO { CbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
            if (Win32Native.GetMonitorInfoW(hMon, ref mi))
            {
                var r = mi.RcMonitor;
                list.Add(new PhysicalMonitor(
                    hMon,
                    (mi.DwFlags & Win32Native.MONITORINFOF_PRIMARY) != 0,
                    new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)));
            }
            return true;
        }, 0);

        return list
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .ToList();
    }

    public static IReadOnlyList<DisplayInfo> ToProtocolDisplays(IReadOnlyList<PhysicalMonitor> monitors) =>
        monitors.Select((m, idx) => new DisplayInfo
        {
            Id = (uint)(idx + 1),
            WidthPt = m.Bounds.Width,
            HeightPt = m.Bounds.Height,
            Scale = 1.0, // Process is PerMonitorV2: global coordinates are physical pixels.
            Origin = [m.Bounds.X, m.Bounds.Y]
        }).ToList();

    public static (double DipX, double DipY) PhysicalToDip(double physX, double physY, double dpiScale, double originPhysX = 0, double originPhysY = 0, double originDipX = 0, double originDipY = 0)
    {
        var safeScale = dpiScale > 0 ? dpiScale : 1.0;
        return (originDipX + (physX - originPhysX) / safeScale, originDipY + (physY - originPhysY) / safeScale);
    }

    public static (double PhysX, double PhysY) DipToPhysical(double dipX, double dipY, double dpiScale)
    {
        var safeScale = dpiScale > 0 ? dpiScale : 1.0;
        return (dipX * safeScale, dipY * safeScale);
    }

    public static double GetWindowDpiScale(Visual visual)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }

    public (double LogicalX, double LogicalY) PhysicalToOverlayLogical(double physX, double physY)
    {
        var scale = 1.0;
        if (Application.Current?.MainWindow is Visual v)
        {
            scale = GetWindowDpiScale(v);
        }
        return (physX / scale, physY / scale);
    }

    public static bool TryExcludeWindowFromCapture(nint hwnd) => Win32Native.TryExcludeFromCapture(hwnd);

    public static void SetWindowClickThrough(nint hwnd, bool transparent) =>
        Win32Native.SetOverlayClickThrough(hwnd, transparent);

    public static bool TryGetPhysicalCursorPosition(out int x, out int y)
    {
        if (Win32Native.GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }
}

public sealed class EnvironmentProbe : IEnvironmentProbe
{
    private readonly uint _selfPid = Win32Native.GetCurrentProcessId();

    public Point2D GetCursorPosition()
    {
        return DpiCoordinateConverter.TryGetPhysicalCursorPosition(out var x, out var y)
            ? new Point2D { X = x, Y = y }
            : new Point2D { X = 0, Y = 0 };
    }

    public string? GetForegroundExecutable()
    {
        var hwnd = Win32Native.GetForegroundWindow();
        if (hwnd == 0) return null;
        var (pid, _) = ProcessWindowEnumerator.ResolveWindowOwner(hwnd);
        if (pid == 0 || pid == _selfPid) return null;
        var img = ProcessWindowEnumerator.GetProcessImageName(pid);
        return string.IsNullOrEmpty(img) ? null : System.IO.Path.GetFileName(img);
    }
}
