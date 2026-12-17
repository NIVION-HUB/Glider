using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Glider.Core;
using Glider.Windows;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;
using WpfPen = System.Windows.Media.Pen;
using WpfBrushes = System.Windows.Media.Brushes;

namespace Glider.App;

public partial class CompanionOverlayWindow : Window
{
    private sealed class OverlayVisualElement : FrameworkElement
    {
        private readonly CompanionOverlayWindow _owner;
        public OverlayVisualElement(CompanionOverlayWindow owner) => _owner = owner;
        protected override void OnRender(DrawingContext dc) => _owner.RenderOverlay(dc);
    }

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly OverlayVisualElement _canvas;

    private CompanionVisualState _state = CompanionVisualState.Idle;
    private string _pillText = "";
    private string? _errorMessage;
    private double _micRms;

    private bool _visible = true;
    private bool _followCursor = true;
    private bool _reducedMotion;
    private double _tipDipX = 320;
    private double _tipDipY = 220;
    private bool _tipInitialized;

    // Flight curve state (Working)
    private double _flightStartT;
    private double _flightDuration = 0.25;
    private WpfPoint _flightFrom;
    private WpfPoint _flightTo;
    private WpfPoint _flightCtrl;
    private bool _inFlight;
    private (double X, double Y, double StartT)? _ripple;
    private double? _doneStartT;
    private double? _errorStartT;

    public CompanionOverlayWindow()
    {
        InitializeComponent();
        _canvas = new OverlayVisualElement(this);
        OverlayCanvasHost.Children.Add(_canvas);

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = Math.Max(1, SystemParameters.VirtualScreenWidth);
        Height = Math.Max(1, SystemParameters.VirtualScreenHeight);

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += OnTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        DpiCoordinateConverter.TryExcludeWindowFromCapture(hwnd);
        DpiCoordinateConverter.SetWindowClickThrough(hwnd, true);
        _timer.Start();
    }

    public nint Hwnd => new WindowInteropHelper(this).Handle;

    public void SetPreferences(bool visible, bool followCursor, bool reducedMotion)
    {
        _visible = visible;
        _followCursor = followCursor;
        _reducedMotion = reducedMotion || !SystemParameters.ClientAreaAnimation;
        _canvas.InvalidateVisual();
    }

    public void ApplySnapshot(CompanionSnapshot snap)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplySnapshot(snap));
            return;
        }

        var now = _clock.Elapsed.TotalSeconds;
        var prevState = _state;
        _state = snap.State;
        _pillText = snap.PillText;
        _micRms = snap.MicRms;

        if (_state == CompanionVisualState.Error)
        {
            _errorMessage = snap.ErrorMessage;
            if (prevState != CompanionVisualState.Error) _errorStartT = now;
        }
        else
        {
            _errorMessage = null;
        }

        if (_state == CompanionVisualState.Done && prevState != CompanionVisualState.Done)
        {
            _doneStartT = now;
        }
        else if (_state != CompanionVisualState.Done)
        {
            _doneStartT = null;
        }

        if (_state == CompanionVisualState.Paused)
        {
            _inFlight = false;
        }

        if (snap.TargetX.HasValue && snap.TargetY.HasValue)
        {
            var scale = DpiCoordinateConverter.GetWindowDpiScale(this);
            var (dipX, dipY) = DpiCoordinateConverter.PhysicalToDip(
                snap.TargetX.Value, snap.TargetY.Value, scale, 0, 0, 0, 0);
            StartFlight(dipX - Left, dipY - Top, snap.ClickRipple, now);
        }

        _canvas.InvalidateVisual();
    }

    public void FlyToDip(double localDipX, double localDipY, bool ripple = true)
    {
        StartFlight(localDipX, localDipY, ripple, _clock.Elapsed.TotalSeconds);
    }

    private void StartFlight(double targetLocalX, double targetLocalY, bool ripple, double now)
    {
        _flightFrom = new WpfPoint(_tipDipX, _tipDipY);
        _flightTo = new WpfPoint(targetLocalX, targetLocalY);
        var mx = (_flightFrom.X + _flightTo.X) * 0.5;
        var my = (_flightFrom.Y + _flightTo.Y) * 0.5;
        var dx = _flightTo.X - _flightFrom.X;
        var dy = _flightTo.Y - _flightFrom.Y;
        var arc = Math.Min(65.0, Math.Sqrt(dx * dx + dy * dy) * 0.18);
        _flightCtrl = new WpfPoint(mx, my - arc);
        _flightDuration = _reducedMotion ? 0.01 : 0.26;
        _flightStartT = now;
        _inFlight = true;
        if (ripple)
        {
            _ripple = (targetLocalX, targetLocalY, now + _flightDuration * 0.85);
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_visible) return;
        var now = _clock.Elapsed.TotalSeconds;

        if (_inFlight)
        {
            var u = Math.Clamp((now - _flightStartT) / _flightDuration, 0.0, 1.0);
            // Smooth cubic ease out: 1 - (1 - u)^3
            var k = 1.0 - Math.Pow(1.0 - u, 3);
            var omt = 1.0 - k;
            _tipDipX = omt * omt * _flightFrom.X + 2 * omt * k * _flightCtrl.X + k * k * _flightTo.X;
            _tipDipY = omt * omt * _flightFrom.Y + 2 * omt * k * _flightCtrl.Y + k * k * _flightTo.Y;
            if (u >= 1.0) _inFlight = false;
        }
        else if (_state == CompanionVisualState.Idle && _followCursor && DpiCoordinateConverter.TryGetPhysicalCursorPosition(out var px, out var py))
        {
            var scale = DpiCoordinateConverter.GetWindowDpiScale(this);
            var (dipX, dipY) = DpiCoordinateConverter.PhysicalToDip(px, py, scale);
            var tx = dipX - Left + 18.0;
            var ty = dipY - Top + 16.0;
            if (!_tipInitialized || _reducedMotion)
            {
                _tipDipX = tx;
                _tipDipY = ty;
                _tipInitialized = true;
            }
            else
            {
                _tipDipX += (tx - _tipDipX) * 0.35;
                _tipDipY += (ty - _tipDipY) * 0.35;
            }
        }

        if (_ripple is { } r && now - r.StartT > 0.65)
        {
            _ripple = null;
        }

        _canvas.InvalidateVisual();
    }

    private void RenderOverlay(DrawingContext dc)
    {
        if (!_visible) return;
        var now = _clock.Elapsed.TotalSeconds;

        if (_ripple is { } rip)
        {
            var rk = (now - rip.StartT) / 0.6;
            if (rk is >= 0 and <= 1.0)
            {
                var alpha = (byte)((1.0 - rk) * 180);
                var rad = 14.0 * (0.4 + 1.2 * rk);
                var pen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(alpha, GliderPalette.Teal.R, GliderPalette.Teal.G, GliderPalette.Teal.B)), 2.0);
                dc.DrawEllipse(null, pen, new WpfPoint(rip.X, rip.Y), rad, rad);
            }
        }

        var breath = _reducedMotion ? 0.0 : 0.5 + 0.5 * Math.Sin(2.0 * Math.PI * now / 3.6);
        double? shake = null;
        if (_state == CompanionVisualState.Error && _errorStartT.HasValue && !_reducedMotion)
        {
            var dt = now - _errorStartT.Value;
            if (dt < 0.35)
            {
                shake = 5.5 * Math.Sin(dt * 44.0) * (1.0 - dt / 0.35);
            }
        }

        var doneAge = _doneStartT.HasValue ? now - _doneStartT.Value : (double?)null;
        GliderVectorRenderer.RenderCursor(
            dc,
            _tipDipX,
            _tipDipY,
            28.0,
            _state,
            _micRms,
            now,
            breath,
            doneAge,
            shake);

        // Status or error pill beside cursor when active
        var pillLabel = !string.IsNullOrEmpty(_errorMessage) ? _errorMessage! : _pillText;
        if (_state != CompanionVisualState.Idle && !string.IsNullOrEmpty(pillLabel))
        {
            if (pillLabel.Length > 52) pillLabel = pillLabel[..52] + "...";
            var ft = new FormattedText(
                pillLabel,
                CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                12,
                new SolidColorBrush(GliderPalette.Ink),
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            var pw = Math.Max(92, ft.Width + 28);
            var ph = 24.0;
            var px = _tipDipX - 20;
            var py = _tipDipY + 32;

            var bg = new SolidColorBrush(WpfColor.FromArgb(245, 255, 255, 255));
            var border = new WpfPen(new SolidColorBrush(GliderPalette.Hairline), 1.0);
            dc.DrawRoundedRectangle(bg, border, new Rect(px, py, pw, ph), 12, 12);

            var dotCol = _state switch
            {
                CompanionVisualState.Paused => GliderPalette.Amber,
                CompanionVisualState.Error => GliderPalette.ErrorRed,
                _ => GliderPalette.Teal
            };
            dc.DrawEllipse(new SolidColorBrush(dotCol), null, new WpfPoint(px + 12, py + ph / 2), 3.5, 3.5);
            dc.DrawText(ft, new WpfPoint(px + 20, py + (ph - ft.Height) / 2));
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
