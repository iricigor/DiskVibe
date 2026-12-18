using System.Windows;
using DiskVibe.Core;

namespace DiskVibe;

public partial class ConsentWindow : Window
{
    private readonly ScanSnapshot _snapshot;
    private readonly AnalysisKind _kind;
    private readonly FolderEntry? _folder;
    private AnalysisPayload? _previewPayload;
    public AnalysisPayload? ApprovedPayload { get; private set; }

    public ConsentWindow(ScanSnapshot snapshot) : this(snapshot, AnalysisKind.LargestFolders) { }

    public ConsentWindow(ScanSnapshot snapshot, AnalysisKind kind, FolderEntry? folder = null)
    {
        _snapshot = snapshot;
        _kind = kind;
        _folder = folder;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        ScopeLabel.Text = $"Drive: {snapshot.Volume.Root}  |  Scope: {snapshot.Scope}\nSnapshot: {snapshot.CapturedAt:g}  |  {snapshot.Method}";
        var type = AnalysisType.Get(kind);
        AnalysisLabel.Text = folder is null ? $"Analysis: {type.Name}" : $"Analysis: {type.Name}  |  Folder: {folder.Path}";
        AnalysisDetails.Text = $"{type.Examines} {type.Limits} No file contents, individual file names, or skipped-path error details are sent.";
        // Only the Largest folders list can include the scan root itself.
        IncludeRoot.Visibility = kind == AnalysisKind.LargestFolders ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreview();
    }

    private void PrivacyChanged(object sender, RoutedEventArgs e)
    {
        if (Preview is not null) UpdatePreview();
    }

    private void UpdatePreview()
    {
        _previewPayload = AnalysisPayloadBuilder.Build(_snapshot, _kind, MaskProfiles.IsChecked == true, IncludeRoot.IsChecked == true, _folder);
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
