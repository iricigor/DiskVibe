using System.Windows;
using DiskVibe.Core;

namespace DiskVibe;

public partial class ConsentWindow : Window
{
    private readonly Func<bool, bool, AnalysisPayload> _build;
    private AnalysisPayload? _previewPayload;
    public AnalysisPayload? ApprovedPayload { get; private set; }

    public ConsentWindow(ScanSnapshot snapshot) : this(
        $"Drive: {snapshot.Volume.Root}  |  Scope: {snapshot.Scope}\nSnapshot: {snapshot.CapturedAt:g}  |  {snapshot.Method}",
        "Top 100 folders by recursive size, across this scan scope. No file contents, individual file names, or skipped-path error details are sent.",
        (mask, includeRoot) => AnalysisPayloadBuilder.Build(snapshot, mask, includeRoot), offerRoot: true)
    { }

    /// <summary>Previews the message that asks Copilot to explain a comparison with a saved scan.</summary>
    public ConsentWindow(ScanComparison comparison) : this(
        $"Drive: {comparison.Current.Volume.Root}  |  Scope: {comparison.Current.Scope}\n" +
        $"Saved scan: {comparison.Baseline.CapturedAt.LocalDateTime:g}  |  {comparison.Baseline.Method}\n" +
        $"This scan: {comparison.Current.CapturedAt.LocalDateTime:g}  |  {comparison.Current.Method}",
        $"Up to {ScanComparison.DefaultLargestChanges} folders with the largest size changes between the two scans, both scans' totals, and any warnings about comparing them. " +
        "No file contents, individual file names, or skipped-path error details are sent.",
        (mask, _) => ComparisonPayloadBuilder.Build(comparison, mask), offerRoot: false)
    { }

    private ConsentWindow(string scope, string contents, Func<bool, bool, AnalysisPayload> build, bool offerRoot)
    {
        _build = build;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        ScopeLabel.Text = scope;
        ContentsLabel.Text = contents;
        // A comparison reports the root's change in its totals, so there is no root entry to include.
        if (!offerRoot) IncludeRoot.Visibility = Visibility.Collapsed;
        UpdatePreview();
    }

    private void PrivacyChanged(object sender, RoutedEventArgs e)
    {
        if (Preview is not null) UpdatePreview();
    }

    private void UpdatePreview()
    {
        _previewPayload = _build(MaskProfiles.IsChecked == true, IncludeRoot.IsChecked == true);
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
