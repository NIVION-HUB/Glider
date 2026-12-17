using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Glider.Core;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace Glider.App;

public partial class PopoverWindow : Window
{
    private readonly DispatcherTimer _nowTimer;
    private readonly Stopwatch _taskWatch = new();
    private bool _userMoved;
    private Rect? _lastPillBounds;

    public bool UserMoved => _userMoved;

    public event Action<string>? AskSubmitted;
    public event Action? MicClicked;
    public event Action? StopClicked;
    public event Action? RetryClicked;
    public event Action<OperatingMode>? ModeChanged;
    public event Action? OpenSettingsRequested;
    public event Action? OpenHistoryRequested;
    public event Action? OpenStatesRequested;
    public event Action? QuitRequested;
    public event Action<bool>? MenuVisibilityChanged;

    public PopoverWindow()
    {
        InitializeComponent();
        DrawHeaderMark();
        _nowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _nowTimer.Tick += (_, _) =>
        {
            var s = (int)_taskWatch.Elapsed.TotalSeconds;
            TaskElapsed.Text = $"{s / 60}:{s % 60:00}";
        };
        SizeChanged += (_, _) =>
        {
            if (!_userMoved && _lastPillBounds is { } pill)
            {
                PositionAbovePill(pill, force: true);
            }
            else
            {
                KeepInsideWorkArea();
            }
        };
        IsVisibleChanged += (_, _) => MenuVisibilityChanged?.Invoke(IsVisible);
        SetMode(OperatingMode.DryRun, driveAllowed: false);
    }

    private void DrawHeaderMark()
    {
        var k = 18.0 / 28.0;
        var path = new Path
        {
            Data = GliderVectorRenderer.CreateOuterWingGeometry(k),
            Fill = new SolidColorBrush(GliderPalette.Teal),
            Stroke = WpfBrushes.White,
            StrokeThickness = 1.2
        };
        HeaderMark.Children.Add(path);
    }

    public void PositionFloatingTopRight(bool force = false) => PositionAbovePill(null, force);

    public void PositionAbovePill(Rect? pillBounds, bool force = false)
    {
        _lastPillBounds = pillBounds;
        if (_userMoved && !force)
        {
            KeepInsideWorkArea();
            return;
        }

        UpdateLayout();
        var work = SystemParameters.WorkArea;
        var w = Math.Max(ActualWidth, Width > 0 ? Width : 360);
        var h = Math.Max(ActualHeight, 400);
        if (pillBounds is { } pill)
        {
            Left = pill.Left + (pill.Width - w) / 2;
            Top = pill.Top - h - 12;
        }
        else
        {
            Left = work.Left + (work.Width - w) / 2;
            Top = work.Bottom - h - 64;
        }
        _userMoved = false;
        KeepInsideWorkArea();
    }

    public void SetShortcutHint(string shortcutDisplay)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetShortcutHint(shortcutDisplay)); return; }
        var text = string.IsNullOrWhiteSpace(shortcutDisplay) ? "Ctrl+Space" : shortcutDisplay;
        ShortcutKeycapText.Text = text;
        MicButton.ToolTip = $"Click to speak or hold {text}";
    }

    private void KeepInsideWorkArea()
    {
        var work = SystemParameters.WorkArea;
        var w = Math.Max(ActualWidth, Width > 0 ? Width : 360);
        var h = Math.Max(ActualHeight, 380);
        Left = Math.Clamp(Left, work.Left + 16, Math.Max(work.Left + 16, work.Right - w - 16));
        Top = Math.Clamp(Top, work.Top + 16, Math.Max(work.Top + 16, work.Bottom - h - 16));
    }

    public void SetConnection(string status, string summary)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetConnection(status, summary));
            return;
        }

        var (col, text) = status switch
        {
            "connected" => (GliderPalette.Teal, "Ready"),
            "connecting" => (GliderPalette.Amber, "Connecting"),
            "unreachable" => (GliderPalette.ErrorRed, "Not reachable"),
            _ => (GliderPalette.Ink3, "Not connected")
        };
        StatusDot.Fill = new SolidColorBrush(col);
        StatusLabel.Text = text;

        if (!string.IsNullOrEmpty(summary) && status != "connected")
        {
            NoteText.Text = summary;
            NoteBanner.Visibility = Visibility.Visible;
        }
        else
        {
            NoteBanner.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrEmpty(summary)) SendingSummary.Text = summary;
        }
    }

    public void SetSendingSummary(string summary)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetSendingSummary(summary)); return; }
        SendingSummary.Text = summary;
    }

    public void SetMode(OperatingMode mode, bool driveAllowed)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetMode(mode, driveAllowed)); return; }

        foreach (var (btn, btnMode) in new[]
        {
            (ModeDryRun, OperatingMode.DryRun),
            (ModeBackground, OperatingMode.Background),
            (ModeDrive, OperatingMode.Drive),
            (ModeGuide, OperatingMode.Guide)
        })
        {
            var selected = btnMode == mode;
            btn.IsEnabled = true;
            var consented = btnMode != OperatingMode.Drive || driveAllowed;
            btn.Background = selected ? WpfBrushes.White : WpfBrushes.Transparent;
            btn.Foreground = new SolidColorBrush(selected ? GliderPalette.Ink : (consented ? GliderPalette.Ink2 : GliderPalette.Ink3));
            btn.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            btn.BorderThickness = selected ? new Thickness(1) : new Thickness(0);
            btn.BorderBrush = new SolidColorBrush(GliderPalette.Hairline);
            btn.Padding = new Thickness(4, 4, 4, 4);
        }

        ModeNoteText.Text = mode switch
        {
            OperatingMode.DryRun => "Shows what it would do. Nothing is clicked.",
            OperatingMode.Background => "Acts in your bound Private app without moving your pointer.",
            OperatingMode.Drive => "Uses real mouse and keyboard; Esc × 2 stops.",
            OperatingMode.Guide => "Explains and points; it never posts OS input.",
            _ => ""
        };
    }

    public void ShowAnswer(string? text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => ShowAnswer(text)); return; }
        AnswerText.Text = text ?? "";
        AnswerSection.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        KeepInsideWorkArea();
    }

    public void ShowTask(string? title)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => ShowTask(title)); return; }
        if (string.IsNullOrWhiteSpace(title))
        {
            TaskSection.Visibility = Visibility.Collapsed;
            _nowTimer.Stop();
            _taskWatch.Reset();
        }
        else
        {
            TaskTitle.Text = title;
            TaskElapsed.Text = "0:00";
            _taskWatch.Restart();
            _nowTimer.Start();
            TaskSection.Visibility = Visibility.Visible;
        }
        KeepInsideWorkArea();
    }

    public void UpdateRecent(IReadOnlyList<string> items)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => UpdateRecent(items)); return; }
        RecentText.Text = items.Count > 0 ? string.Join("\n", items.Take(3)) : "Nothing yet. Ask for something above.";
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            PositionFloatingTopRight(force: true);
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            _userMoved = true;
            DragMove();
        }
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Hide();
    }

    private void OnAskKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SubmitAsk();
    }

    private void SubmitAsk()
    {
        var txt = AskInput.Text.Trim();
        if (string.IsNullOrEmpty(txt)) return;
        AskInput.Clear();
        AskSubmitted?.Invoke(txt);
    }

    public void SetRecording(bool recording)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetRecording(recording)); return; }
        MicButton.ApplyTemplate();
        if (MicButton.Template?.FindName("MicRing", MicButton) is Border ring)
        {
            ring.Background = recording ? new SolidColorBrush(GliderPalette.ErrorRed) : WpfBrushes.Transparent;
            ring.BorderBrush = new SolidColorBrush(recording ? GliderPalette.ErrorRed : GliderPalette.Teal);
            if (ring.Child is TextBlock icon)
            {
                icon.Foreground = recording ? WpfBrushes.White : new SolidColorBrush(GliderPalette.Teal);
            }
        }
        MicButton.ToolTip = recording ? "Listening… click again to send" : "Click to speak or hold Ctrl+Space";
        AskInput.IsEnabled = !recording;
        if (recording)
        {
            SendingSummary.Text = "Listening… speak now, then click mic or release Ctrl+Space";
        }
    }

    private void OnMicClick(object sender, RoutedEventArgs e) => MicClicked?.Invoke();
    private void OnSubmitClick(object sender, RoutedEventArgs e) => SubmitAsk();
    private void OnStopClick(object sender, RoutedEventArgs e) => StopClicked?.Invoke();
    private void OnRetryClick(object sender, RoutedEventArgs e) => RetryClicked?.Invoke();
    private void OnHideClick(object sender, RoutedEventArgs e) => Hide();
    private void OnDismissAnswer(object sender, RoutedEventArgs e) => ShowAnswer(null);
    private void OnCopyAnswer(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(AnswerText.Text)) System.Windows.Clipboard.SetText(AnswerText.Text);
    }

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string tag)
        {
            ModeChanged?.Invoke(OperatingModeExtensions.ParseWire(tag));
        }
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();
    private void OnOpenHistory(object sender, RoutedEventArgs e) => OpenHistoryRequested?.Invoke();
    private void OnOpenStates(object sender, RoutedEventArgs e) => OpenStatesRequested?.Invoke();
    private void OnQuitClick(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();
}
