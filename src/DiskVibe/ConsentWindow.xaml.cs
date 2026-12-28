using System.Windows;
using DiskVibe.Core;

namespace DiskVibe;

public partial class ConsentWindow : Window
{
    private const string NotSent = "Prepared Git status, metadata paths and measured sizes are included for listed repositories; remote names and URLs are not sent. No file contents, individual file names, or skipped-path error details are sent.";
    private readonly Func<bool, bool, AnalysisPayload> _build;
    private AnalysisPayload? _previewPayload;
    public AnalysisPayload? ApprovedPayload { get; private set; }

    public ConsentWindow(ScanSnapshot snapshot) : this(snapshot, AnalysisKind.LargestFolders) { }

    /// <summary>Previews the message of an analysis type. <see cref="AnalysisKind.SelectedFolder"/> needs the <paramref name="folder"/> it examines.</summary>
    public ConsentWindow(ScanSnapshot snapshot, AnalysisKind kind, FolderEntry? folder = null, string? question = null)
        : this(snapshot, AnalysisType.Get(kind), folder, question) { }

    private ConsentWindow(ScanSnapshot snapshot, AnalysisType type, FolderEntry? folder, string? question) : this(
        $"Drive: {snapshot.Volume.Root}  |  Scope: {snapshot.Scope}\nSnapshot: {snapshot.CapturedAt:g}  |  {snapshot.Method}",
        folder is null ? $"Analysis: {type.Name}" : $"Analysis: {type.Name}  |  Folder: {folder.Path}",
        $"{type.Examines} {type.Limits} {NotSent}" +
        (question is null ? "" : " Your question is also sent; known profile paths use the same aliases as the scan. Other text is not anonymized."),
        (mask, includeRoot) =>
        {
            var basis = AnalysisPayloadBuilder.Build(snapshot, type.Kind, mask, includeRoot, folder);
            return question is null ? basis : AnalysisPayloadBuilder.FollowUp(basis, "", question);
        },
        // Only the list of largest folders can include the scan root itself.
        offerRoot: type.Kind == AnalysisKind.LargestFolders)
    { }

    /// <summary>Previews the message that asks Copilot to explain a comparison with a saved scan.</summary>
    public ConsentWindow(ScanComparison comparison) : this(
        $"Drive: {comparison.Current.Volume.Root}  |  Scope: {comparison.Current.Scope}\n" +
        $"Saved scan: {comparison.Baseline.CapturedAt.LocalDateTime:g}  |  {comparison.Baseline.Method}\n" +
        $"This scan: {comparison.Current.CapturedAt.LocalDateTime:g}  |  {comparison.Current.Method}",
        "Analysis: What changed since the saved scan",
        $"Up to {ScanComparison.DefaultLargestChanges} folders with the largest size changes between the two scans, both scans' totals, and any warnings about comparing them. " +
        $"The summary checks all saved folders and up to {ScanComparison.NewFolderCandidateLimit} largest current folders not recorded before. " +
        NotSent,
        // A comparison reports the root's change in its totals, so there is no root entry to include.
        (mask, _) => ComparisonPayloadBuilder.Build(comparison, mask), offerRoot: false)
    { }

    private ConsentWindow(string scope, string analysis, string contents, Func<bool, bool, AnalysisPayload> build, bool offerRoot)
    {
        _build = build;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        ScopeLabel.Text = scope;
        AnalysisLabel.Text = analysis;
        ContentsLabel.Text = contents;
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
