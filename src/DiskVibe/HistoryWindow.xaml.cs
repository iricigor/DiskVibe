using System.IO;
using System.Windows;
using System.Windows.Input;
using DiskVibe.Core;

namespace DiskVibe;

/// <summary>Lists saved scans, explains what is kept, and lets the user delete them or pick one to compare with the current scan.</summary>
public partial class HistoryWindow : Window
{
    private readonly ScanHistoryStore _store;
    private readonly ScanSnapshot? _current;
    private readonly string? _currentId;
    private bool _updatingToggle;

    /// <param name="current">The scan shown on the results page, which saved scans of the same drive can be compared with. Null only manages history.</param>
    /// <param name="currentId">The history entry of <paramref name="current"/>, which cannot be compared with itself.</param>
    public HistoryWindow(ScanHistoryStore store, ScanSnapshot? current = null, string? currentId = null)
    {
        _store = store;
        _current = current;
        _currentId = currentId;
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        Explanation.Text = "DiskVibe keeps completed scans on this PC so that later scans can be compared with them. Each saved scan holds the drive's " +
            "name, capacity and free space, when and how it was scanned, its totals and error counts, and the paths and sizes of up to " +
            $"{store.MaxFolders:N0} of its largest folders. No file names or file contents are kept, and history is never uploaded. " +
            "Scans saved by earlier versions with Fast NTFS MFT mode can include the names of protected folders.\n" +
            $"The newest {store.MaxScansPerScope} scans of each drive are kept; older ones are deleted automatically.";
        LocationBox.Text = store.Location;
        CompareButton.Visibility = current is null ? Visibility.Collapsed : Visibility.Visible;
        _updatingToggle = true;
        SaveToggle.IsChecked = store.SaveEnabled;
        _updatingToggle = false;
        UpdateSaveDescription();
        Reload();
        // Offer the previous scan of this drive first, as on the results page.
        if (current is not null && (Rows.FirstOrDefault(r => r.CanCompare && r.Scan.CapturedAt < current.CapturedAt)
            ?? Rows.FirstOrDefault(r => r.CanCompare)) is { } previous)
        {
            ScanList.SelectedItem = previous;
            ScanList.ScrollIntoView(previous);
        }
        // An unfocused list shows its selection in the system's inactive colors, which barely stand out.
        Loaded += (_, _) => ScanList.Focus();
    }

    /// <summary>The saved scan chosen with <b>Compare with this scan</b>.</summary>
    public SavedScanInfo? SelectedScan { get; private set; }
    internal IReadOnlyList<HistoryRow> Rows { get; private set; } = [];

    private bool IsComparable(SavedScanInfo scan) => _current is not null && scan.Id != _currentId
        && ScanHistoryStore.SameScope(scan.Scope, _current.Scope);

    private void Reload()
    {
        var selected = ScanList.SelectedItems.OfType<HistoryRow>().Select(r => r.Scan.Id).ToHashSet();
        try
        {
            Rows = _store.List().Select(scan => new HistoryRow(scan, scan.Id == _currentId, IsComparable(scan), _current is not null)).ToArray();
            long bytes = Rows.Sum(r => r.Scan.FileBytes);
            Summary.Text = Rows.Count == 0 ? "No saved scans."
                : $"{Rows.Count} saved {(Rows.Count == 1 ? "scan" : "scans")}  •  {ByteSize.Format(bytes)} on this PC";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Rows = [];
            Summary.Text = $"Scan history could not be read: {ex.Message}";
        }
        ScanList.ItemsSource = Rows;
        foreach (var row in Rows.Where(r => selected.Contains(r.Scan.Id))) ScanList.SelectedItems.Add(row);
        DeleteAllButton.IsEnabled = Rows.Count > 0;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var selected = ScanList.SelectedItems.OfType<HistoryRow>().ToArray();
        DeleteButton.IsEnabled = selected.Length > 0;
        CompareButton.IsEnabled = selected is [{ CanCompare: true }];
        CompareButton.ToolTip = selected is [{ CanCompare: true } row] ? $"Compare the current results with the scan from {row.Captured}"
            : _current is null ? null : $"Select one other scan of {HistoryRow.DriveName(_current.Volume.Label, _current.Volume.Root, _current.Scope)} to compare";
    }

    private void UpdateSaveDescription() => SaveDescription.Text = SaveToggle.IsChecked == true
        ? "Completed scans are saved automatically; incomplete ones are marked. Cancelled or failed scans are never saved."
        : "New scans are not saved. Scans that are already saved stay until you delete them.";

    private void SaveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingToggle) return;
        bool enabled = SaveToggle.IsChecked == true;
        try { _store.SaveEnabled = enabled; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _updatingToggle = true;
            SaveToggle.IsChecked = !enabled;
            _updatingToggle = false;
            Summary.Text = $"The setting could not be saved: {ex.Message}";
        }
        UpdateSaveDescription();
    }

    private void ScanList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateButtons();

    private void ScanList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && MainWindow.FindRow(source)) Compare_Click(sender, e);
    }

    private void ScanList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && DeleteButton.IsEnabled) { Delete_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Enter && CompareButton.IsEnabled) { Compare_Click(sender, e); e.Handled = true; }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var selected = ScanList.SelectedItems.OfType<HistoryRow>().ToArray();
        var failures = new List<string>();
        foreach (var row in selected)
        {
            try { _store.Delete(row.Scan); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures.Add(ex.Message); }
        }
        Reload();
        if (failures.Count > 0) Summary.Text = $"{failures.Count} saved {(failures.Count == 1 ? "scan" : "scans")} could not be deleted: {failures[0]}";
    }

    private void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        if (Rows.Count == 0 || MessageBox.Show(this,
            $"Delete all {Rows.Count} saved {(Rows.Count == 1 ? "scan" : "scans")} from this PC? This cannot be undone. Results that are open stay available until you scan again or close DiskVibe.",
            "Delete scan history", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        string? failure = null;
        try { _store.DeleteAll(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure = ex.Message; }
        Reload();
        if (failure is not null || Rows.Count > 0)
            Summary.Text = $"Some saved scans could not be deleted{(failure is null ? " because they are in use" : $": {failure}")}. Try again in a moment.";
    }

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (ScanList.SelectedItems.OfType<HistoryRow>().ToArray() is not [{ CanCompare: true } row]) return;
        SelectedScan = row.Scan;
        DialogResult = true;
    }
}

public sealed record HistoryRow(SavedScanInfo Scan, bool IsCurrent, bool CanCompare, bool ComparisonMode = false)
{
    public bool ComparisonUnavailable => ComparisonMode && !CanCompare;
    public string? ComparisonHint => !ComparisonUnavailable ? null : IsCurrent
        ? "These are the open results. Select another scan of the same drive to compare."
        : "Only scans of the currently scanned drive and scope can be compared. This entry can still be deleted.";
    public string Drive => DriveName(Scan.VolumeLabel, Scan.VolumeRoot, Scan.Scope) + (IsCurrent ? "  •  the open results" : "");
    public string Captured => Scan.CapturedAt.LocalDateTime.ToString("g");
    public string Method => Scan.Method.Contains("MFT", StringComparison.OrdinalIgnoreCase) ? "Fast NTFS MFT"
        : Scan.Method.StartsWith("Standard", StringComparison.OrdinalIgnoreCase) ? "Standard" : Scan.Method;
    public string Found => ByteSize.Format(Scan.MeasuredBytes);
    public string Used => ByteSize.Format(Scan.UsedBytes);
    public string Status => !Scan.IsIncomplete ? "Complete"
        : Scan.ErrorCount > 0 ? $"Incomplete ({Scan.ErrorCount:N0} {(Scan.ErrorCount == 1 ? "error" : "errors")})" : "Incomplete";
    public string Folders => Scan.AllFoldersRecorded ? $"All {Scan.RecordedFolders:N0}" : $"{Scan.RecordedFolders:N0} largest of {Scan.FolderCount:N0}";

    /// <summary>Matches the drive names on This PC, adding the scope when only part of a drive was scanned.</summary>
    public static string DriveName(string label, string root, string scope) =>
        $"{(string.IsNullOrWhiteSpace(label) ? "Local disk" : label)} ({root.TrimEnd('\\')})"
        + (ScanHistoryStore.SameScope(scope, root) ? "" : $"  •  {scope}");
}
