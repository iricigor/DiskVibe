using System.Windows;
using DiskVibe.Core;

namespace DiskVibe;

public partial class ConsentWindow : Window
{
    private readonly ScanSnapshot _snapshot;
    private AnalysisPayload? _previewPayload;
    public AnalysisPayload? ApprovedPayload { get; private set; }

    public ConsentWindow(ScanSnapshot snapshot)
    {
        _snapshot = snapshot;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        ScopeLabel.Text = $"Drive: {snapshot.Volume.Root}  |  Scope: {snapshot.Scope}\nSnapshot: {snapshot.CapturedAt:g}  |  {snapshot.Method}";
        UpdatePreview();
    }

    private void PrivacyChanged(object sender, RoutedEventArgs e)
    {
        if (Preview is not null) UpdatePreview();
    }

    private void UpdatePreview()
    {
        _previewPayload = AnalysisPayloadBuilder.Build(_snapshot, MaskProfiles.IsChecked == true, IncludeRoot.IsChecked == true);
        Preview.Text = _previewPayload.Prompt;
        PayloadSize.Text = $"{_previewPayload.FolderCount} folders  |  {_previewPayload.Utf8Bytes:N0} bytes  |  ~{_previewPayload.ApproximateTokens:N0} tokens";
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        // Freeze the already-previewed instance. Never rebuild a payload after consent.
        ApprovedPayload = _previewPayload;
        DialogResult = true;
    }
}
