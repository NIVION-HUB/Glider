using System.Windows;
using Glider.Core;

namespace Glider.App;

public partial class DisclosureWindow : Window
{
    public DisclosureWindow(DisclosureReport report)
    {
        InitializeComponent();
        ScopeText.Text = report.CaptureScopeDescription;
        ScreenText.Text = report.ScreenRecipients.Count > 0
            ? string.Join(", ", report.ScreenRecipients)
            : "Stays on this computer (offline / local model)";
        AudioText.Text = report.AudioRecipients.Count > 0
            ? string.Join(", ", report.AudioRecipients)
            : "Stays on this computer (offline / disabled)";
    }

    private void OnAllow(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
