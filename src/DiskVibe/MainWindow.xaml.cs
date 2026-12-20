using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DiskVibe.Core;

namespace DiskVibe;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private VolumeInfo? _selectedDrive;
    private ScanSnapshot? _snapshot;
    private FolderEntry? _currentFolder;
    private Dictionary<FolderEntry, FolderEntry[]> _children = [];
    private CancellationTokenSource? _scanCancellation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ScanThroughput _throughput = new();
    private readonly Stopwatch _throughputClock = new();
    private readonly DispatcherTimer _throughputTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ScanProgress? _scanProgress;
    private string? _throughputHint;
    private bool _isScanning, _isRefreshing;
    private bool _preferFastMode = true;
    private bool _showDrives = true;
    private readonly bool _isElevated = IsAdministrator();
    private string _search = "", _scanStatus = "Ready when you are.", _scanDetail = "Choose a drive and start a local, read-only scan.";
    private string _notice = "", _scanNotice = "";
    private VolumeInfo? _pressedDrive;
    private readonly ScanHistoryStore _history;
    private readonly string _performanceSettingsPath;
    private SavedScanInfo? _savedScan, _previousScan;
    private ScanComparison? _comparison;
    private ScanComparison? _cachedComparison;
    private CancellationTokenSource? _comparisonCancellation;
    private int _comparisonRequest;
    private bool _loadingComparison;
    private string _historyText = "", _comparisonDetail = "", _comparisonWarnings = "";
    private string? _historyError;

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<VolumeInfo> Drives { get; } = [];
    /// <summary>Optional local disk-activity monitor, offered on This PC and kept available during scans.</summary>
    public DiskActivityMonitor Activity { get; }
    public bool MonitorPerformance
    {
        get => Activity.IsRunning;
        set
        {
            if (value == Activity.IsRunning) return;
            if (value) Activity.Start();
            else Activity.Stop();
            Notify();
            try { new PerformanceSettings(value).Save(_performanceSettingsPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Notice = $"Monitoring changed, but its startup preference could not be saved: {ex.Message}";
            }
        }
    }
    public ICollectionView DriveView { get; }
    public IReadOnlyList<FolderRow> Rows { get; private set; } = [];
    public string MaximizeGlyph => WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    public string MaximizeLabel => WindowState == WindowState.Maximized ? "Restore" : "Maximize";

    /// <summary>True for the This PC drive page; false for the scan results page.</summary>
    public bool ShowDrives
    {
        get => _showDrives;
        private set { if (_showDrives == value) return; _showDrives = value; Notify(); }
    }
    public bool CanLeaveResults => !IsScanning;
    public bool CanViewResults => !IsScanning && _snapshot is { } scan && SelectedDrive is { } drive
        && string.Equals(drive.Root, scan.Volume.Root, StringComparison.OrdinalIgnoreCase);
    public string ResultsTitle => (_snapshot?.Volume ?? SelectedDrive)?.DisplayName ?? "Drive";
    public string ScanHint => "Read-only scan. No files are opened for content, uploaded, or modified.";
    public string TotalFreeText => Drives.Count == 0 ? "No drives ready" : ByteSize.Format(Drives.Sum(d => d.FreeBytes));
    public string TotalCapacityText => Drives.Count == 0 ? ""
        : $"free of {ByteSize.Format(Drives.Sum(d => d.TotalBytes))} across {Drives.Count} {(Drives.Count == 1 ? "drive" : "drives")}";
    /// <summary>Card columns: the largest file-system group, but at least two so a lone drive is not stretched full width.</summary>
    public int DriveColumns => Math.Max(2, Drives.GroupBy(d => d.FileSystem).Select(g => g.Count()).DefaultIfEmpty(0).Max());
    public bool IsLightTheme
    {
        get => ((App)Application.Current).IsLightTheme;
        set
        {
            ((App)Application.Current).SetTheme(value);
            Notify();
            Notify(nameof(ThemeIcon));
            Notify(nameof(ThemeAction));
        }
    }
    public string ThemeIcon => IsLightTheme ? "\uE708" : "\uE706";
    public string ThemeAction => IsLightTheme ? "Switch to dark mode" : "Switch to light mode";
    /// <summary>The user's preference. Fast scanning applies only when elevated and the drive is a whole local NTFS volume.</summary>
    public bool PreferFastMode
    {
        get => _preferFastMode && _isElevated;
        set { _preferFastMode = value; Notify(); Notify(nameof(FastMode)); Notify(nameof(FastModeReadiness)); }
    }
    public bool FastMode
    {
        get => _preferFastMode && CanUseFastMode;
        set { _preferFastMode = value; Notify(); Notify(nameof(PreferFastMode)); Notify(nameof(FastModeReadiness)); }
    }
    public bool CanUseFastMode => _isElevated && SelectedDrive is { SupportsMft: true };
    public bool CanChooseFastMode => CanChooseDrive && _isElevated;
    public bool ShowAdminBanner => !_isElevated && Drives.Any(d => d.SupportsMft);
    public string FastModeReadiness => !_isElevated ? "Needs administrator access. Until then, drives are scanned in Standard mode."
        : _preferFastMode ? "Used for local NTFS drives; other drives use Standard mode. Reads protected folder metadata."
        : "Off. All drives are scanned in Standard mode.";
    public bool IsScanning { get => _isScanning; private set { _isScanning = value; NotifyState(); } }
    public bool CanChooseDrive => !IsScanning && !_isRefreshing;
    public bool CanScan => CanChooseDrive && SelectedDrive is not null;
    public bool HasSnapshot => _snapshot is not null;
    public bool CanGoUp => _currentFolder?.Parent is not null;
    public string CurrentPath => _currentFolder?.Path ?? "Your drive, at a glance";
    public string MapHint => IsScanning ? "Reading your drive...\nThe space map appears when the scan completes."
        : _currentFolder is null ? "No results to show.\nScan again, or go back to This PC."
        : _currentFolder.RecursiveBytes == 0 ? "No readable file bytes in this folder." : "";
    private VolumeInfo? DisplayVolume => _snapshot?.Volume ?? SelectedDrive;
    public VolumeInfo? ResultsVolume => DisplayVolume;
    public string VolumeSummary => DisplayVolume is { } drive
        ? $"{ByteSize.Format(drive.UsedBytes)} used  •  {ByteSize.Format(drive.FreeBytes)} free  •  {ByteSize.Format(drive.TotalBytes)} total" : "";
    public string ScanStatus { get => _scanStatus; private set { _scanStatus = value; Notify(); } }
    public string ScanDetail { get => _scanDetail; private set { _scanDetail = value; Notify(); Notify(nameof(ScanDetailToolTip)); } }
    /// <summary>The full progress line, plus what the live speed counts while a scan runs.</summary>
    public string ScanDetailToolTip => _throughputHint is null ? ScanDetail : $"{ScanDetail}\n\n{_throughputHint}";
    public string Notice { get => _notice; private set { _notice = value; Notify(); } }
    /// <summary>Warnings about the scan shown on the results page only.</summary>
    public string ScanNotice { get => _scanNotice; private set { _scanNotice = value; Notify(); } }
    /// <summary>The scan history and comparison bar on the results page.</summary>
    public bool ShowHistoryBar => HasSnapshot;
    public bool IsComparing => _comparison is not null;
    public bool CanCompare => HasSnapshot && !IsScanning && !_loadingComparison;
    public bool CanCompareWithPrevious => CanCompare && _previousScan is not null;
    public string PreviousScanHint => _previousScan is { } previous
        ? $"Compare with the scan from {previous.CapturedAt.LocalDateTime:g}" : "No earlier saved scan of this drive yet";
    public string HistoryText { get => _historyText; private set { _historyText = value; Notify(); } }
    public string ComparisonDetail { get => _comparisonDetail; private set { _comparisonDetail = value; Notify(); } }
    public string ComparisonWarnings { get => _comparisonWarnings; private set { _comparisonWarnings = value; Notify(); } }
    internal ScanComparison? Comparison => _comparison;
    internal SavedScanInfo? SavedScan => _savedScan;
    public string Search
    {
        get => _search;
        set { _search = value; Notify(); RefreshRows(); }
    }

    public VolumeInfo? SelectedDrive
    {
        get => _selectedDrive;
        set
        {
            if (_selectedDrive == value) return;
            _selectedDrive = value;
            // Browsing drive cards keeps the latest results; only starting a new scan replaces them.
            Notify(nameof(SelectedDrive));
            NotifyState();
        }
    }

    public MainWindow() : this(refreshDrives: true) { }

    internal MainWindow(bool refreshDrives = true,
        ScanHistoryStore? history = null, Func<IDiskActivitySource>? activitySource = null, string? performanceSettingsPath = null)
    {
        _history = history ?? new ScanHistoryStore(ScanHistoryStore.DefaultLocation);
        _performanceSettingsPath = performanceSettingsPath ?? PerformanceSettings.DefaultPath;
        Activity = new DiskActivityMonitor(activitySource ?? (() => new WindowsDiskActivitySource()), () => Drives);
        InitializeComponent();
        DriveView = CollectionViewSource.GetDefaultView(Drives);
        DriveView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(VolumeInfo.FileSystem)));
        DriveView.SortDescriptions.Add(new SortDescription(nameof(VolumeInfo.FileSystemOrder), ListSortDirection.Ascending));
        DriveView.SortDescriptions.Add(new SortDescription(nameof(VolumeInfo.FileSystem), ListSortDirection.Ascending));
        DriveView.SortDescriptions.Add(new SortDescription(nameof(VolumeInfo.Root), ListSortDirection.Ascending));
        Drives.CollectionChanged += (_, _) =>
        {
            foreach (var name in new[] { nameof(TotalFreeText), nameof(TotalCapacityText), nameof(DriveColumns), nameof(ShowAdminBanner) }) Notify(name);
        };
        _throughputTimer.Tick += (_, _) =>
        {
            _throughput.Update(_throughputClock.Elapsed);
            ShowScanDetail();
        };
        DataContext = this;
        try
        {
            if (PerformanceSettings.Load(_performanceSettingsPath).MonitorPerformance)
            {
                Activity.Start();
                Notify(nameof(MonitorPerformance));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Notice = $"The monitoring startup preference could not be read: {ex.Message}. Monitoring is off.";
        }
        Map.FolderClicked += Navigate;
        if (refreshDrives) Loaded += async (_, _) => await RefreshDrivesAsync();
        Closing += (_, _) =>
        {
            _lifetime.Cancel();
            _scanCancellation?.Cancel();
            _comparisonCancellation?.Cancel();
            Activity.Dispose();
        };
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    private void NotifyState()
    {
        foreach (var name in new[] { nameof(IsScanning), nameof(CanChooseDrive), nameof(CanScan), nameof(HasSnapshot), nameof(CanGoUp), nameof(CurrentPath), nameof(MapHint), nameof(CanUseFastMode), nameof(CanChooseFastMode), nameof(FastMode), nameof(PreferFastMode), nameof(FastModeReadiness),
            nameof(CanLeaveResults), nameof(CanViewResults), nameof(ResultsTitle), nameof(ResultsVolume), nameof(VolumeSummary) }) Notify(name);
        NotifyComparisonState();
    }

    private void NotifyComparisonState()
    {
        foreach (var name in new[] { nameof(ShowHistoryBar), nameof(IsComparing), nameof(CanCompare), nameof(CanCompareWithPrevious),
            nameof(PreviousScanHint) }) Notify(name);
    }

    private void ClearSnapshot()
    {
        _snapshot = null;
        _currentFolder = null;
        _children.Clear();
        Rows = [];
        Notify(nameof(Rows));
        Map.SetTiles([]);
        ScanNotice = "";
        ResetHistory();
        NotifyState();
    }

    private async Task RefreshDrivesAsync()
    {
        if (!CanChooseDrive) return;
        _isRefreshing = true;
        NotifyState();
        Notice = "";
        var oldRoot = SelectedDrive?.Root;
        try
        {
            var result = await Task.Run(() =>
            {
                var drives = new List<VolumeInfo>();
                var unavailable = new List<string>();
                foreach (var drive in DriveInfo.GetDrives())
                {
                    _lifetime.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (!drive.IsReady) { unavailable.Add($"{drive.Name} is not ready"); continue; }
                        drives.Add(Describe(drive));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { unavailable.Add($"{drive.Name}: {ex.Message}"); }
                }
                return (drives, unavailable);
            }, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            Drives.Clear();
            foreach (var drive in result.drives) Drives.Add(drive);
            SelectedDrive = Drives.FirstOrDefault(d => d.Root == oldRoot) ?? Drives.FirstOrDefault();
            Notice = string.Join("  |  ", result.unavailable);
            if (Drives.Count == 0) Notice = "No readable drives are ready. Connect or unlock a drive, then select Refresh.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (IOException ex) { Notice = $"Could not read the drive list: {ex.Message}"; }
        finally { _isRefreshing = false; NotifyState(); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshDrivesAsync();

    private async void Scan_Click(object sender, RoutedEventArgs e) => await StartScanAsync();

    internal async Task StartScanAsync()
    {
        if (!CanScan || SelectedDrive is not { } selected) return;
        bool fast = FastMode;
        ScanSnapshot? completed = null;
        string outcome = "Failed";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanCancellation = cts;
        // Claim the scan slot before awaiting anything, so repeated clicks cannot start parallel scans.
        IsScanning = true;
        ShowDrives = false;
        Activity.BeginScan(selected.Root, fast ? "Fast NTFS MFT scan" : "Standard enumeration (2 workers)");
        try
        {
            ClearSnapshot();
            ScanStatus = "Reading your drive...";
            ScanDetail = fast ? "Reading raw NTFS MFT records in large batches. No directory traversal or USN journal is required."
                : "Enumerating folder metadata. Progress is indeterminate because the file count is not known in advance.";
            cts.Token.ThrowIfCancellationRequested();
            var progress = new Progress<ScanProgress>(p =>
            {
                if (!ReferenceEquals(_scanCancellation, cts) || !IsScanning || cts.IsCancellationRequested) return;
                _throughput.Report(p, _throughputClock.Elapsed);
                ShowScanProgress(p);
            });
            var volume = await Task.Run(() => Describe(new DriveInfo(selected.Root)), cts.Token);
            StartThroughput(fast);
            var snapshot = await new DiskScanner().ScanAsync(volume, volume.Root, fast, progress, cts.Token);
            // Counting is over, so the speed is removed while the results are prepared.
            StopThroughput();
            var children = await Task.Run(() => snapshot.Folders.Where(f => f.Parent is not null)
                .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.RecursiveBytes).ToArray()), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            PresentSnapshot(snapshot, children);
            completed = snapshot;
            outcome = "Completed";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            outcome = "Cancelled";
            ScanStatus = "Scan cancelled. No files changed.";
            ScanDetail = "Partial results were discarded. Start a new scan whenever you are ready.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException or UnauthorizedAccessException
            or System.Security.SecurityException or PlatformNotSupportedException)
        {
            ScanStatus = "The drive could not be scanned.";
            ScanDetail = fast ? "Fast MFT scan did not complete. Turn off Fast NTFS MFT scan on This PC to scan with normal filesystem access; no automatic fallback was performed."
                : "Reconnect or unlock the drive, check permissions, and retry.";
            ScanNotice = ex.Message;
        }
        finally
        {
            // Forget the progress first, so stopping keeps the completion, cancellation or failure text.
            _scanProgress = null;
            StopThroughput();
            _scanCancellation = null;
            IsScanning = false;
            Activity.EndScan(outcome, completed?.Elapsed);
        }
        if (completed is not null && !cts.IsCancellationRequested) await RememberScanAsync(completed);
    }

    private static string Count(long count, string singular, string? plural = null) => $"{count:N0} {(count == 1 ? singular : plural ?? singular + "s")}";

    private void ShowScanProgress(ScanProgress progress)
    {
        _scanProgress = progress;
        ScanStatus = $"{progress.Phase}  /  {Count(progress.Folders, "folder")}  /  {Count(progress.Files, "file")}";
        ShowScanDetail();
    }

    /// <summary>Shows the latest progress details, with the live speed next to the elapsed time once it is measured.</summary>
    private void ShowScanDetail()
    {
        if (_scanProgress is not { } p) return;
        string speed = _throughput.FoldersPerSecond is null ? "" : $"  /  {_throughput.Text}";
        ScanDetail = $"{ByteSize.Format(p.Bytes)} logical bytes accounted  /  {p.Elapsed:mm\\:ss} elapsed{speed}  /  {Count(p.ReparseSkipped, "reparse record")} skipped  /  {Count(p.Errors, "error")}";
    }

    /// <summary>Starts measuring the speed of a new scan, updated every second.</summary>
    private void StartThroughput(bool fast)
    {
        _throughput.Reset();
        _throughputHint = fast
            ? "Speed: folder records read from the MFT per second, updated every second. Resolving folder paths afterwards shows no speed."
            : "Speed: folders discovered per second, updated every second.";
        Notify(nameof(ScanDetailToolTip));
        _throughputClock.Restart();
        _throughputTimer.Start();
    }

    /// <summary>Stops live speed updates and removes the speed from a progress line that is still shown.</summary>
    private void StopThroughput()
    {
        _throughputTimer.Stop();
        _throughput.Reset();
        _throughputHint = null;
        Notify(nameof(ScanDetailToolTip));
        ShowScanDetail();
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e)
    {
        _scanCancellation?.Cancel();
        StopThroughput();
        ScanStatus = "Cancelling scan...";
    }

    internal void PresentSnapshot(ScanSnapshot snapshot, Dictionary<FolderEntry, FolderEntry[]> children)
    {
        // History state and comparisons belong to the scan they were made for.
        if (!ReferenceEquals(_snapshot, snapshot)) ResetHistory();
        _snapshot = snapshot;
        _children = children;
        Navigate(snapshot.Root);
        ScanStatus = $"Scan complete in {snapshot.Elapsed.TotalSeconds:0.0}s  /  {ByteSize.Format(snapshot.Root.RecursiveBytes)} found";
        ScanDetail = $"{snapshot.Method}  /  {Count(snapshot.Folders.Count, "folder")}  /  {Count(snapshot.Root.FileCount, "file")}  /  {Count(snapshot.ReparseSkipped, "reparse record")} skipped  /  {Count(snapshot.HardLinkAliasesSkipped, "hard-link alias", "hard-link aliases")} excluded  /  {Count(snapshot.ErrorCount, "error")}";
        if (snapshot.ErrorCount > 0) ScanNotice = "This scan is incomplete: some areas or metadata could not be read. Open Skipped areas for details, or scan again.";
        UpdateHistoryText();
    }

    private void ResetHistory()
    {
        _comparisonRequest++;
        _comparisonCancellation?.Cancel();
        _cachedComparison = null;
        _loadingComparison = false;
        _savedScan = _previousScan = null;
        _historyError = null;
        SetComparison(null);
    }

    /// <summary>Saves a completed scan to history (unless saving is turned off), then looks up the previous scan of the same drive.</summary>
    internal async Task RememberScanAsync(ScanSnapshot snapshot)
    {
        if (!ReferenceEquals(_snapshot, snapshot)) return;
        HistoryText = "Saving this scan to history...";
        try
        {
            var saved = await Task.Run(() => _history.Save(snapshot));
            if (!ReferenceEquals(_snapshot, snapshot)) return;
            _savedScan = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!ReferenceEquals(_snapshot, snapshot)) return;
            _historyError = $"This scan could not be saved to history: {ex.Message}";
        }
        await RefreshHistoryAsync();
    }

    /// <summary>Re-reads history: finds the previous scan of this drive and stops a comparison whose saved scan was deleted.</summary>
    internal async Task RefreshHistoryAsync()
    {
        if (_snapshot is not { } snapshot) return;
        IReadOnlyList<SavedScanInfo> scans;
        try { scans = await Task.Run(() => _history.List()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!ReferenceEquals(_snapshot, snapshot)) return;
            _historyError = $"Scan history could not be read: {ex.Message}";
            UpdateHistoryText();
            return;
        }
        if (!ReferenceEquals(_snapshot, snapshot)) return;
        if (_savedScan is { } own && !scans.Any(s => s.Id == own.Id)) _savedScan = null;
        // Scans are listed newest first, so this is the latest earlier scan of the same drive.
        _previousScan = scans.FirstOrDefault(s => s.Id != _savedScan?.Id && ScanHistoryStore.SameScope(s.Scope, snapshot.Scope)
            && s.CapturedAt < snapshot.CapturedAt);
        if (_comparison is { } comparison && !scans.Any(s => s.Id == comparison.Baseline.Id)) SetComparison(null);
        if (_cachedComparison is { } cached && !scans.Any(s => s.Id == cached.Baseline.Id)) _cachedComparison = null;
        UpdateHistoryText();
        NotifyComparisonState();
    }

    /// <summary>Compares the open results with a saved scan of the same drive, or stops comparing when <paramref name="baseline"/> is null.</summary>
    internal async Task CompareAsync(SavedScanInfo? baseline)
    {
        int request = ++_comparisonRequest;
        _comparisonCancellation?.Cancel();
        if (baseline is null || _snapshot is not { } snapshot)
        {
            _loadingComparison = false;
            SetComparison(null);
            return;
        }
        if (_cachedComparison is { } cached && ReferenceEquals(cached.Current, snapshot) && cached.Baseline.Id == baseline.Id)
        {
            _loadingComparison = false;
            _historyError = null;
            SetComparison(cached);
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _comparisonCancellation = cancellation;
        _loadingComparison = true;
        _historyError = null;
        HistoryText = $"Opening the scan from {baseline.CapturedAt.LocalDateTime:g}...";
        NotifyComparisonState();
        try
        {
            var comparison = await Task.Run(() => ScanComparison.Create(snapshot, _history.Load(baseline, cancellation.Token),
                cancellationToken: cancellation.Token), cancellation.Token);
            if (request != _comparisonRequest || !ReferenceEquals(_snapshot, snapshot)) return;
            _loadingComparison = false;
            _cachedComparison = comparison;
            SetComparison(comparison);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if (request != _comparisonRequest || !ReferenceEquals(_snapshot, snapshot)) return;
            _loadingComparison = false;
            _historyError = $"The scan from {baseline.CapturedAt.LocalDateTime:g} could not be opened: {ex.Message}";
            SetComparison(null);
        }
        finally
        {
            if (ReferenceEquals(_comparisonCancellation, cancellation)) _comparisonCancellation = null;
        }
    }

    private void SetComparison(ScanComparison? comparison)
    {
        _comparison = comparison;
        bool comparing = comparison is not null;
        BeforeColumn.Visibility = ChangeColumn.Visibility = comparing ? Visibility.Visible : Visibility.Collapsed;
        // Direct sizes make room for the change columns; the current folder's direct change is summarized above the table.
        DirectColumn.Visibility = comparing ? Visibility.Collapsed : Visibility.Visible;
        ComparisonWarnings = comparison is null ? "" : string.Join("\n", comparison.Warnings);
        RefreshRows();
        UpdateHistoryText();
        NotifyComparisonState();
    }

    private void UpdateHistoryText()
    {
        if (_snapshot is not { } snapshot)
        {
            HistoryText = ComparisonDetail = "";
            return;
        }
        if (_comparison is { } comparison)
        {
            var baseline = comparison.Baseline;
            string files = comparison.FileCountChange == 0 ? "same number of files"
                : $"{SizeChange.FormatCount(comparison.FileCountChange)} {(Math.Abs(comparison.FileCountChange) == 1 ? "file" : "files")}";
            HistoryText = $"Compared with the scan from {baseline.CapturedAt.LocalDateTime:g}: "
                + $"{ByteSize.Format(baseline.MeasuredBytes)} → {ByteSize.Format(snapshot.Root.RecursiveBytes)} found ({SizeChange.Format(comparison.MeasuredChange)}), "
                + $"{files}, used space {SizeChange.Format(comparison.UsedChange)}.";
            ComparisonDetail = string.Join("\n", new[] { FolderChangeText(comparison), comparison.RecordingNote }.Where(text => !string.IsNullOrEmpty(text)));
            return;
        }
        ComparisonDetail = "";
        if (_loadingComparison) return;
        if (_historyError is { } error)
        {
            HistoryText = error;
            return;
        }
        var parts = new List<string>();
        if (_previousScan is { } previous)
            parts.Add($"Previous scan of this drive: {previous.CapturedAt.LocalDateTime:g}, {ByteSize.Format(previous.MeasuredBytes)} found. Compare to see which folders changed.");
        if (_savedScan is null && !_history.SaveEnabled)
            parts.Add("Saving scans to history is off, so this scan was not saved. You can turn it on in Scan history.");
        else if (_previousScan is null)
            parts.Add(_savedScan is not null ? "This scan is saved to history. Scan this drive again later to see what changed." : "No earlier scan of this drive is saved yet.");
        HistoryText = string.Join(" ", parts);
    }

    /// <summary>The change of the folder shown in the map and table, plus files directly inside it.</summary>
    private string FolderChangeText(ScanComparison comparison)
    {
        if (_currentFolder is not { } folder) return "";
        string text;
        if (folder.Parent is null) text = "Each row shows how that folder changed; folders no longer found are listed last.";
        else
        {
            var change = comparison.ChangeOf(folder);
            text = change.Kind switch
            {
                FolderChangeKind.Added => $"{folder.Name} is new since the saved scan: {change.ChangeText()}.",
                FolderChangeKind.NotRecordedBefore when change.IsUnknown =>
                    $"{folder.Name} is not in the saved scan, which could not fully read the folder holding it, so its earlier size is unknown; it now holds {change.AfterText()}.",
                FolderChangeKind.NotRecordedBefore => $"{folder.Name} was too small to be recorded in the saved scan ({change.BeforeText()}); it now holds {change.AfterText()}.",
                _ => $"{folder.Name}: {change.BeforeText()} → {change.AfterText()} ({change.ChangeText()})."
            };
            if (change.Incomplete) text += " Partly unreadable in one of the scans, so this change may come from unreadable areas.";
        }
        if (comparison.DirectChange(folder) is { } direct and not 0) text += $" Files directly inside: {SizeChange.Format(direct)}.";
        return text;
    }

    private async void CompareWithPrevious_Click(object sender, RoutedEventArgs e)
    {
        if (CanCompareWithPrevious) await CompareAsync(_previousScan);
    }

    private async void StopComparing_Click(object sender, RoutedEventArgs e) => await CompareAsync(null);

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        if (IsScanning) return;
        // From the results page, the history window can also pick a saved scan to compare with.
        var current = ShowDrives ? null : _snapshot;
        var dialog = new HistoryWindow(_history, current, current is null ? null : _savedScan?.Id) { Owner = this };
        bool compare = dialog.ShowDialog() == true && dialog.SelectedScan is not null;
        await RefreshHistoryAsync();
        if (compare && current is not null && ReferenceEquals(_snapshot, current)) await CompareAsync(dialog.SelectedScan);
    }

    internal void Navigate(FolderEntry folder)
    {
        _currentFolder = folder;
        _search = "";
        Notify(nameof(Search));
        RefreshRows();
        if (_comparison is not null) UpdateHistoryText();
        var children = _children.GetValueOrDefault(folder) ?? [];
        var tiles = children.Take(119).Select((child, i) => new MapTile(child.Name, child.RecursiveBytes, ColorFor(i), child)
            { Children = NestedTiles(child, i) }).ToList();
        if (children.Length > 119)
            tiles.Add(new("Other folders (see table)", children.Skip(119).Sum(c => c.RecursiveBytes), OtherBrush, null));
        if (folder.DirectBytes > 0)
            tiles.Add(new("Files in this folder", folder.DirectBytes, FilesBrush, null));
        Map.SetTiles(tiles);
        NotifyState();
    }

    /// <summary>The second map level: a folder's largest subfolders plus its direct files, partitioning its recursive bytes.</summary>
    private IReadOnlyList<MapTile> NestedTiles(FolderEntry folder, int paletteIndex)
    {
        var children = _children.GetValueOrDefault(folder) ?? [];
        if (children.Length == 0) return [];
        var tiles = children.Take(40).Select((child, i) => new MapTile(child.Name, child.RecursiveBytes, ShadeFor(paletteIndex, i), child)).ToList();
        if (children.Length > 40) tiles.Add(new("Other folders", children.Skip(40).Sum(c => c.RecursiveBytes), OtherBrush, null));
        if (folder.DirectBytes > 0) tiles.Add(new("Files", folder.DirectBytes, FilesBrush, null));
        return tiles;
    }

    private static readonly double[] ShadeFactors = [1.0, 0.9, 1.07, 0.95, 1.03, 0.86];
    private static readonly Brush[][] Shades = SpaceMap.Colors.Select(value =>
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        return ShadeFactors.Select(f => Frozen(Color.FromRgb(Scale(color.R, f), Scale(color.G, f), Scale(color.B, f)))).ToArray();
    }).ToArray();
    private static readonly Brush OtherBrush = Frozen(Color.FromRgb(141, 154, 168));
    private static readonly Brush FilesBrush = Frozen(Color.FromRgb(169, 179, 190));

    private static byte Scale(byte value, double factor) => (byte)Math.Clamp(Math.Round(value * factor), 0, 255);
    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush ColorFor(int index) => Shades[index % Shades.Length][0];
    private static Brush ShadeFor(int paletteIndex, int index) => Shades[paletteIndex % Shades.Length][index % ShadeFactors.Length];

    private static readonly string? SystemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    internal static VolumeInfo Describe(DriveInfo drive)
    {
        var (media, devDrive) = DriveProbe.Probe(drive.Name, drive.DriveType);
        return new(drive.Name, drive.VolumeLabel, drive.DriveFormat, drive.TotalSize, drive.TotalFreeSpace)
        {
            IsLocal = drive.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram,
            IsSystem = string.Equals(drive.Name, SystemRoot, StringComparison.OrdinalIgnoreCase),
            Media = media,
            IsDevDrive = devDrive,
            Kind = drive.DriveType switch
            {
                DriveType.Fixed => "Local disk",
                DriveType.Removable => "Removable drive",
                DriveType.Network => "Network drive",
                DriveType.Ram => "RAM disk",
                DriveType.CDRom => "Optical drive",
                _ => "Drive"
            }
        };
    }

    private void RefreshRows()
    {
        if (_currentFolder is null) { Rows = []; Notify(nameof(Rows)); return; }
        var children = _children.GetValueOrDefault(_currentFolder) ?? [];
        var comparison = _comparison;
        var rows = new List<FolderRow>();
        for (int i = 0; i < children.Length; i++)
            if (children[i].Name.Contains(Search, StringComparison.OrdinalIgnoreCase))
                rows.Add(new(children[i], ColorFor(i)) { Change = comparison?.ChangeOf(children[i]) });
        // Folders the saved scan recorded here but this scan did not find; they are listed, not navigable.
        foreach (var missing in comparison?.MissingChildren(_currentFolder) ?? [])
        {
            var gone = new FolderEntry(missing.Path, _currentFolder);
            if (gone.Name.Contains(Search, StringComparison.OrdinalIgnoreCase)) rows.Add(new(gone, OtherBrush) { Change = missing });
        }
        Rows = rows;
        Notify(nameof(Rows));
        // Direct-file bytes are intentionally not fabricated as a navigable folder row.
    }

    private void Root_Click(object sender, RoutedEventArgs e) { if (_snapshot is { } scan) Navigate(scan.Root); }
    private void Up_Click(object sender, RoutedEventArgs e) { if (_currentFolder?.Parent is { } parent) Navigate(parent); }
    private void OpenFolder_Click(object sender, RoutedEventArgs e) { if (FolderGrid.SelectedItem is FolderRow { IsMissing: false } row) Navigate(row.Folder); }
    private void FolderGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindRow(source) && FolderGrid.SelectedItem is FolderRow { IsMissing: false } row) Navigate(row.Folder);
    }
    internal static bool FindRow(DependencyObject source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.DataGridRow) return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }
    private void FolderGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FolderGrid.SelectedItem is FolderRow { IsMissing: false } row) { Navigate(row.Folder); e.Handled = true; }
        else if (e.Key == Key.Back && _currentFolder?.Parent is { } parent) { Navigate(parent); e.Handled = true; }
    }

    private void Privacy_Click(object sender, RoutedEventArgs e) => ShowInfo("Privacy & accounting",
        "Scanning is read-only and local. Standard mode reads filesystem metadata. Fast MFT reads raw NTFS metadata records; these can contain small resident-file bytes, which are never interpreted or retained in results. It never opens user files or performs cleanup. Nothing is uploaded.\n\n" +
        "Recursive sizes include all scanned descendants. Direct sizes count only immediate files. The map uses non-overlapping immediate children plus direct files. Never add nested recursive sizes.\n\n" +
        "Logical lengths differ from allocated storage: compression, sparse files, filesystem metadata and skipped reparse paths affect accounting. Standard mode may count hard links repeatedly. Fast MFT counts each file ID once at its first reachable long path, excludes alternate streams and NTFS internal records, and can expose protected-folder names. Scans are not point-in-time filesystem snapshots.\n\n" +
        "Symbolic links, junctions and cloud/virtual reparse paths are not followed. They may contain data not represented here. No cloud placeholders are deliberately opened.\n\n" +
        $"DiskVibe keeps full scan results in memory. Completed scans are also saved on this PC for comparisons, unless you turn that off in Scan history: drive name, capacity and free space, scan time and method, totals and error counts, and the paths and sizes of up to {_history.MaxFolders:N0} of the largest folders. No file names or contents are saved, and history is never uploaded. Fast MFT scans can include protected folder names.");

    private void Permissions_Click(object sender, RoutedEventArgs e)
    {
        if (!CanChooseDrive) return;
        var dialog = new ScanAccessWindow(_isElevated) { Owner = this };
        if (dialog.ShowDialog() != true || _isElevated) return;
        try
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The application executable could not be located.");
            var restarted = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" });
            if (restarted is null) { Notice = "Windows did not start an elevated app. Continue with Standard mode."; return; }
            restarted.Dispose();
            Close();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Notice = $"Administrator restart was not completed: {ex.Message}. Standard scanning remains available.";
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void Issues_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is not { } scan) return;
        var content = $"{scan.Method}\n{scan.ErrorCount:N0} error events; {scan.ReparseSkipped:N0} reparse records skipped; {scan.HardLinkAliasesSkipped:N0} hard-link aliases excluded.\n" +
            scan.Accounting + "\n\nReparse paths and their directory descendants are excluded to avoid loops, duplicated trees and cloud hydration.\n\n" +
            (scan.Issues.Count == 0 ? "No access or I/O errors were recorded." : string.Join("\n\n", scan.Issues.Select(i => $"{i.Path}\n{i.Reason}"))) +
            (scan.ErrorCount > 200 ? "\n\nOnly the first 200 errors are listed." : "");
        var text = new System.Windows.Controls.TextBox
        {
            Text = content, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto, Margin = new Thickness(20)
        };
        var dialog = new Window { Owner = this, Title = "Skipped & inaccessible areas", Width = 760, Height = 580, Content = text, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush");
        dialog.SourceInitialized += (_, _) => NativeWindow.ApplyTheme(dialog, IsLightTheme);
        dialog.ShowDialog();
    }

    private void BackToDrives_Click(object sender, RoutedEventArgs e) { if (CanLeaveResults) ShowDrives = true; }

    private void ActivityReport_Click(object sender, RoutedEventArgs e)
    {
        if (Activity.LastReport is { } report) DiskActivityPanel.ShowReport(this, report);
    }

    /// <summary>Opens a drive like File Explorer: shows its latest results, or scans it right away.</summary>
    internal void OpenDrive(VolumeInfo drive)
    {
        if (!CanChooseDrive) return;
        SelectedDrive = drive;
        if (CanViewResults) ShowDrives = false;
        else if (CanScan) Scan_Click(this, new RoutedEventArgs());
    }

    private static bool IsInsideButton(object source)
    {
        for (var node = source as DependencyObject; node is not null and not System.Windows.Controls.ListBoxItem;
             node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is System.Windows.Controls.Primitives.ButtonBase) return true;
        return false;
    }

    private void DriveCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => _pressedDrive = IsInsideButton(e.OriginalSource) ? null : (sender as FrameworkElement)?.DataContext as VolumeInfo;

    private void DriveCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A click is a press and release on the same card, outside its Properties button.
        var pressed = _pressedDrive;
        _pressedDrive = null;
        if ((sender as FrameworkElement)?.DataContext is VolumeInfo drive && ReferenceEquals(drive, pressed) && !IsInsideButton(e.OriginalSource))
            OpenDrive(drive);
    }

    private void DrivePicker_KeyDown(object sender, KeyEventArgs e)
    {
        // Arrow keys only move the selection; Enter opens the drive.
        if (e.Key != Key.Enter || e.OriginalSource is not System.Windows.Controls.ListBoxItem { DataContext: VolumeInfo drive }) return;
        OpenDrive(drive);
        e.Handled = true;
    }

    private void DriveProperties_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not VolumeInfo drive) return;
        if (!SHObjectProperties(new WindowInteropHelper(this).Handle, ShopFilePath, drive.Root, null))
            Notice = $"Windows could not open properties for {drive.DisplayName}.";
    }

    private const uint ShopFilePath = 0x2;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(nint hwnd, uint shopObjectType, string objectName, string? propertyPage);

    protected override void OnSourceInitialized(EventArgs e)
    {
        // WindowChrome attaches its own message hook here; hooks added later run first.
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            NativeWindow.ApplyTheme(source.Handle, IsLightTheme);
        }
        UpdateMaximizedFrame();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        Notify(nameof(MaximizeGlyph));
        Notify(nameof(MaximizeLabel));
        UpdateMaximizedFrame();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateMaximizedFrame();
    }

    /// <summary>A maximized custom-chrome window overhangs the monitor by its resize frame; inset the content by that amount.</summary>
    private void UpdateMaximizedFrame()
    {
        if (WindowState != WindowState.Maximized) { WindowRoot.Margin = new Thickness(0); return; }
        var dpi = VisualTreeHelper.GetDpi(this);
        WindowRoot.Margin = new Thickness(NativeWindow.FrameThickness((uint)Math.Round(96 * dpi.DpiScaleX)) / dpi.DpiScaleX);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        const int WmNcHitTest = 0x0084, WmNcLButtonDown = 0x00A1, WmNcLButtonUp = 0x00A2, WmNcMouseLeave = 0x02A2, HtMaxButton = 9;
        switch (msg)
        {
            case WmNcHitTest:
                // Reporting the maximize button lets Windows 11 show Snap Layouts when hovering it.
                bool over = IsOverMaximizeButton(lParam);
                SetMaximizeHighlight(over ? "CaptionHoverBrush" : null);
                if (!over) break;
                handled = true;
                return HtMaxButton;
            case WmNcMouseLeave:
                SetMaximizeHighlight(null);
                break;
            case WmNcLButtonDown when wParam == HtMaxButton:
                SetMaximizeHighlight("CaptionPressedBrush");
                handled = true;
                break;
            case WmNcLButtonUp when wParam == HtMaxButton:
                SetMaximizeHighlight(null);
                ToggleMaximize();
                handled = true;
                break;
        }
        return 0;
    }

    private bool IsOverMaximizeButton(nint lParam)
    {
        if (!MaximizeButton.IsVisible) return false;
        int value = unchecked((int)(long)lParam);
        try
        {
            var point = MaximizeButton.PointFromScreen(new Point((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF)));
            return point.X >= 0 && point.Y >= 0 && point.X < MaximizeButton.ActualWidth && point.Y < MaximizeButton.ActualHeight;
        }
        catch (InvalidOperationException) { return false; }
    }

    // Mouse input over the maximize button goes to the non-client area, so WPF hover states must be set manually.
    private void SetMaximizeHighlight(string? brushKey)
    {
        if (brushKey is null) MaximizeButton.ClearValue(BackgroundProperty);
        else MaximizeButton.SetResourceReference(BackgroundProperty, brushKey);
    }

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ShowInfo(string title, string message) => MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
}

public sealed record FolderRow(FolderEntry Folder, Brush Color)
{
    /// <summary>How the folder changed since the saved scan being compared with; null when not comparing.</summary>
    public FolderChange? Change { get; init; }
    /// <summary>A folder from the saved scan that this scan did not find: removed, or not found because its folder could not be fully read.</summary>
    public bool IsMissing => Change?.Kind is FolderChangeKind.Removed or FolderChangeKind.NotFound;
    public string Name => Folder.Name + Change?.Kind switch
    {
        FolderChangeKind.Removed => " (removed)",
        FolderChangeKind.NotFound => " (not found)",
        _ => ""
    } + (Folder.Incomplete || Change?.Incomplete == true ? " (partial)" : "");
    public string Path => Folder.Path;
    public long RecursiveBytes => Folder.RecursiveBytes;
    public long DirectBytes => Folder.DirectBytes;
    public long FileCount => Folder.FileCount;
    public string RecursiveLabel => IsMissing ? "—" : ByteSize.Format(RecursiveBytes);
    public string DirectLabel => ByteSize.Format(DirectBytes);
    public string BeforeLabel => Change is null ? "" : Change.Kind == FolderChangeKind.Added ? "—" : Change.BeforeText();
    public long BeforeBytes => Change is null ? 0 : Change.Before ?? Change.BeforeBound ?? 0;
    public string ChangeLabel => Change is null ? "" : Change.Kind == FolderChangeKind.Added ? Change.ChangeText() + " (new)" : Change.ChangeText();
    public long ChangeBytes => Change?.Delta ?? 0;
}
