using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Glider.Core;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace Glider.App;

public partial class PillWindow : Window
{
    private bool _userMoved;
    private bool _recording;
    private bool _menuVisible;
    private string _shortcutHint = "Ctrl+Space";

    public event Action? ToggleMenuRequested;
    public event Action? MicClicked;

    public PillWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            DrawPillMark();
            PositionBottomCenter(force: true);
        };
        SizeChanged += (_, _) =>
        {
            if (!_userMoved) PositionBottomCenter(force: false);
            else KeepInsideWorkArea();
        };
    }

    private void DrawPillMark()
    {
        ToggleMenuButton.ApplyTemplate();
        if (ToggleMenuButton.Template?.FindName("PillMark", ToggleMenuButton) is Canvas mark && mark.Children.Count == 0)
        {
            var k = 16.0 / 28.0;
            mark.Children.Add(new Path
            {
                Data = GliderVectorRenderer.CreateOuterWingGeometry(k),
                Fill = new SolidColorBrush(GliderPalette.Teal),
                Stroke = WpfBrushes.White,
                StrokeThickness = 1.0
            });
        }
    }

    public void PositionBottomCenter(bool force = false)
    {
        if (_userMoved && !force)
        {
            KeepInsideWorkArea();
            return;
        }

        UpdateLayout();
        var work = SystemParameters.WorkArea;
        var w = Math.Max(ActualWidth, 170);
        var h = Math.Max(ActualHeight, 38);
        Left = work.Left + Math.Max(8, (work.Width - w) / 2);
        Top = work.Bottom - h - 14;
        _userMoved = false;
    }

    private void KeepInsideWorkArea()
    {
        var work = SystemParameters.WorkArea;
        var w = Math.Max(ActualWidth, 160);
        var h = Math.Max(ActualHeight, 36);
        Left = Math.Clamp(Left, work.Left + 8, Math.Max(work.Left + 8, work.Right - w - 8));
        Top = Math.Clamp(Top, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - h - 8));
    }

    public Rect GetCurrentBounds() => new(Left, Top, Math.Max(ActualWidth, 170), Math.Max(ActualHeight, 38));

    public void SetMenuVisible(bool visible)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetMenuVisible(visible)); return; }
        _menuVisible = visible;
        ChevronButton.ApplyTemplate();
        if (ChevronButton.Template?.FindName("ChevronText", ChevronButton) is TextBlock chev)
        {
            chev.Text = visible ? "▾" : "▴";
        }
    }

    public void SetShortcutHint(string shortcutDisplay)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetShortcutHint(shortcutDisplay)); return; }
        _shortcutHint = string.IsNullOrWhiteSpace(shortcutDisplay) ? "Ctrl+Space" : shortcutDisplay;
        if (!_recording && PillLabel.Text.StartsWith("Glider", StringComparison.Ordinal))
        {
            PillMicButton.ToolTip = $"Click to speak or hold {_shortcutHint}";
        }
    }

    public void ApplyCompanionSnapshot(CompanionSnapshot snap)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => ApplyCompanionSnapshot(snap)); return; }

        var dotColor = snap.State switch
        {
            CompanionVisualState.Error => GliderPalette.ErrorRed,
            CompanionVisualState.Paused => GliderPalette.Amber,
            CompanionVisualState.Thinking or CompanionVisualState.Working or CompanionVisualState.Listening or CompanionVisualState.Done => GliderPalette.BrightTeal,
            _ => GliderPalette.Teal
        };

        ToggleMenuButton.ApplyTemplate();
        if (ToggleMenuButton.Template?.FindName("PillDot", ToggleMenuButton) is Ellipse dot)
        {
            dot.Fill = new SolidColorBrush(dotColor);
        }

        if (snap.State == CompanionVisualState.Listening || _recording)
        {
            WavePanel.Visibility = Visibility.Visible;
            PillLabel.Text = "Listening";
            UpdateWaveBars(snap.MicRms);
        }
        else
        {
            WavePanel.Visibility = Visibility.Collapsed;
            PillLabel.Text = snap.State switch
            {
                CompanionVisualState.Thinking => "Thinking…",
                CompanionVisualState.Working => "Working…",
                CompanionVisualState.Paused => "Paused",
                CompanionVisualState.Error => "Error",
                CompanionVisualState.Done => "Done",
                _ => "Glider"
            };
        }
    }

    public void SetRecording(bool recording)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetRecording(recording)); return; }
        _recording = recording;
        WavePanel.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        PillMicButton.ApplyTemplate();
        if (PillMicButton.Template?.FindName("PillMicRing", PillMicButton) is Border ring)
        {
            ring.Background = new SolidColorBrush(recording ? GliderPalette.ErrorRed : WpfColor.FromRgb(0x1D, 0x27, 0x2B));
            ring.BorderBrush = new SolidColorBrush(recording ? GliderPalette.ErrorRed : GliderPalette.Teal);
            if (ring.Child is TextBlock glyph)
            {
                glyph.Foreground = recording ? WpfBrushes.White : new SolidColorBrush(GliderPalette.BrightTeal);
            }
        }
        if (!recording)
        {
            PillLabel.Text = "Glider";
        }
        CapsuleBorder.BorderBrush = new SolidColorBrush(recording ? GliderPalette.Teal : WpfColor.FromRgb(0x33, 0x43, 0x4A));
    }

    private void UpdateWaveBars(double rms)
    {
        var level = Math.Clamp(rms, 0.05, 1.0);
        double[] weights = [0.42, 0.72, 0.92, 1.0, 0.88, 0.68, 0.45];
        System.Windows.Shapes.Rectangle[] bars = [Bar0, Bar1, Bar2, Bar3, Bar4, Bar5, Bar6];
        for (var i = 0; i < bars.Length; i++)
        {
            bars[i].Height = 4.0 + level * 16.0 * weights[i];
        }
    }

    private void OnPillMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            PositionBottomCenter(force: true);
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            _userMoved = true;
            DragMove();
        }
    }

    private void OnToggleMenuClick(object sender, RoutedEventArgs e) => ToggleMenuRequested?.Invoke();
    private void OnPillMicClick(object sender, RoutedEventArgs e) => MicClicked?.Invoke();
}
