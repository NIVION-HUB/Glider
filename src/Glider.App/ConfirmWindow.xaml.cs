using System.Windows;
using System.Windows.Threading;
using Glider.Core;

namespace Glider.App;

public partial class ConfirmWindow : Window
{
    private readonly DispatcherTimer _timer;
    private int _remainingSeconds;

    public ConfirmWindow(ConfirmationPromptState prompt)
    {
        InitializeComponent();
        SummaryText.Text = prompt.Summary;
        _remainingSeconds = Math.Max(1, (int)Math.Ceiling(prompt.CountdownS));
        UpdateCountdownLabel();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _remainingSeconds--;
            if (_remainingSeconds <= 0)
            {
                _timer.Stop();
                DialogResult = false; // Timeout always denies cleanly.
                Close();
                return;
            }
            UpdateCountdownLabel();
        };
        _timer.Start();
    }

    private void UpdateCountdownLabel() =>
        CountdownText.Text = $"Auto-cancels in {_remainingSeconds} s (timeout denies).";

    private void OnApprove(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = true;
        Close();
    }

    private void OnDeny(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = false;
        Close();
    }
}
