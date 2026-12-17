using System.ComponentModel;
using System.Windows;

namespace Glider.App;

public partial class HistoryWindow : Window
{
    public HistoryWindow() => InitializeComponent();

    public void SetItems(IEnumerable<string> items)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetItems(items)); return; }
        HistoryList.Items.Clear();
        foreach (var item in items) HistoryList.Items.Add(item);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
