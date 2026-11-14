using System.Windows;

namespace OpenSteamKitten;

public partial class ManifestFetchProgressWindow : Window
{
    public event EventHandler? CancelRequested;

    public ManifestFetchProgressWindow()
    {
        InitializeComponent();
    }

    public void Report(int done, int total, string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Report(done, total, text));
            return;
        }

        ProgressBar.Maximum = Math.Max(total, 1);
        ProgressBar.Value = Math.Clamp(done, 0, Math.Max(total, 1));
        StatusText.Text = $"[{done}/{total}] {text}";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        CancelButton.Content = "正在取消...";
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }
}
