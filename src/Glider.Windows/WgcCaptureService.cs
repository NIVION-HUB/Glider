using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Glider.Core;
using Glider.Protocol;

namespace Glider.Windows;

/// <summary>
/// Windows.Graphics.Capture + D3D11 staging readback + fail-closed Private composition.
/// Keeps capture streams open between frames so Windows shows its yellow capture border
/// around the captured display or target windows.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WgcCaptureService : IScreenCaptureService
{
    private sealed class CaptureStream : IDisposable
    {
        public Direct3D11CaptureFramePool Pool;
        public GraphicsCaptureSession Session;
        public int Width;
        public int Height;
        public BgraFrame? LastFrame;

        public CaptureStream(IDirect3DDevice device, GraphicsCaptureItem item)
        {
            var sz = item.Size;
            Width = Math.Max(1, sz.Width);
            Height = Math.Max(1, sz.Height);
            Pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, new global::Windows.Graphics.SizeInt32(Width, Height));
            Session = Pool.CreateCaptureSession(item);
            Session.StartCapture();
        }

        public BgraFrame? ReadLatest(nint d3dDev, nint d3dCtx, IDirect3DDevice winrtDev)
        {
            var deadline = DateTime.UtcNow + (LastFrame is null ? TimeSpan.FromSeconds(2) : TimeSpan.Zero);
            while (true)
            {
                Direct3D11CaptureFrame? newest = null;
                while (Pool.TryGetNextFrame() is { } frame)
                {
                    newest?.Dispose();
                    newest = frame;
                }

                if (newest is not null)
                {
                    using (newest)
                    {
                        var cs = newest.ContentSize;
                        if (cs.Width > 0 && cs.Height > 0)
                        {
                            var img = D3D11WgcInterop.ReadSurface(d3dDev, d3dCtx, newest.Surface, cs.Width, cs.Height);
                            if (cs.Width != Width || cs.Height != Height)
                            {
                                Pool.Recreate(winrtDev, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, cs);
                                Width = cs.Width;
                                Height = cs.Height;
                            }
                            LastFrame = img;
                        }
                    }
                }

                if (LastFrame is not null || DateTime.UtcNow >= deadline)
                {
                    break;
                }
                Thread.Sleep(10);
            }

            return LastFrame;
        }

        public void Dispose()
        {
            try { Session.Dispose(); } catch { }
            try { Pool.Dispose(); } catch { }
        }
    }

    private readonly HashSet<nint> _excludedHwnds = [];
    private readonly Dictionary<long, CaptureStream> _streams = [];
    private IReadOnlyList<PhysicalMonitor> _monitors = DpiCoordinateConverter.EnumerateMonitors();
    private nint _d3dDevice;
    private nint _d3dContext;
    private IDirect3DDevice? _winrtDevice;

    public void RegisterExcludedHwnd(nint hwnd)
    {
        if (hwnd != 0) _excludedHwnds.Add(hwnd);
    }

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        RefreshTopology();
        return DpiCoordinateConverter.ToProtocolDisplays(_monitors);
    }

    public TargetBinding? FindTargetProcess(string executableName, out string? refusalReason) =>
        ProcessWindowEnumerator.ResolveTarget(executableName, _excludedHwnds, out refusalReason);

    public bool IsTargetAlive(TargetBinding target) => ProcessWindowEnumerator.IsTargetAlive(target);

    public CaptureAttemptResult TryCapture(
        CaptureScope scope,
        TargetBinding? boundTarget,
        IReadOnlyList<PixelRect>? redactRects,
        double captureTs)
    {
        bool supported;
        try
        {
            supported = GraphicsCaptureSession.IsSupported();
        }
        catch (Exception ex)
        {
            return new CaptureAttemptResult(null, boundTarget, $"Windows.Graphics.Capture unavailable: {ex.Message}", null);
        }

        if (!supported)
        {
            return new CaptureAttemptResult(null, boundTarget, "Windows.Graphics.Capture is not supported on this session.", null);
        }

        EnsureD3dInitialized();
        RefreshTopology();
        if (_monitors.Count == 0)
        {
            return new CaptureAttemptResult(null, boundTarget, "No active monitor found.", null);
        }

        if (scope == CaptureScope.PrivateApp)
        {
            return CapturePrivate(boundTarget, redactRects, captureTs);
        }

        var mon = _monitors[0];
        const long monKey = -1;
        if (!_streams.TryGetValue(monKey, out var stream))
        {
            var item = D3D11WgcInterop.CreateForMonitor(mon.HMonitor);
            stream = new CaptureStream(_winrtDevice!, item);
            _streams[monKey] = stream;
        }

        var raw = stream.ReadLatest(_d3dDevice, _d3dContext, _winrtDevice!);
        if (raw is null)
        {
            return new CaptureAttemptResult(null, null, "Waiting for initial monitor capture frame.", null);
        }

        double[] region = [mon.Bounds.X, mon.Bounds.Y, mon.Bounds.Width, mon.Bounds.Height];
        var cropped = BgraFrame.Crop(raw, mon.Bounds.X, mon.Bounds.Y, region) ?? raw;
        BgraFrame.RedactPasswordRects(cropped, region, redactRects);
        var fitted = BgraFrame.FitLongEdge(cropped, BgraFrame.MaxEdge);
        var jpeg = fitted.EncodeJpeg(BgraFrame.JpegQuality);
        var frame = new CapturedFrame(jpeg, fitted.Width, fitted.Height, 1, 1.0, region, null, captureTs, false);
        return new CaptureAttemptResult(frame, null, null, null);
    }

    private CaptureAttemptResult CapturePrivate(TargetBinding? boundTarget, IReadOnlyList<PixelRect>? redactRects, double captureTs)
    {
        if (boundTarget is null || !IsTargetAlive(boundTarget))
        {
            return new CaptureAttemptResult(null, boundTarget, "Private capture held: bound target is missing or exited.", null);
        }

        var visible = ProcessWindowEnumerator.EnumerateVisibleWindows(_excludedHwnds);
        var ordered = ProcessWindowEnumerator.PaintOrderForTarget(visible, boundTarget);
        if (ordered.Count == 0)
        {
            return new CaptureAttemptResult(null, boundTarget, "Private capture held: target app has no visible window on screen.", null);
        }

        // Prune closed target window streams while keeping monitor streams intact.
        var activeHwnds = ordered.Select(w => (long)w.Hwnd).ToHashSet();
        foreach (var k in _streams.Keys.Where(k => k > 0 && !activeHwnds.Contains(k)).ToList())
        {
            _streams[k].Dispose();
            _streams.Remove(k);
        }

        var layers = new List<BgraLayer>();
        var minX = ordered.Min(w => w.Bounds.X);
        var minY = ordered.Min(w => w.Bounds.Y);
        var maxX = ordered.Max(w => w.Bounds.X + w.Bounds.Width);
        var maxY = ordered.Max(w => w.Bounds.Y + w.Bounds.Height);
        double[] region = [minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY)];

        foreach (var win in ordered)
        {
            var (ownerPid, _) = ProcessWindowEnumerator.ResolveWindowOwner(win.Hwnd);
            if (ownerPid != boundTarget.Pid || !IsTargetAlive(boundTarget))
            {
                return new CaptureAttemptResult(null, boundTarget, "Private capture held: window ownership changed.", null);
            }

            if (!_streams.TryGetValue(win.Hwnd, out var stream))
            {
                var item = D3D11WgcInterop.CreateForWindow(win.Hwnd);
                stream = new CaptureStream(_winrtDevice!, item);
                _streams[win.Hwnd] = stream;
            }

            var img = stream.ReadLatest(_d3dDevice, _d3dContext, _winrtDevice!);
            // Re-verify process ownership after reading pixels (fail closed on Store frame handoff).
            var (postPid, _) = ProcessWindowEnumerator.ResolveWindowOwner(win.Hwnd);
            if (img is null || postPid != boundTarget.Pid || !IsTargetAlive(boundTarget))
            {
                _streams.Remove(win.Hwnd, out var bad);
                bad?.Dispose();
                return new CaptureAttemptResult(null, boundTarget, "Private capture held: failed window pixel readback.", null);
            }

            layers.Add(new BgraLayer(img, win.Bounds.X, win.Bounds.Y, win.Bounds));
        }

        var composited = BgraFrame.CompositePrivateLayers(region, layers);
        BgraFrame.RedactPasswordRects(composited, region, redactRects);
        var fitted = BgraFrame.FitLongEdge(composited, BgraFrame.MaxEdge);
        var jpeg = fitted.EncodeJpeg(BgraFrame.JpegQuality);
        var frame = new CapturedFrame(jpeg, fitted.Width, fitted.Height, 1, 1.0, region, layers.Count, captureTs, false);
        return new CaptureAttemptResult(frame, boundTarget, null, null);
    }

    private void EnsureD3dInitialized()
    {
        if (_d3dDevice != 0 && _winrtDevice is not null) return;
        (_d3dDevice, _d3dContext, _winrtDevice) = D3D11WgcInterop.CreateDevice();
    }

    private void RefreshTopology()
    {
        var fresh = DpiCoordinateConverter.EnumerateMonitors();
        if (fresh.Count == 0) return;

        var changed = fresh.Count != _monitors.Count ||
                      fresh.Zip(_monitors).Any(p => p.First.HMonitor != p.Second.HMonitor || p.First.Bounds != p.Second.Bounds);
        if (changed)
        {
            foreach (var k in _streams.Keys.Where(k => k < 0).ToList())
            {
                _streams[k].Dispose();
                _streams.Remove(k);
            }
            _monitors = fresh;
        }
    }

    public void Dispose()
    {
        foreach (var s in _streams.Values) s.Dispose();
        _streams.Clear();
        (_winrtDevice as IDisposable)?.Dispose();
        _winrtDevice = null;
        if (_d3dContext != 0) { Marshal.Release(_d3dContext); _d3dContext = 0; }
        if (_d3dDevice != 0) { Marshal.Release(_d3dDevice); _d3dDevice = 0; }
    }
}
