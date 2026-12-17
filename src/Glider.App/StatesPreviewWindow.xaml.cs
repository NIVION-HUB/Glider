using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Glider.Core;
using WpfBrushes = System.Windows.Media.Brushes;

namespace Glider.App;

public partial class StatesPreviewWindow : Window
{
    private sealed class StateBadgeElement : FrameworkElement
    {
        private readonly CompanionVisualState _state;
        private readonly Stopwatch _clock;
        public StateBadgeElement(CompanionVisualState state, Stopwatch clock)
        {
            _state = state;
            _clock = clock;
            Width = 34;
            Height = 34;
        }
        protected override void OnRender(DrawingContext dc)
        {
            GliderVectorRenderer.RenderCursor(dc, 6, 6, 26, _state, 0.55, _clock.Elapsed.TotalSeconds, 0.3, 0.25, 0);
        }
    }

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<StateBadgeElement> _badges = [];
    private readonly DispatcherTimer _timer;

    public event Action? TestFlightRequested;

    public StatesPreviewWindow()
    {
        InitializeComponent();
        var states = new[]
        {
            (CompanionVisualState.Idle, "Idle"),
            (CompanionVisualState.Listening, "Listening"),
            (CompanionVisualState.Thinking, "Thinking"),
            (CompanionVisualState.Working, "Working"),
            (CompanionVisualState.Paused, "Paused"),
            (CompanionVisualState.Error, "Error"),
            (CompanionVisualState.Done, "Done")
        };

        foreach (var (st, name) in states)
        {
            var isWorking = st == CompanionVisualState.Working;
            var card = new Border
            {
                Background = isWorking ? WpfBrushes.White : new SolidColorBrush(GliderPalette.SurfaceSunken),
                BorderBrush = new SolidColorBrush(isWorking ? GliderPalette.Teal : GliderPalette.Hairline),
                BorderThickness = new Thickness(isWorking ? 1.5 : 1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new StateBadgeElement(st, _clock) { Margin = new Thickness(0, 0, 12, 0) };
            _badges.Add(badge);
            grid.Children.Add(badge);

            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(textCol, 1);
            textCol.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(GliderPalette.Ink)
            });
            textCol.Children.Add(new TextBlock
            {
                Text = CompanionStateMachine.GetLegendCaption(st),
                FontSize = 12,
                Foreground = new SolidColorBrush(GliderPalette.Ink2)
            });
            grid.Children.Add(textCol);

            card.Child = grid;
            RowsHost.Children.Add(card);
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => { foreach (var b in _badges) b.InvalidateVisual(); };
        _timer.Start();
    }

    private void OnTestFlight(object sender, RoutedEventArgs e) => TestFlightRequested?.Invoke();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
