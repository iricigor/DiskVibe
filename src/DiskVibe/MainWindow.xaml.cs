using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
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
    private ScanSnapshot? _automaticallySummarizedSnapshot;
    private FolderEntry? _currentFolder;
    private Dictionary<FolderEntry, FolderEntry[]> _children = [];
    private CancellationTokenSource? _scanCancellation, _analysisCancellation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ScanThroughput _throughput = new();
    private readonly Stopwatch _throughputClock = new();
    private readonly DispatcherTimer _throughputTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ScanProgress? _scanProgress;
    private string? _throughputHint;
    private readonly Func<AnalysisPayload, IProgress<string>, CancellationToken, Task<string>> _analyze;
    private bool _isScanning, _isAnalyzing, _isRefreshing;
    private bool _preferFastMode = true;
    private bool _autoSummarize = true;
    private bool _showDrives = true;
    private readonly bool _isElevated = IsAdministrator();
    private string _search = "", _scanStatus = "Ready when you are.", _scanDetail = "Choose a drive and start a local, read-only scan.";
    private string _notice = "", _scanNotice = "", _analysisStatus = "No summary sent yet.";
    private string _conversation = "";
    private AnalysisPayload? _conversationPayload;
    private AnalysisType _analysisType = AnalysisType.Get(AnalysisKind.LargestFolders);
    private string _analysisCaption = "";
    private Task _analysisTask = Task.CompletedTask;
    private Task _selectionAnalysisTask = Task.CompletedTask;
    private int _selectionRequest;
    private readonly Dictionary<string, CachedAnswer> _answers = [];
    private string? _conversationCacheKey;
    private string _question = "";
    private bool _useConversation;
    private sealed record CachedAnswer(string Conversation, AnalysisPayload Basis, bool Comparison,
        string Caption, string Status, string[] FollowUps);
    private VolumeInfo? _pressedDrive;
    private readonly ScanHistoryStore _history;
    private readonly string _performanceSettingsPath;
    private SavedScanInfo? _savedScan, _previousScan;
    private ScanComparison? _comparison;
    private ScanComparison? _cachedComparison;
    private CancellationTokenSource? _comparisonCancellation;
    private int _comparisonRequest;
    private bool _loadingComparison, _conversationIsComparison;
    private string _historyText = "", _comparisonDetail = "", _comparisonWarnings = "";
    private string? _historyError;
    private const string Introduction = """
        ### Scan a drive to get a summary

        Pick an **analysis type** above. Each type uses its own focused data and prompt. Completed answers stay cached while you explore this scan.

        Or type **any question** below, even without a scan. Only your question is sent unless you choose **Use current conversation**.

        Profile names in `\Users\` paths are masked. Other folder names and sizes are shared with GitHub Copilot.

        Turn off automatic sharing to keep scans and comparisons local. **Review & summarize** lets you preview the exact message and change privacy options before sending.
        """;
    private string _analysisText = Introduction;
    private string? _pendingAnalysis;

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
    /// <summary>Follow-up questions suggested by the latest Copilot answer.</summary>
    public ObservableCollection<string> FollowUps { get; } = [];
    public bool ShowFollowUps => FollowUps.Count > 0 && !IsAnalyzing;
    public string Question
    {
        get => _question;
        set { _question = value; Notify(); Notify(nameof(CanAskQuestion)); }
    }
    public bool UseConversation { get => _useConversation; set { _useConversation = value; Notify(); } }
    public bool HasConversation => _conversationPayload is not null;
    public bool CanAskQuestion => CanChooseDrive && !IsAnalyzing && !string.IsNullOrWhiteSpace(Question)
        && Question.Trim().Length <= AnalysisPayloadBuilder.MaxQuestionLength;
    internal Task SelectionAnalysisTask => _selectionAnalysisTask;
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
    public string ResultsTitle => !HasSnapshot && !IsScanning ? "Ask Copilot" : (_snapshot?.Volume ?? SelectedDrive)?.DisplayName ?? "Drive";
    public string ScanHint => IsAnalyzing ? "Starts a new read-only scan. The running Copilot summary is cancelled first."
        : "Read-only scan. No files are opened for content, uploaded during scanning, or modified.";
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
    public bool AutoSummarize
    {
        get => _autoSummarize;
        set
        {
            if (_autoSummarize == value) return;
            _autoSummarize = value;
            Notify();
            Notify(nameof(AutoSummaryDescription));
            Notify(nameof(AutomaticSharingHint));
        }
    }
    public string AutoSummaryDescription => !AutoSummarize
        ? "Automatic sharing is off. Switching types restores cached answers only. Review & summarize previews new analyses; Explain changes previews comparisons."
        : AutomaticAnalysisType.Kind switch
        {
            AnalysisKind.SpaceDistribution => "After each completed scan, sends the space distribution (up to 100 top-level folders and subfolders, with sizes and shares) to Copilot. Profile names masked.",
            AnalysisKind.CleanupOpportunities => "After each completed scan, sends up to 100 folders in well-known cache, temp, log, download, package and virtual-disk locations, with sizes, to Copilot. Profile names masked.",
            _ => "After each completed scan, sends the top 100 folder paths and sizes to Copilot. Profile names masked."
                + (SelectedAnalysisType.NeedsFolder ? " Open a folder to analyze it when switching types." : "")
        };
    public string AutomaticSharingHint => AutoSummaryDescription
        + "\nWhen enabled, switching analysis types and comparing scans also sends their focused, profile-masked data. Completed answers are cached for this scan.";
    /// <summary>Analysis types that can run on the scanned data.</summary>
    public IReadOnlyList<AnalysisType> AnalysisTypes => AnalysisType.Available;
    public string UnavailableAnalysisTypes
    {
        get
        {
            var names = AnalysisType.Unavailable.Select(t => t.Name.ToLowerInvariant()).ToArray();
            return $"Not available: {string.Join(", ", names[..^1])} and {names[^1]} need data the scanner does not capture.";
        }
    }
    public AnalysisType SelectedAnalysisType
    {
        get => _analysisType;
        set
        {
            // Types that need uncaptured scan data are never selectable.
            if (value is { IsAvailable: true } && value != _analysisType)
            {
                _analysisType = value;
                foreach (var name in new[] { nameof(AnalysisTypeDescription), nameof(AutoSummaryDescription), nameof(AutomaticSharingHint), nameof(CanReview), nameof(ReviewHint) }) Notify(name);
                _selectionAnalysisTask = AnalyzeSelectedTypeAsync();
            }
            Notify();
        }
    }
    public string AnalysisTypeDescription => SelectedAnalysisType.NeedsFolder && FocusFolder is { } folder
        ? $"{SelectedAnalysisType.Examines} {SelectedAnalysisType.Limits}\nFolder: {folder.Path}"
        : $"{SelectedAnalysisType.Examines} {SelectedAnalysisType.Limits}";
    /// <summary>The folder a Selected folder analysis examines: the one open in the space map, below the scan root.</summary>
    internal FolderEntry? FocusFolder => _snapshot is not null && _currentFolder is { Parent: not null } folder ? folder : null;
    /// <summary>Automatic summaries cannot choose a folder, so Selected folder falls back to Largest folders.</summary>
    private AnalysisType AutomaticAnalysisType => SelectedAnalysisType.NeedsFolder ? AnalysisType.Get(AnalysisKind.LargestFolders) : SelectedAnalysisType;
    public bool CanReview => CanAnalyze && (!SelectedAnalysisType.NeedsFolder || FocusFolder is not null);
    public string ReviewHint => HasSnapshot && SelectedAnalysisType.NeedsFolder && FocusFolder is null
        ? "Open a folder below the scan root in the space map or folder table first."
        : "Preview the exact payload and adjust privacy settings before sending";
    /// <summary>The analysis type, and folder, of the answer shown in the Copilot pane.</summary>
    public string AnalysisCaption { get => _analysisCaption; private set { _analysisCaption = value; Notify(); } }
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
    public bool IsAnalyzing { get => _isAnalyzing; private set { _isAnalyzing = value; NotifyState(); } }
    public bool CanChooseDrive => !IsScanning && !_isRefreshing;
    // Starting a scan cancels a running summary, so analysis does not block scanning.
    public bool CanScan => CanChooseDrive && SelectedDrive is not null;
    public bool CanAnalyze => CanChooseDrive && !IsAnalyzing && HasSnapshot;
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
    public string AnalysisText { get => _analysisText; private set { _analysisText = value; Notify(); } }
    public string AnalysisStatus { get => _analysisStatus; private set { _analysisStatus = value; Notify(); } }
    /// <summary>The scan history and comparison bar on the results page.</summary>
    public bool ShowHistoryBar => HasSnapshot;
    public bool IsComparing => _comparison is not null;
    public bool CanCompare => HasSnapshot && !IsScanning && !_loadingComparison;
    public bool CanCompareWithPrevious => CanCompare && _previousScan is not null;
    public bool CanExplainChanges => CanAnalyze && _comparison is not null;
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

    public MainWindow() : this(new CopilotAnalysis().AnalyzeAsync) { }

    internal MainWindow(Func<AnalysisPayload, IProgress<string>, CancellationToken, Task<string>> analyze, bool refreshDrives = true,
        ScanHistoryStore? history = null, Func<IDiskActivitySource>? activitySource = null, string? performanceSettingsPath = null)
    {
        _analyze = analyze;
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
        FollowUps.CollectionChanged += (_, _) => Notify(nameof(ShowFollowUps));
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
        Map.FolderClicked += folder => Navigate(folder);
        if (refreshDrives) Loaded += async (_, _) => await RefreshDrivesAsync();
        Closing += (_, _) =>
        {
            _lifetime.Cancel();
            _scanCancellation?.Cancel();
            _analysisCancellation?.Cancel();
            _comparisonCancellation?.Cancel();
            Activity.Dispose();
        };
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    private void NotifyState()
    {
        foreach (var name in new[] { nameof(IsScanning), nameof(IsAnalyzing), nameof(CanChooseDrive), nameof(CanScan), nameof(CanAnalyze), nameof(HasSnapshot), nameof(CanGoUp), nameof(CurrentPath), nameof(MapHint), nameof(CanUseFastMode), nameof(CanChooseFastMode), nameof(FastMode), nameof(PreferFastMode), nameof(FastModeReadiness),
            nameof(CanLeaveResults), nameof(CanViewResults), nameof(ResultsTitle), nameof(ScanHint), nameof(ResultsVolume), nameof(VolumeSummary), nameof(ShowFollowUps),
            nameof(CanReview), nameof(ReviewHint), nameof(AnalysisTypeDescription), nameof(CanAskQuestion), nameof(HasConversation) }) Notify(name);
        NotifyComparisonState();
    }

    private void NotifyComparisonState()
    {
        foreach (var name in new[] { nameof(ShowHistoryBar), nameof(IsComparing), nameof(CanCompare), nameof(CanCompareWithPrevious),
            nameof(CanExplainChanges), nameof(PreviousScanHint) }) Notify(name);
    }

    private void ClearSnapshot()
    {
        _selectionRequest++;
        _answers.Clear();
        _snapshot = null;
        _currentFolder = null;
        _children.Clear();
        Rows = [];
        Notify(nameof(Rows));
        Map.SetTiles([]);
        ClearConversation();
        ScanNotice = "";
        ResetHistory();
        NotifyState();
    }

    private void ClearConversation()
    {
        _conversation = "";
        _conversationPayload = null;
        _conversationCacheKey = null;
        _conversationIsComparison = false;
        FollowUps.Clear();
        AnalysisText = Introduction;
        AnalysisCaption = "";
        AnalysisStatus = "No summary sent yet.";
        Notify(nameof(HasConversation));
    }

    private async Task StopAnalysisAsync()
    {
        _analysisCancellation?.Cancel();
        await _analysisTask;
    }

    private async Task AnalyzeSelectedTypeAsync()
    {
        int request = ++_selectionRequest;
        var snapshot = _snapshot;
        var type = SelectedAnalysisType;
        var folder = type.NeedsFolder ? FocusFolder : null;
        if (snapshot is null || IsScanning) return;
        await StopAnalysisAsync();
        if (request != _selectionRequest || !ReferenceEquals(_snapshot, snapshot) || !CanAnalyze) return;
        if (type.NeedsFolder && folder is null)
        {
            ClearConversation();
            AnalysisStatus = "Open a folder below the scan root to analyze it.";
            return;
        }
        await RunAnalysisAsync(async ct =>
        {
            var payload = await Task.Run(() => AnalysisPayloadBuilder.Build(snapshot, type.Kind, true, folder: folder), ct);
            return request == _selectionRequest && ReferenceEquals(_snapshot, snapshot) ? payload : null;
        }, requireAutomaticSharing: true);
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
        bool summarizeAfterScan = AutoSummarize, fast = FastMode;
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
            if (IsAnalyzing)
            {
                // A new scan supersedes the previous scan's summary.
                ScanStatus = "Stopping the previous Copilot summary...";
                _analysisCancellation?.Cancel();
                await _analysisTask;
            }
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
        if (completed is not null && !cts.IsCancellationRequested)
        {
            // Saving to history runs alongside the automatic summary; neither waits for the other.
            var remembering = RememberScanAsync(completed);
            await SummarizeCompletedScanAsync(completed, summarizeAfterScan);
            await remembering;
        }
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

    internal async Task SummarizeCompletedScanAsync(ScanSnapshot snapshot, bool automaticallySummarize)
    {
        if (!automaticallySummarize || !AutoSummarize || _lifetime.IsCancellationRequested || !CanAnalyze
            || !ReferenceEquals(_snapshot, snapshot) || ReferenceEquals(_automaticallySummarizedSnapshot, snapshot)) return;
        _automaticallySummarizedSnapshot = snapshot;
        var kind = AutomaticAnalysisType.Kind;
        // RunAnalysisAsync claims the analysis slot before the payload is built, so manual review and new scans wait.
        await RunAnalysisAsync(async ct =>
        {
            var payload = await Task.Run(() => AnalysisPayloadBuilder.Build(snapshot, kind, maskProfiles: true), ct);
            // The user may have opted out, picked another analysis type or started over while the payload was being prepared.
            return AutoSummarize && AutomaticAnalysisType.Kind == kind && ReferenceEquals(_snapshot, snapshot) ? payload : null;
        });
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
        if (!ReferenceEquals(_snapshot, snapshot))
        {
            ResetHistory();
            _selectionRequest++;
            _analysisCancellation?.Cancel();
            _answers.Clear();
            ClearConversation();
        }
        _snapshot = snapshot;
        _children = children;
        Navigate(snapshot.Root, analyzeSelection: false);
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
        if (CanCompareWithPrevious) await (_selectionAnalysisTask = CompareAndSummarizeAsync(_previousScan));
    }

    internal async Task CompareAndSummarizeAsync(SavedScanInfo? baseline)
    {
        int comparisonRequest = _comparisonRequest + 1;
        await CompareAsync(baseline);
        if (comparisonRequest != _comparisonRequest || baseline is null || _comparison is not { } comparison
            || comparison.Baseline.Id != baseline.Id) return;
        int request = ++_selectionRequest;
        await StopAnalysisAsync();
        if (request != _selectionRequest || comparisonRequest != _comparisonRequest
            || !ReferenceEquals(_comparison, comparison) || !CanAnalyze) return;
        await RunAnalysisAsync(ct => Task.Run<AnalysisPayload?>(() =>
            ReferenceEquals(_comparison, comparison) ? ComparisonPayloadBuilder.Build(comparison, true) : null, ct),
            comparison: comparison, requireAutomaticSharing: true);
    }

    private async void StopComparing_Click(object sender, RoutedEventArgs e)
    {
        _selectionRequest++;
        await StopAnalysisAsync();
        await CompareAsync(null);
        if (_conversationIsComparison) ClearConversation();
        _selectionAnalysisTask = AnalyzeSelectedTypeAsync();
    }

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        if (IsScanning) return;
        // From the results page, the history window can also pick a saved scan to compare with.
        var current = ShowDrives ? null : _snapshot;
        var dialog = new HistoryWindow(_history, current, current is null ? null : _savedScan?.Id) { Owner = this };
        bool compare = dialog.ShowDialog() == true && dialog.SelectedScan is not null;
        await RefreshHistoryAsync();
        if (compare && current is not null && ReferenceEquals(_snapshot, current)) await CompareAndSummarizeAsync(dialog.SelectedScan);
    }

    internal void Navigate(FolderEntry folder, bool analyzeSelection = true)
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
        if (analyzeSelection && SelectedAnalysisType.NeedsFolder)
            _selectionAnalysisTask = AnalyzeSelectedTypeAsync();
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

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (!CanReview || _snapshot is not { } snapshot) return;
        var type = SelectedAnalysisType;
        var dialog = new ConsentWindow(snapshot, type.Kind, type.NeedsFolder ? FocusFolder : null) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ApprovedPayload is not { } approved) return;
        if (!CanAnalyze || !ReferenceEquals(_snapshot, snapshot))
        {
            if (!IsAnalyzing) AnalysisStatus = "The scan changed while the preview was open. Nothing was sent; review again.";
            return;
        }
        await RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(approved));
    }

    private async void ExplainChanges_Click(object sender, RoutedEventArgs e)
    {
        if (!CanExplainChanges || _comparison is not { } comparison) return;
        var dialog = new ConsentWindow(comparison) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ApprovedPayload is not { } approved) return;
        await ExplainChangesAsync(comparison, approved);
    }

    /// <summary>Sends an approved comparison message, unless the comparison changed while it was being reviewed.</summary>
    internal Task ExplainChangesAsync(ScanComparison comparison, AnalysisPayload approved)
    {
        if (!CanAnalyze || !ReferenceEquals(_comparison, comparison))
        {
            if (!IsAnalyzing) AnalysisStatus = "The comparison changed while the preview was open. Nothing was sent; review again.";
            return Task.CompletedTask;
        }
        return RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(approved), comparison: comparison);
    }

    private async void FollowUp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is string question) await AskFollowUpAsync(question);
    }

    /// <summary>Asks a suggested follow-up. It resends only the snapshot the conversation already shared, plus the question.</summary>
    internal Task AskFollowUpAsync(string question)
    {
        if (_conversationPayload is not { } basis || !CanChooseDrive || IsAnalyzing) return Task.CompletedTask;
        string earlier = _conversation;
        return RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(AnalysisPayloadBuilder.FollowUp(basis, earlier, question)), question);
    }

    private void OpenCopilot_Click(object sender, RoutedEventArgs e)
    {
        if (!CanLeaveResults) return;
        ShowDrives = false;
        QuestionPopup.IsOpen = true;
        QuestionBox.Focus();
    }

    private async void AskQuestion_Click(object sender, RoutedEventArgs e) => await AskQuestionAsync();

    private async void QuestionBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        await AskQuestionAsync();
    }

    internal async Task AskQuestionAsync()
    {
        if (!CanAskQuestion) return;
        QuestionPopup.IsOpen = false;
        string question = Question.Trim();
        if (UseConversation && HasConversation) await AskFollowUpAsync(question);
        else await RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(AnalysisPayloadBuilder.Question(question)));
    }

    /// <summary>Runs one analysis at a time. <paramref name="prepare"/> returns null to skip sending.</summary>
    /// <param name="comparison">Set when explaining a comparison with a saved scan rather than summarizing the scan.</param>
    private Task RunAnalysisAsync(Func<CancellationToken, Task<AnalysisPayload?>> prepare, string? question = null,
        ScanComparison? comparison = null, bool requireAutomaticSharing = false)
    {
        if (_analysisCancellation is not null) return Task.CompletedTask;
        return _analysisTask = RunAnalysisCoreAsync(prepare, question, comparison, requireAutomaticSharing);
    }

    private async Task RunAnalysisCoreAsync(Func<CancellationToken, Task<AnalysisPayload?>> prepare, string? question,
        ScanComparison? comparison, bool requireAutomaticSharing)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cts.CancelAfter(TimeSpan.FromMinutes(3));
        _analysisCancellation = cts;
        IsAnalyzing = true;
        var previousFollowUps = FollowUps.ToArray();
        FollowUps.Clear();
        // A follow-up keeps the conversation above it; a new summary starts a fresh conversation.
        string prefix = question is null ? "" : $"{_conversation}\n\n---\n\n**You asked:** {question}\n\n";
        string subject = comparison is null ? "Summary" : "Explanation";
        string retryAction = comparison is null ? "Review & summarize" : "Explain changes with Copilot";
        AnalysisStatus = question is not null ? "Asking Copilot..." : comparison is null ? "Preparing the folder summary..." : "Preparing the comparison...";
        _pendingAnalysis = null;
        bool sent = false, answered = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            if (_pendingAnalysis is not { } text) return;
            // Follow-up suggestions become buttons, so their section is hidden from the streamed text.
            AnalysisText = prefix + CopilotResponse.SplitFollowUps(text).Body;
            _pendingAnalysis = null;
            AnalysisStatus = "Receiving guidance... You can cancel at any time.";
        };
        try
        {
            var approved = await prepare(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (approved is null)
            {
                AnalysisStatus = "Automatic summary skipped. Nothing was sent.";
                return;
            }
            if (approved.IsGeneralQuestion)
            {
                subject = "Question";
                retryAction = "Ask Copilot";
            }
            if (question is null && _answers.TryGetValue(approved.Prompt, out var cached))
            {
                RestoreAnswer(approved.Prompt, cached);
                answered = true;
                return;
            }
            if (requireAutomaticSharing && !AutoSummarize)
            {
                ClearConversation();
                AnalysisCaption = comparison is null ? approved.Title : $"Changes since {comparison.Baseline.CapturedAt.LocalDateTime:g}";
                AnalysisStatus = comparison is null
                    ? "No cached answer. Automatic sharing is off; use Review & summarize."
                    : "Local changes are ready. Automatic sharing is off; use Explain changes with Copilot for an AI summary.";
                return;
            }
            if (question is null) ClearConversation();
            AnalysisText = prefix;
            if (question is null) AnalysisCaption = comparison is null ? approved.Title : $"Changes since {comparison.Baseline.CapturedAt.LocalDateTime:g}";
            AnalysisStatus = question is not null ? "Asking Copilot..."
                : comparison is null ? approved.Activity
                : $"Explaining {approved.FolderCount} folder changes with Copilot...";
            timer.Start();
            var progress = new Progress<string>(text =>
            {
                if (ReferenceEquals(_analysisCancellation, cts) && !cts.IsCancellationRequested) _pendingAnalysis = text;
            });
            sent = true;
            var response = await _analyze(approved, progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var (body, questions) = CopilotResponse.SplitFollowUps(response);
            timer.Stop();
            _conversation = prefix + body;
            if (question is null)
            {
                _conversationPayload = approved;
                _conversationIsComparison = comparison is not null;
                _conversationCacheKey = approved.Prompt;
                Notify(nameof(HasConversation));
            }
            AnalysisText = _conversation;
            foreach (var suggestion in questions) FollowUps.Add(suggestion);
            answered = true;
            AnalysisStatus = question is not null
                ? $"Answered from the same {(_conversationIsComparison ? "comparison" : approved.IsGeneralQuestion ? "conversation" : "folder summary")}. AI-generated; verify before cleaning."
                : comparison is null ? $"{approved.Basis} AI-generated; verify before cleaning."
                : $"Based on the {approved.FolderCount} largest folder changes since {comparison.Baseline.CapturedAt.LocalDateTime:g}. AI-generated; verify before cleaning.";
            if (_conversationCacheKey is { } key && _conversationPayload is { } basis)
                _answers[key] = new(_conversation, basis, _conversationIsComparison, AnalysisCaption, AnalysisStatus, FollowUps.ToArray());
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !sent)
        {
            AnalysisStatus = question is null ? $"{subject} cancelled. Nothing was sent." : "Question cancelled. Nothing was sent.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (_pendingAnalysis is { } partial) AnalysisText = prefix + CopilotResponse.SplitFollowUps(partial).Body;
            AnalysisStatus = "Analysis stopped (cancelled or timed out). Any partial advice is incomplete. Sent data cannot be recalled.";
        }
        catch (OperationCanceledException)
        {
            AnalysisStatus = "The Copilot runtime stopped before completing the request. Partial advice is incomplete; check sign-in and retry.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or TimeoutException
            or System.ComponentModel.Win32Exception or Microsoft.Copilot.RemoteRpcException
            or UnauthorizedAccessException or System.Text.Json.JsonException or AggregateException)
        {
            AnalysisStatus = "Copilot unavailable. Local browsing is still ready.";
            AnalysisText = question is null
                ? $"## {subject} unavailable\n\n{ex.Message}\n\nCheck your network, Copilot subscription, and external sign-in. Use **{retryAction}** to retry. Disk browsing is still available."
                : $"{prefix}**Copilot could not answer.** {ex.Message}";
        }
        finally
        {
            timer.Stop();
            _pendingAnalysis = null;
            _analysisCancellation = null;
            // A failed or cancelled follow-up keeps the earlier suggestions so another can be tried.
            if (!answered && question is not null && FollowUps.Count == 0)
                foreach (var suggestion in previousFollowUps) FollowUps.Add(suggestion);
            IsAnalyzing = false;
        }
    }

    private void RestoreAnswer(string key, CachedAnswer answer)
    {
        _conversationCacheKey = key;
        _conversation = answer.Conversation;
        _conversationPayload = answer.Basis;
        _conversationIsComparison = answer.Comparison;
        AnalysisText = answer.Conversation;
        AnalysisCaption = answer.Caption;
        AnalysisStatus = "Cached answer. " + answer.Status;
        FollowUps.Clear();
        foreach (var question in answer.FollowUps) FollowUps.Add(question);
        Notify(nameof(HasConversation));
    }

    private void CancelAnalysis_Click(object sender, RoutedEventArgs e)
    {
        _analysisCancellation?.Cancel();
        AnalysisStatus = "Stopping Copilot...";
    }

    private void AnalysisTypes_Click(object sender, RoutedEventArgs e) => ShowInfo("Analysis types",
        "Pick an analysis type in the Copilot pane to run its focused analysis or restore a cached answer. With automatic sharing off, new analyses need Review & summarize. " +
        "Selected folder analyzes the open folder; immediately after scanning it falls back to Largest folders.\n\n" +
        string.Join("\n\n", AnalysisType.Available.Select(t => $"{t.Name}\n{t.Examines} {t.Limits}")) +
        "\n\nNot available, because they need data the scanner does not capture:\n" +
        string.Join("\n", AnalysisType.Unavailable.Select(t => $"•  {t.Name}: needs {t.MissingData}")) +
        "\n\nEvery type shares at most 100 folders with sizes and file counts, never file contents or individual file names. Profile masking applies to every type, " +
        "and Review & summarize always shows the exact message first. Advice is read-only: DiskVibe never deletes or changes files.");

    private void Privacy_Click(object sender, RoutedEventArgs e) => ShowInfo("Privacy & accounting",
        "Scanning is read-only and local. Standard mode reads filesystem metadata. Fast MFT reads raw NTFS metadata records; these can contain small resident-file bytes, which are never interpreted, retained in results, or sent to AI. It never opens user files or performs cleanup.\n\n" +
        "When Summarize automatically after scanning is enabled, completing a scan sends the data of the selected analysis type (Largest folders unless you pick another): up to 100 folders with sizes and file counts, plus drive metadata and accounting notes. Profile names in \\Users\\ paths are masked; other names are not anonymized. The drive root itself is not listed.\n\n" +
        "Automatic sharing also sends focused, profile-masked data when switching analysis types, opening a Selected folder, or comparing scans. Turn it off to keep these actions local; cached answers can still be restored. Review & summarize always opens an exact-message preview and requires confirmation. A follow-up resends only the already-shared summary, the question and the earlier answer. Ask Copilot sends only the typed question unless Use current conversation is checked; typed text is not automatically anonymized. No shell, file, MCP, skill, or extension tools are exposed. Every permission request is rejected. AI text is untrusted advice, not an action.\n\n" +
        "Recursive sizes include all scanned descendants. Direct sizes count only immediate files. The map uses non-overlapping immediate children plus direct files. Never add nested recursive sizes.\n\n" +
        "Logical lengths differ from allocated storage: compression, sparse files, filesystem metadata and skipped reparse paths affect accounting. Standard mode may count hard links repeatedly. Fast MFT counts each file ID once at its first reachable long path, excludes alternate streams and NTFS internal records, and can expose protected-folder names. Scans are not point-in-time filesystem snapshots.\n\n" +
        "Symbolic links, junctions and cloud/virtual reparse paths are not followed. They may contain data not represented here. No cloud placeholders are deliberately opened.\n\n" +
        $"DiskVibe keeps full scan results and completed AI conversations in memory; a new scan clears the answer cache. Completed scans are also saved on this PC for comparisons, unless you turn that off in Scan history: drive name, capacity and free space, scan time and method, totals and error counts, and the paths and sizes of up to {_history.MaxFolders:N0} of the largest folders. No file names or contents are saved. Fast MFT scans can include protected folder names. Comparing sends up to {ScanComparison.DefaultLargestChanges} folder changes and both scans' totals when automatic sharing is on; otherwise Explain changes with Copilot previews them before you confirm.\n\n" +
        "Copilot may retain local runtime state in your existing Copilot profile and processes approved data under your account's policies.");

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

    private void CopilotHelp_Click(object sender, RoutedEventArgs e)
    {
        ShowInfo("Using GitHub Copilot",
            "AI is optional. DiskVibe uses the GitHub Copilot CLI already installed on this PC and its existing sign-in; it does not bundle its own copy. It looks for COPILOT_CLI_PATH, then copilot.exe on PATH, then the WinGet install. You also need an eligible GitHub Copilot subscription. There is no DiskVibe account or Microsoft account requirement.\n\n" +
            "Use the official GitHub Copilot CLI setup and external sign-in instructions. Return here and retry after installing and signing in. The app does not open a terminal, collect passwords, or silently retry requests.\n\n" +
            "The setup documentation will open in your default browser. Scanning and folder browsing remain available without authentication.");
        try
        {
            Process.Start(new ProcessStartInfo("https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli") { UseShellExecute = true });
        }
        catch (Win32Exception ex) { Notice = $"Could not open your browser: {ex.Message}. Visit GitHub Docs and search for Copilot CLI setup."; }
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
