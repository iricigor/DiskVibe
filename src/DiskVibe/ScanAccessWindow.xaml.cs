using System.Windows;

namespace DiskVibe;

public partial class ScanAccessWindow : Window
{
    public ScanAccessWindow(bool isElevated)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        AccessLabel.Text = $"Current access: {(isElevated ? "Administrator" : "Standard user")}";
        if (isElevated)
        {
            RestartNotice.Visibility = Visibility.Collapsed;
            RestartButton.Visibility = Visibility.Collapsed;
            KeepStandardButton.Content = "Close";
        }
    }

    private void Restart_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
