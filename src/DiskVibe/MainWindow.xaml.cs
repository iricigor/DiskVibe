using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Documents;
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
    private readonly DispatcherTimer _driveSpaceTimer = new(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(10) };
    private readonly Func<VolumeInfo, VolumeInfo> _readDriveSpace;
    private bool _refreshingDriveSpace;
    private string _driveSpaceNotice = "";
    private ScanProgress? _scanProgress;
    private string? _throughputHint;
    private VolumeInfo? _scanningVolume;
    private bool _scanningFast;
    private string _scanExplanation = "";
    private double? _scanEstimatedPercent;
    private readonly Func<AnalysisPayload, IProgress<string>, CancellationToken, Task<string>> _analyze;
    private readonly Func<CancellationToken, Task> _checkCopilot;
    private bool _checkingCopilot;
    private string _copilotCheckText = "";
    private readonly Func<VolumeInfo, bool, IProgress<ScanProgress>, CancellationToken, Task<ScanSnapshot>> _scan;
    private readonly Action<string> _openFolder;
    private bool _isScanning, _isAnalyzing, _isRefreshing;
    private bool _preferFastMode = true;
    private bool _autoSummarize = true;
    private bool _showDrives = true;
    private readonly bool _isElevated = IsAdministrator();
    private string _search = "", _scanStatus = "Ready when you are.", _scanDetail = "Choose a drive and start a local, read-only scan.";
    private string _scanAccounting = "";
    private bool _showDetails;
    private FolderRow? _selectedRow;
    private string _notice = "", _scanNotice = "", _analysisStatus = "No summary sent yet.";
    private string _conversation = "";
    private string _questionText = "";
    private AnalysisPayload? _conversationPayload;
    private AnalysisType _analysisType = AnalysisType.Get(AnalysisKind.LargestFolders);
    private string _analysisCaption = "";
    private Task _analysisTask = Task.CompletedTask;
    private VolumeInfo? _pressedDrive;
    private readonly ScanHistoryStore _history;
    private readonly string _performanceSettingsPath;
    private SavedScanInfo? _savedScan, _previousScan;
    private ScanComparison? _comparison;
    private ScanComparison? _cachedComparison;
    private ComparisonSummary? _comparisonSummary;
    private bool _showComparisonDetail;
    private CancellationTokenSource? _comparisonCancellation;
    private int _comparisonRequest;
    private bool _loadingComparison, _conversationIsComparison;
    private string _historyText = "", _comparisonDetail = "", _comparisonWarnings = "";
    private string? _historyError;
    private const string Introduction = """
        ### Your answer appears here

        What stands out on this drive, what to review first, and what to check before you act.

        Ask a disk-usage question below, even without scanning. Without a scan, only your typed question and earlier answers are shared.

        With **Auto-summary** on, a finished scan shares folder paths, sizes and Git status with GitHub Copilot, with profile names masked. Comparing also sends a summary of the changes. Turn it off to keep scans and comparisons local, or use **Review & summarize** to preview the exact message first.
        """;
    private const string CopilotUnavailable = "Copilot unavailable. Local browsing is still ready.";
    private const string CopilotStopped = "The Copilot runtime stopped before completing the request. Partial advice is incomplete; check sign-in and retry.";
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
    public string QuestionText
    {
        get => _questionText;
        set { _questionText = value; Notify(); Notify(nameof(CanAskQuestion)); }
    }
    public bool CanTypeQuestion => CanChooseDrive && !IsAnalyzing;
    public bool CanAskQuestion => CanTypeQuestion && (!HasSnapshot || _conversationPayload is not null || CanReview)
        && !string.IsNullOrWhiteSpace(QuestionText) && QuestionText.Length <= AnalysisPayloadBuilder.MaxQuestionLength;
    public string MaximizeGlyph => WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    public string MaximizeLabel => WindowState == WindowState.Maximized ? "Restore" : "Maximize";

    /// <summary>True for the This PC drive page; false for the scan results page.</summary>
    public bool ShowDrives
    {
        get => _showDrives;
        private set { if (_showDrives == value) return; _showDrives = value; Notify(); }
    }
    private bool HasResultsForSelectedDrive => _snapshot is { } scan && SelectedDrive is { } drive
        && string.Equals(drive.Root, scan.Volume.Root, StringComparison.OrdinalIgnoreCase);
    public bool CanLeaveResults => !IsScanning;
    public bool CanViewResults => !IsScanning && HasResultsForSelectedDrive;
    public bool IsRefreshingScan => IsScanning && HasResultsForSelectedDrive;
    public bool ShowScanResults => !IsScanning || !HasSnapshot || IsRefreshingScan;
    public string ScanResultsTime => ShowScanResults && _snapshot is { } scan ? $"Showing scan from {scan.CapturedAt.LocalDateTime:g}." : "";
    public string BackToDrivesHint => IsScanning ? "Stop scanning and return to all drives" : "Back to all drives";
    public string ResultsTitle => !HasSnapshot && !IsScanning ? "Ask Copilot" : DisplayVolume?.DisplayName ?? "Drive";
    public string ScanHint => CanCancelAnalysis ? "Starts a new read-only scan. Running Copilot requests are cancelled first."
        : "Read-only scan. No files are opened for content, uploaded during scanning, or modified.";
    /// <summary>Card columns: one per drive, but at least two so a lone drive is not stretched full width.</summary>
    public int DriveColumns => Math.Max(2, Drives.Count);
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
            if (!value) _insightCancellation?.Cancel();
            Notify();
            Notify(nameof(AutoSummaryDescription));
            Notify(nameof(ExplainHint));
        }
    }
    public string AutoSummaryDescription => !AutoSummarize
        ? "Automatic sharing is off. Use Review & summarize to preview a message before sending."
        : (AutomaticAnalysisType.Kind switch
        {
            AnalysisKind.SpaceDistribution => "After each completed scan, sends the space distribution (up to 100 top-level folders and subfolders, with sizes and shares) to Copilot. Profile names masked.",
            AnalysisKind.CleanupOpportunities => "After each completed scan, sends up to 100 well-known cleanup locations and Git storage reviews, with sizes, to Copilot. Profile names masked.",
            _ => "After each completed scan, sends the top 100 folder paths and sizes to Copilot. Profile names masked."
        }) + " Listed repositories include prepared Git status, metadata paths and sizes; remote URLs are not shared."
            + " After the first answer, the other whole-scan insights are fetched in the background. \"Explain this folder\" sends the folder you choose when you ask for it. Comparing also sends both scans' totals and up to 100 masked folder changes for an AI summary. Turn this off to stop remaining requests.";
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
                // The question applies to the folder selected now. Selecting another folder later does not change it.
                if (value.NeedsFolder && ExplainableFolder is { } folder) _explainedFolder = folder;
                SelectAnalysis(value);
            }
            else Notify();
        }
    }
    public string AnalysisTypeDescription => SelectedAnalysisType.NeedsFolder && FocusFolder is { } folder
        ? $"{SelectedAnalysisType.Examines} {SelectedAnalysisType.Limits}\nFolder: {folder.Path}"
        : $"{SelectedAnalysisType.Examines} {SelectedAnalysisType.Limits}";
    /// <summary>The folder "Explain this folder" was asked about. Browsing the map or table does not change it.</summary>
    internal FolderEntry? FocusFolder => _snapshot is not null ? _explainedFolder : null;
    /// <summary>The selected or open folder, when it is a scanned folder below the scan root.</summary>
    private FolderEntry? ExplainableFolder => _snapshot is not null && Selection is { IsMissing: false, Folder: { Parent: not null } folder } ? folder : null;
    public string ExplainHint => IsAnalyzing ? "Available when Copilot finishes the current answer."
        : SharesWithoutReview
        ? "Ask Copilot about this folder. Auto-summary is on, so its subfolder paths and sizes are sent without a preview. Profile names are masked."
        : "Ask Copilot about this folder. You see the exact message before anything is sent.";
    /// <summary>Automatic summaries cannot choose a folder, so "Explain this folder" falls back to the default analysis.</summary>
    private AnalysisType AutomaticAnalysisType => SelectedAnalysisType.NeedsFolder ? AnalysisType.Get(AnalysisKind.LargestFolders) : SelectedAnalysisType;
    public bool CanReview => CanAnalyze && (!SelectedAnalysisType.NeedsFolder || FocusFolder is not null);
    public string ReviewHint => HasSnapshot && SelectedAnalysisType.NeedsFolder && FocusFolder is null
        ? "Select a folder in the table or open one in the map, then choose Explain this folder below the map."
        : "Preview the exact payload and adjust privacy settings before sending";
    /// <summary>The question that the answer in the Copilot pane belongs to.</summary>
    public string AnalysisCaption { get => _analysisCaption; private set { _analysisCaption = value; Notify(); } }
    /// <summary>The drive or folder that the answer in the Copilot pane is about. It changes only together with that answer.</summary>
    public string AnswerScope { get => _answerScope; private set { _answerScope = value; Notify(); } }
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
    public string MapHint => _currentFolder is null
        ? IsScanning ? "Reading your drive...\nThe space map appears when the scan completes."
            : "No results to show.\nScan again, or go back to This PC."
        : _currentFolder.RecursiveBytes == 0 ? "No readable file bytes in this folder." : "";
    private VolumeInfo? DisplayVolume => IsScanning ? SelectedDrive : _snapshot?.Volume ?? SelectedDrive;
    public VolumeInfo? ResultsVolume => DisplayVolume;
    public string VolumeSummary => DisplayVolume is { } drive
        ? $"{drive.StateText}  •  {drive.CapacityText}" : "";
    public string ScanStatus { get => _scanStatus; private set { _scanStatus = value; Notify(); } }
    public string ScanDetail { get => _scanDetail; private set { _scanDetail = value; Notify(); Notify(nameof(ScanDetailToolTip)); } }
    /// <summary>The full progress line, plus what the live speed counts while a scan runs.</summary>
    public string ScanDetailToolTip => _throughputHint is null ? ScanDetail : $"{ScanDetail}\n\n{_throughputHint}";
    public string ScanExplanation { get => _scanExplanation; private set { _scanExplanation = value; Notify(); } }
    public double ScanEstimatedPercent => _scanEstimatedPercent ?? 0;
    public bool ScanProgressIndeterminate => _scanEstimatedPercent is null;
    public string Notice { get => _notice; private set { _notice = value; Notify(); } }
    /// <summary>Warnings about the scan shown on the results page only.</summary>
    public string ScanNotice { get => _scanNotice; private set { _scanNotice = value; Notify(); } }
    /// <summary>How the scan counted: method, item counts and exclusions. Shown with the other details below the table.</summary>
    public string ScanAccounting { get => _scanAccounting; private set { _scanAccounting = value; Notify(); } }
    /// <summary>True when parts of the drive could not be read. The warning and its list stay visible without opening Details.</summary>
    public bool HasSkippedAreas => _snapshot is { ErrorCount: > 0 };
    /// <summary>Shows direct sizes, file counts, Git storage and accounting; off by default so the table answers "which folder is big?".</summary>
    public bool ShowDetails
    {
        get => _showDetails;
        set { if (_showDetails == value) return; _showDetails = value; Notify(); UpdateColumns(); }
    }
    /// <summary>The row selected in the folder table.</summary>
    public FolderRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (_selectedRow == value) return;
            _selectedRow = value;
            Map.Highlighted = value is { IsMissing: false } ? value.Folder : null;
            Notify();
            Notify(nameof(Selection));
        }
    }
    /// <summary>The folder described above the table: the selected row, or the open folder when no row is selected.</summary>
    public FolderRow? Selection => SelectedRow ?? (_currentFolder is { } folder
        ? new FolderRow(folder, OtherBrush) { ScannedBytes = _snapshot?.Root.RecursiveBytes ?? 0 } : null);
    public string AnalysisText { get => _analysisText; private set { _analysisText = value; Notify(); } }
    public string AnalysisStatus
    {
        get => _analysisStatus;
        private set
        {
            _analysisStatus = value;
            CopilotCheckText = "";
            Notify();
            Notify(nameof(ShowCopilotSetup));
            Notify(nameof(ShowCopilotRecovery));
        }
    }
    /// <summary>True when the shown answer failed because of Copilot, so its setup help appears with the error.</summary>
    public bool ShowCopilotSetup => AnalysisStatus is CopilotUnavailable or CopilotStopped;
    public bool ShowCopilotRecovery => ShowCopilotSetup || CopilotCheckText.Length > 0;
    public bool CanRecheckCopilot => !_checkingCopilot;
    public string CopilotCheckText
    {
        get => _copilotCheckText;
        private set { _copilotCheckText = value; Notify(); Notify(nameof(ShowCopilotRecovery)); }
    }
    /// <summary>The scan history and comparison bar on the results page.</summary>
    public bool ShowHistoryBar => HasSnapshot && ShowScanResults;
    public bool IsComparing => _comparison is not null;
    /// <summary>False while another saved scan is being opened, so its progress takes the summary's place.</summary>
    public bool ShowsComparison => IsComparing && !_loadingComparison;
    /// <summary>Both scans' totals and the limits of the saved scan. Warnings do not depend on this; they are always shown.</summary>
    public bool ShowComparisonDetail
    {
        get => _showComparisonDetail;
        set { if (_showComparisonDetail == value) return; _showComparisonDetail = value; Notify(); Notify(nameof(ShowsComparisonDetail)); }
    }
    public bool ShowsComparisonDetail => ShowsComparison && ShowComparisonDetail;
    public string FolderTableTitle => IsComparing ? "Folder changes" : "Folder breakdown";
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
            // Browsing drive cards keeps the latest results; only a completed scan replaces them.
            Notify(nameof(SelectedDrive));
            NotifyState();
        }
    }

    public MainWindow() : this(new CopilotAnalysis().AnalyzeAsync) { }

    internal MainWindow(Func<AnalysisPayload, IProgress<string>, CancellationToken, Task<string>> analyze, bool refreshDrives = true,
        ScanHistoryStore? history = null, Func<IDiskActivitySource>? activitySource = null, string? performanceSettingsPath = null,
        Func<VolumeInfo, bool, IProgress<ScanProgress>, CancellationToken, Task<ScanSnapshot>>? scan = null,
        Action<string>? openFolder = null,
        Func<VolumeInfo, VolumeInfo>? readDriveSpace = null, Func<CancellationToken, Task>? checkCopilot = null)
    {
        _analyze = analyze;
        _checkCopilot = checkCopilot ?? CopilotAnalysis.CheckAsync;
        _scan = scan ?? ScanDriveAsync;
        _readDriveSpace = readDriveSpace ?? (volume =>
        {
            var drive = new DriveInfo(volume.Root);
            return volume with { TotalBytes = drive.TotalSize, FreeBytes = drive.TotalFreeSpace };
        });
        _openFolder = openFolder ?? (path =>
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
        });
        _history = history ?? new ScanHistoryStore(ScanHistoryStore.DefaultLocation);
        _performanceSettingsPath = performanceSettingsPath ?? PerformanceSettings.DefaultPath;
        Activity = new DiskActivityMonitor(activitySource ?? (() => new WindowsDiskActivitySource()), () => Drives);
        InitializeComponent();
        DriveView = CollectionViewSource.GetDefaultView(Drives);
        // Ordered by drive letter only, so cards keep their place when free space or other values change.
        DriveView.SortDescriptions.Add(new SortDescription(nameof(VolumeInfo.Root), ListSortDirection.Ascending));
        Drives.CollectionChanged += (_, _) =>
        {
            foreach (var name in new[] { nameof(DriveColumns), nameof(ShowAdminBanner) }) Notify(name);
        };
        FollowUps.CollectionChanged += (_, _) => Notify(nameof(ShowFollowUps));
        _throughputTimer.Tick += (_, _) =>
        {
            _throughput.Update(_throughputClock.Elapsed);
            ShowScanDetail();
        };
        DataContext = this;
        Activity.PressureChanged += Announce;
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
        SummaryView.FindFolder = path => _snapshot is { } scan ? FolderLookup.Find(scan.Root, _children, path) : null;
        SummaryView.ShowInMapRequested += ShowInMap;
        SummaryView.OpenFolderRequested += folder => OpenFolder(folder.Path);
        _driveSpaceTimer.Tick += async (_, _) => await RefreshDriveSpaceAsync();
        Loaded += async (_, _) =>
        {
            if (refreshDrives) await RefreshDrivesAsync();
            if (!_lifetime.IsCancellationRequested) _driveSpaceTimer.Start();
        };
        Closing += (_, _) =>
        {
            _driveSpaceTimer.Stop();
            _lifetime.Cancel();
            _scanCancellation?.Cancel();
            _analysisCancellation?.Cancel();
            _insightCancellation?.Cancel();
            _comparisonCancellation?.Cancel();
            Activity.Dispose();
        };
    }

    /// <summary>Tells screen readers about a disk that became slow or recovered, wherever the focus is.</summary>
    private void Announce(string text) => (UIElementAutomationPeer.FromElement(this) ?? UIElementAutomationPeer.CreatePeerForElement(this))?
        .RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.All, text, "DiskPressure");

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    private void NotifyState()
    {
        Notify(nameof(CanCancelAnalysis));
        foreach (var name in new[] { nameof(IsScanning), nameof(IsAnalyzing), nameof(CanChooseDrive), nameof(CanScan), nameof(CanAnalyze), nameof(HasSnapshot), nameof(CanGoUp), nameof(CurrentPath), nameof(MapHint), nameof(CanUseFastMode), nameof(CanChooseFastMode), nameof(FastMode), nameof(PreferFastMode), nameof(FastModeReadiness),
            nameof(CanLeaveResults), nameof(CanViewResults), nameof(IsRefreshingScan), nameof(ShowScanResults), nameof(ScanResultsTime), nameof(BackToDrivesHint), nameof(ResultsTitle), nameof(ScanHint), nameof(ResultsVolume), nameof(VolumeSummary), nameof(HasSkippedAreas), nameof(Selection), nameof(ShowFollowUps),
            nameof(CanReview), nameof(ReviewHint), nameof(ExplainHint), nameof(AnalysisTypeDescription), nameof(CanAskQuestion), nameof(CanTypeQuestion) }) Notify(name);
        NotifyComparisonState();
    }

    private void NotifyComparisonState()
    {
        foreach (var name in new[] { nameof(ShowHistoryBar), nameof(IsComparing), nameof(ShowsComparison),
            nameof(ShowsComparisonDetail), nameof(FolderTableTitle), nameof(CanCompare), nameof(CanCompareWithPrevious),
            nameof(CanExplainChanges), nameof(PreviousScanHint) }) Notify(name);
    }

    private void ClearSnapshot()
    {
        ResetInsights();
        _snapshot = null;
        _currentFolder = null;
        _children.Clear();
        SelectedRow = null;
        Rows = [];
        Notify(nameof(Rows));
        Map.SetTiles([]);
        QuestionText = "";
        ScanNotice = "";
        ScanAccounting = "";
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

    internal async Task RefreshDriveSpaceAsync()
    {
        if (!ShowDrives || !CanChooseDrive || _refreshingDriveSpace || _lifetime.IsCancellationRequested) return;
        _refreshingDriveSpace = true;
        var drives = Drives.ToArray();
        try
        {
            var result = await Task.Run(() =>
            {
                var updated = new List<(VolumeInfo Original, VolumeInfo Current)>();
                var errors = new List<string>();
                foreach (var drive in drives)
                {
                    _lifetime.Token.ThrowIfCancellationRequested();
                    try { updated.Add((drive, _readDriveSpace(drive))); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { errors.Add($"{drive.Root}: {ex.Message}"); }
                }
                return (updated, errors);
            }, _lifetime.Token);
            if (!ShowDrives || !CanChooseDrive || _lifetime.IsCancellationRequested) return;
            var selectedRoot = SelectedDrive?.Root;
            foreach (var (original, current) in result.updated)
            {
                int index = Drives.IndexOf(original);
                // A manual refresh may have replaced this card while the capacity query was running.
                if (index >= 0 && ReferenceEquals(Drives[index], original) && current != original)
                    Drives[index] = current;
            }
            SelectedDrive = Drives.FirstOrDefault(d => string.Equals(d.Root, selectedRoot, StringComparison.OrdinalIgnoreCase));
            if (Notice == _driveSpaceNotice) Notice = "";
            _driveSpaceNotice = result.errors.Count == 0 ? ""
                : $"Could not refresh drive space. Displayed free space may be out of date. {string.Join("  |  ", result.errors)}";
            if (_driveSpaceNotice.Length > 0) Notice = _driveSpaceNotice;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { _refreshingDriveSpace = false; }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await StartScanAsync();

    private async Task<ScanSnapshot> ScanDriveAsync(VolumeInfo selected, bool fast, IProgress<ScanProgress> progress, CancellationToken token)
    {
        var volume = await Task.Run(() => Describe(new DriveInfo(selected.Root)), token);
        _scanningVolume = volume;
        if (volume.Media == DriveMedia.Virtual)
        {
            var backing = await Task.Run(() => VirtualDiskBackingProbe.Probe(volume.Root), token);
            Activity.SetScanBacking(backing);
        }
        return await new DiskScanner().ScanAsync(volume, volume.Root, fast, progress, token);
    }

    internal async Task StartScanAsync()
    {
        if (!CanScan || SelectedDrive is not { } selected) return;
        bool summarizeAfterScan = AutoSummarize, fast = FastMode;
        string previousStatus = ScanStatus, previousDetail = ScanDetail;
        ScanSnapshot? completed = null;
        string outcome = "Failed";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanCancellation = cts;
        // Claim the scan slot before awaiting anything, so repeated clicks cannot start parallel scans.
        IsScanning = true;
        Notice = "";
        ShowDrives = false;
        Activity.BeginScan(selected.Root, fast ? "Fast NTFS MFT scan" : "Standard enumeration (2 workers)");
        _scanningFast = fast;
        _scanningVolume = selected;
        ScanExplanation = ScanFeedback.MethodExplanation(selected, fast, _isElevated, _preferFastMode);
        SetScanEstimate(null);
        try
        {
            _insightCancellation?.Cancel();
            await InsightsTask;
            if (IsAnalyzing)
            {
                // A new scan supersedes the previous scan's summary.
                ScanStatus = "Stopping the previous Copilot summary...";
                _analysisCancellation?.Cancel();
                await _analysisTask;
            }
            ScanStatus = IsRefreshingScan ? "Refreshing your drive..." : "Reading your drive...";
            ScanDetail = "Reading folder names and sizes only. No files are opened or changed.";
            cts.Token.ThrowIfCancellationRequested();
            var progress = new Progress<ScanProgress>(p =>
            {
                if (!ReferenceEquals(_scanCancellation, cts) || !IsScanning || cts.IsCancellationRequested) return;
                _throughput.Report(p, _throughputClock.Elapsed);
                ShowScanProgress(p);
            });
            StartThroughput(fast);
            ShowScanProgress(new(0, 0, 0, 0, 0, TimeSpan.Zero));
            var snapshot = await _scan(selected, fast, progress, cts.Token);
            // Counting is over, so the speed is removed while the results are prepared.
            StopThroughput();
            var children = await Task.Run(() => snapshot.Folders.Where(f => f.Parent is not null)
                .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.RecursiveBytes).ToArray()), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            ClearSnapshot();
            PresentSnapshot(snapshot, children);
            completed = snapshot;
            outcome = "Completed";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            outcome = "Cancelled";
            ScanStatus = IsRefreshingScan ? "Refresh stopped. Previous results kept." : previousStatus;
            ScanDetail = IsRefreshingScan ? "" : previousDetail;
            if (!IsRefreshingScan) ShowDrives = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException or UnauthorizedAccessException
            or System.Security.SecurityException or PlatformNotSupportedException)
        {
            string recovery = fast ? "The fast scan did not complete. On This PC, open Scan options and turn off Fast NTFS MFT scan to scan with normal filesystem access; no automatic fallback was performed."
                : "Reconnect or unlock the drive, check permissions, and retry.";
            if (IsRefreshingScan)
            {
                ScanStatus = "Refresh failed. Previous results kept.";
                ScanDetail = $"{ex.Message} {recovery}";
            }
            else
            {
                Notice = $"Could not scan {selected.DisplayName}: {ex.Message} {recovery}";
                ScanStatus = previousStatus;
                ScanDetail = previousDetail;
                ShowDrives = true;
            }
        }
        finally
        {
            // Forget the progress first, so stopping keeps the completion, cancellation or failure text.
            _scanProgress = null;
            StopThroughput();
            _scanningVolume = null;
            ScanExplanation = "";
            SetScanEstimate(outcome == "Completed" ? 100 : null);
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
        if (_scanProgress is not { } p || _scanningVolume is not { } volume) return;
        TimeSpan elapsed = _throughputClock.Elapsed > p.Elapsed ? _throughputClock.Elapsed : p.Elapsed;
        SetScanEstimate(ScanFeedback.EstimatedPercent(volume, p, _scanningFast));
        string speed = _throughput.FoldersPerSecond is null ? "" : $"  /  {_throughput.Text}";
        string estimate = _scanEstimatedPercent is { } percent ? $"  /  about {percent:0}% of used space" : "";
        ScanDetail = $"{ByteSize.Format(p.Bytes)} found so far{estimate}  /  {elapsed:mm\\:ss} elapsed{speed}";
        string explanation = ScanFeedback.MethodExplanation(volume, _scanningFast, _isElevated, _preferFastMode);
        ScanExplanation = elapsed >= TimeSpan.FromSeconds(10)
            ? $"This scan is taking longer. {explanation} "
                + (p.Phase == "Checking Git repositories locally" ? "Checking local Git metadata now; folder counting has finished."
                    : $"Many folders and storage response times can add work; elapsed time alone does not identify the bottleneck. {Activity.ScanLoadExplanation}")
            : explanation;
    }

    private void SetScanEstimate(double? percent)
    {
        _scanEstimatedPercent = percent;
        Notify(nameof(ScanEstimatedPercent));
        Notify(nameof(ScanProgressIndeterminate));
    }

    /// <summary>Starts measuring the speed of a new scan, updated every second.</summary>
    private void StartThroughput(bool fast)
    {
        _throughput.Reset();
        _throughputHint = fast
            ? "Speed: folder records read from the MFT per second, updated every second. Resolving folder paths afterwards shows no speed."
            : "Speed: folders discovered per second, updated every second.\n\n" + ScanFeedback.EstimateExplanation;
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

    private void StopRefresh_Click(object sender, RoutedEventArgs e) => StopScan();

    private void StopScan()
    {
        if (_scanCancellation is not { IsCancellationRequested: false } cancellation) return;
        StopThroughput();
        ScanStatus = IsRefreshingScan ? "Stopping refresh..." : "Stopping scan...";
        cancellation.Cancel();
    }

    internal void PresentSnapshot(ScanSnapshot snapshot, Dictionary<FolderEntry, FolderEntry[]> children)
    {
        // History state and comparisons belong to the scan they were made for.
        if (!ReferenceEquals(_snapshot, snapshot))
        {
            ResetHistory();
            ResetInsights();
        }
        _snapshot = snapshot;
        _children = children;
        Navigate(snapshot.Root);
        ScanStatus = $"Scan complete in {snapshot.Elapsed.TotalSeconds:0.0}s  /  {ByteSize.Format(snapshot.Root.RecursiveBytes)} found";
        ScanDetail = "";
        ScanAccounting = $"{snapshot.Method}  /  {Count(snapshot.Folders.Count, "folder")}  /  {Count(snapshot.Root.FileCount, "file")}  /  {Count(snapshot.ReparseSkipped, "reparse record")} skipped  /  {Count(snapshot.HardLinkAliasesSkipped, "hard-link alias", "hard-link aliases")} excluded  /  {Count(snapshot.ErrorCount, "error")}";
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
        if (!ReferenceEquals(_comparison, comparison) && _analysisIsComparison) _analysisCancellation?.Cancel();
        _comparison = comparison;
        _comparisonSummary = comparison is null ? null : ComparisonSummary.Create(comparison);
        ShowSummary(ComparisonHeadline, _comparisonSummary?.Headline);
        ShowSummary(ComparisonSecondary, _comparisonSummary?.Secondary);
        ComparisonWarnings = comparison is null ? "" : string.Join("\n", comparison.Warnings);
        RefreshRows();
        UpdateHistoryText();
        NotifyComparisonState();
        // The sentence is built from runs and links, which do not announce themselves.
        if (comparison is not null && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(ComparisonHeadline)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>Writes a summary sentence. A folder that this scan still has becomes a link to its place in the map and table.</summary>
    private void ShowSummary(System.Windows.Controls.TextBlock target, IReadOnlyList<SummaryPart>? sentence)
    {
        target.Inlines.Clear();
        AutomationProperties.SetName(target, string.Concat((sentence ?? []).Select(part => part.Text)));
        foreach (var part in sentence ?? [])
        {
            if (part.FolderPath is not { } path || _snapshot is not { } snapshot || FolderLookup.Find(snapshot.Root, _children, path) is not { } folder)
            {
                target.Inlines.Add(new Run(part.Text));
                continue;
            }
            var link = new Hyperlink(new Run(part.Text)) { ToolTip = $"{path}\nShow this folder in the map and table" };
            link.SetResourceReference(TextElement.ForegroundProperty, "LinkBrush");
            AutomationProperties.SetName(link, $"Show {path} in map");
            link.Click += (_, _) => ShowInMap(folder);
            target.Inlines.Add(link);
        }
    }

    /// <summary>Folder and Total size are always shown; Details adds the counting columns and a comparison adds the change columns.</summary>
    private void UpdateColumns()
    {
        static Visibility When(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
        bool comparing = _comparison is not null;
        BeforeColumn.Visibility = ChangeColumn.Visibility = When(comparing);
        // Direct sizes make room for the change columns; the current folder's direct change is summarized above the table.
        DirectColumn.Visibility = When(ShowDetails && !comparing);
        FilesColumn.Visibility = When(ShowDetails);
        GitStorageColumn.Visibility = When(ShowDetails && _currentFolder is { } folder
            && _children.GetValueOrDefault(folder)?.Any(f => f.Git is not null) == true);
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
            if (!_loadingComparison) HistoryText = "";
            string totals = $"Compared with the scan from {baseline.CapturedAt.LocalDateTime:g}: "
                + $"{ByteSize.Format(baseline.MeasuredBytes)} → {ByteSize.Format(snapshot.Root.RecursiveBytes)} found ({SizeChange.Format(comparison.MeasuredChange)}), "
                + $"{files}, used space {(comparison.UsedChange == 0 ? "unchanged" : SizeChange.Format(comparison.UsedChange))}.";
            ComparisonDetail = string.Join("\n", new[] { totals, FolderChangeText(comparison), comparison.MethodNote, comparison.RecordingNote, comparison.SelectionNote }.Where(text => !string.IsNullOrEmpty(text)));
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
        if (folder.Parent is null) text = "Each row shows how that folder changed, including everything inside it. The largest changes come first; folders no longer found are listed too.";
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
        if (CanCompareWithPrevious) await (ComparisonSummaryTask = CompareAndSummarizeAsync(_previousScan));
    }

    internal Task ComparisonSummaryTask { get; private set; } = Task.CompletedTask;

    internal async Task CompareAndSummarizeAsync(SavedScanInfo? baseline)
    {
        int answerRequest = ++_answerRequest;
        int request = _comparisonRequest + 1;
        await CompareAsync(baseline);
        if (answerRequest != _answerRequest || request != _comparisonRequest || baseline is null || _comparison is not { } comparison
            || comparison.Baseline.Id != baseline.Id) return;
        var payload = await Task.Run(() => ComparisonPayloadBuilder.Build(comparison, true));
        if (_lifetime.IsCancellationRequested || answerRequest != _answerRequest || request != _comparisonRequest
            || !ReferenceEquals(_comparison, comparison)) return;
        if (!AutoSummarize && !_comparisonInsights.ContainsKey(payload.Prompt))
        {
            if (!IsAnalyzing) AnalysisStatus = "Local changes are ready. Auto-summary is off; use What changed? Ask Copilot for an AI summary.";
            return;
        }
        _analysisCancellation?.Cancel();
        await _analysisTask;
        if (answerRequest != _answerRequest || request != _comparisonRequest || !ReferenceEquals(_comparison, comparison) || !CanAnalyze) return;
        await RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(answerRequest == _answerRequest
            && ReferenceEquals(_comparison, comparison) ? payload : null), comparison: comparison, requireAutomaticSharing: true);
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
        if (compare && current is not null && ReferenceEquals(_snapshot, current))
            await (ComparisonSummaryTask = CompareAndSummarizeAsync(dialog.SelectedScan));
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
            { Children = NestedTiles(child, i, folder.RecursiveBytes), HasSingleHugeFile = IsSingleHugeFile(child) }).ToList();
        if (children.Length > 119)
            tiles.Add(new("Other folders (see table)", children.Skip(119).Sum(c => c.RecursiveBytes), OtherBrush, null) { Grouped = children[119..] });
        if (folder.DirectBytes > 0)
            tiles.Add(new(IsSingleHugeFile(folder) ? FolderRow.HugeFileLabel : "Files in this folder", folder.DirectBytes, FilesBrush, null));
        Map.SetTiles(tiles);
        NotifyState();
    }

    /// <summary>Opens the folder that holds this one and selects it, so it stands out in the map and the table. The answer and its conversation stay as they are.</summary>
    internal void ShowInMap(FolderEntry folder)
    {
        if (folder.Parent is not { } parent || !_children.ContainsKey(parent)) return;
        Navigate(parent);
        if (Rows.FirstOrDefault(r => r.Folder == folder) is not { } row) return;
        SelectedRow = row;
        FolderGrid.UpdateLayout();
        FolderGrid.ScrollIntoView(row);
        // The table creates rows only as they scroll into view, and the focus needs the row to exist.
        FolderGrid.UpdateLayout();
        var column = FolderGrid.Columns[0];
        FolderGrid.CurrentCell = new(row, column);
        // Continue in the table, where the arrow keys, Enter and Backspace work on the folder.
        if (column.GetCellContent(row)?.Parent is System.Windows.Controls.DataGridCell cell) cell.Focus();
        else FolderGrid.Focus();
        Map.BringIntoView();
    }

    /// <summary>Partitions a folder's bytes. Only a second-level folder exceeding half the map gets one more level.</summary>
    private IReadOnlyList<MapTile> NestedTiles(FolderEntry folder, int paletteIndex, long mapBytes, bool allowExpansion = true)
    {
        var children = _children.GetValueOrDefault(folder) ?? [];
        if (children.Length == 0) return [];
        var tiles = children.Take(40).Select((child, i) => new MapTile(child.Name, child.RecursiveBytes, ShadeFor(paletteIndex, i), child)
        {
            Children = allowExpansion && mapBytes > 0 && child.RecursiveBytes > mapBytes / 2
                ? NestedTiles(child, paletteIndex, mapBytes, allowExpansion: false) : [],
            HasSingleHugeFile = IsSingleHugeFile(child)
        }).ToList();
        if (children.Length > 40)
            tiles.Add(new("Other folders", children.Skip(40).Sum(c => c.RecursiveBytes), OtherBrush, null) { Grouped = children[40..] });
        if (folder.DirectBytes > 0) tiles.Add(new(IsSingleHugeFile(folder) ? FolderRow.HugeFileLabel : "Files", folder.DirectBytes, FilesBrush, null));
        return tiles;
    }

    private bool IsSingleHugeFile(FolderEntry folder) => _snapshot is { } scan && folder.IsSingleHugeFileFolder(scan.Root.RecursiveBytes);

    private void FolderActions_Click(object sender, RoutedEventArgs e)
    {
        var menu = FolderActionsButton.ContextMenu;
        menu.PlacementTarget = FolderActionsButton;
        menu.IsOpen = true;
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (Selection is not { IsMissing: false } row) return;
        OpenFolder(row.Path);
    }

    private void OpenFolder(string path)
    {
        if (!Directory.Exists(path))
        {
            Notice = $"The folder is no longer available or cannot be accessed: {path}";
            return;
        }
        try { _openFolder(path); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Notice = $"The folder could not be opened: {ex.Message}";
        }
    }

    private void CopyFolderPath_Click(object sender, RoutedEventArgs e)
    {
        if (Selection is not { } row) return;
        try { Clipboard.SetText(row.Path); }
        catch (ExternalException ex)
        {
            Notice = $"The folder path could not be copied because the clipboard is in use: {ex.Message}";
        }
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
        UpdateColumns();
        if (_currentFolder is null) { Rows = []; Notify(nameof(Rows)); return; }
        var children = _children.GetValueOrDefault(_currentFolder) ?? [];
        var comparison = _comparison;
        var rows = new List<FolderRow>();
        for (int i = 0; i < children.Length; i++)
            if (children[i].Name.Contains(Search, StringComparison.OrdinalIgnoreCase))
                Add(children[i], ColorFor(i), comparison?.ChangeOf(children[i]));
        // Folders the saved scan recorded here but this scan did not find; they are listed, not navigable.
        foreach (var missing in comparison?.MissingChildren(_currentFolder) ?? [])
        {
            var gone = new FolderEntry(missing.Path, _currentFolder);
            if (gone.Name.Contains(Search, StringComparison.OrdinalIgnoreCase)) Add(gone, OtherBrush, missing);
        }
        // Colors above follow the map, which stays ordered by size. A large change that is not confirmed is not lost among small ones that are.
        if (_comparisonSummary is { } summary)
            rows = [.. rows.OrderBy(r => r.IsLargeChange ? 0 : r.Change?.UncertainBytes >= summary.MeaningfulBytes ? 1 : 2)
                .ThenByDescending(r => r.Change?.Significance).ThenByDescending(r => r.Change?.UncertainBytes).ThenByDescending(r => r.RecursiveBytes)];
        // Rows are rebuilt when filtering or comparing; keep the same folder selected if it is still listed.
        var selected = _selectedRow is { } row ? rows.Find(r => r.Path == row.Path) : null;
        Rows = rows;
        Notify(nameof(Rows));
        SelectedRow = selected;
        Notify(nameof(Selection));
        // Direct-file bytes are intentionally not fabricated as a navigable folder row.

        void Add(FolderEntry folder, Brush color, FolderChange? change) => rows.Add(new(folder, color)
            { Change = change, IsLargeChange = change?.Significance >= _comparisonSummary?.MeaningfulBytes,
                ScannedBytes = _snapshot?.Root.RecursiveBytes ?? 0 });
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
        if (dialog.ShowDialog() != true || dialog.ApprovedPayload is not { } approved || !ReviewIsCurrent(snapshot)) return;
        await RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(approved));
    }

    /// <summary>False, with a message, when the scan changed while its message was being reviewed.</summary>
    private bool ReviewIsCurrent(ScanSnapshot snapshot)
    {
        if (CanAnalyze && ReferenceEquals(_snapshot, snapshot)) return true;
        if (!IsAnalyzing) AnalysisStatus = "The scan changed while the preview was open. Nothing was sent; review again.";
        return false;
    }

    private async void ExplainFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAnalyze || _snapshot is not { } snapshot || ExplainableFolder is not { } folder || ShowFolderAnswer(folder)) return;
        var dialog = new ConsentWindow(snapshot, AnalysisKind.SelectedFolder, folder) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ApprovedPayload is { } approved) await ExplainFolderAsync(snapshot, folder, approved);
    }

    /// <summary>Sends an approved message about a folder. Until then the current answer and its conversation stay as they are.</summary>
    internal Task ExplainFolderAsync(ScanSnapshot snapshot, FolderEntry folder, AnalysisPayload approved)
    {
        if (!ReviewIsCurrent(snapshot)) return Task.CompletedTask;
        SelectFolderQuestion(folder);
        return RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(approved));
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

    private async void AskQuestion_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAskQuestion) return;
        string question = QuestionText.Trim();
        if (_snapshot is not { } snapshot)
        {
            await AskQuestionAsync(question);
            return;
        }
        AnalysisPayload? approved = null;
        if (_conversationPayload is null)
        {
            var type = SelectedAnalysisType;
            var dialog = new ConsentWindow(snapshot, type.Kind, type.NeedsFolder ? FocusFolder : null, question) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.ApprovedPayload is not { } payload) return;
            if (!CanAnalyze || !ReferenceEquals(_snapshot, snapshot))
            {
                AnalysisStatus = "The scan changed while the preview was open. Nothing was sent; review again.";
                return;
            }
            approved = payload;
        }
        await AskQuestionAsync(question, approved);
    }

    internal async Task AskQuestionAsync(string question, AnalysisPayload? approved = null)
    {
        if (!CanTypeQuestion || string.IsNullOrWhiteSpace(question) || question.Length > AnalysisPayloadBuilder.MaxQuestionLength) return;
        if (_conversationPayload is null && approved is null && HasSnapshot)
        {
            AnalysisStatus = "Review the question and scan data before sending. Nothing was sent.";
            return;
        }
        if (_conversationPayload is { } basis)
        {
            string earlier = _conversation;
            await RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(AnalysisPayloadBuilder.FollowUp(basis, earlier, question)), question.Trim());
        }
        else
            await RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(approved ?? AnalysisPayloadBuilder.Question(question)), question.Trim());
    }

    private void OpenCopilot_Click(object sender, RoutedEventArgs e)
    {
        if (!CanLeaveResults) return;
        ShowDrives = false;
        QuestionInput.Focus();
    }

    /// <summary>Asks a suggested follow-up. It resends only the snapshot the conversation already shared, plus the question.</summary>
    internal Task AskFollowUpAsync(string question)
    {
        if (_conversationPayload is not { } basis || !CanTypeQuestion || string.IsNullOrWhiteSpace(question)
            || question.Length > AnalysisPayloadBuilder.MaxQuestionLength) return Task.CompletedTask;
        string earlier = _conversation;
        return RunAnalysisAsync(_ => Task.FromResult<AnalysisPayload?>(AnalysisPayloadBuilder.FollowUp(basis, earlier, question)), question);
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
        var snapshot = _snapshot;
        var key = InsightKey;
        var selectedType = SelectedAnalysisType;
        bool wasComparison = _conversationIsComparison;
        _analysisIsComparison = comparison is not null || (question is not null && wasComparison);
        string? comparisonKey = question is not null && wasComparison ? _conversationComparisonKey : null;
        var conversationPayload = _conversationPayload;
        bool Display() => ReferenceEquals(_snapshot, snapshot) && SelectedAnalysisType == selectedType
            && (comparison is null || ReferenceEquals(_comparison, comparison))
            && (key.Kind != AnalysisKind.SelectedFolder || FocusFolder == key.Folder);
        var previousFollowUps = FollowUps.ToArray();
        FollowUps.Clear();
        // A follow-up keeps the conversation above it; a new summary starts a fresh conversation.
        string prefix = question is null ? "" : (_conversation.Length == 0 ? "" : $"{_conversation}\n\n---\n\n")
            + $"**You asked:** {question}\n\n";
        string subject = comparison is null ? "Summary" : "Explanation";
        AnalysisStatus = question is not null ? "Asking Copilot..." : comparison is null ? "Preparing the folder summary..." : "Preparing the comparison...";
        _pendingAnalysis = null;
        bool sent = false, answered = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            if (_pendingAnalysis is not { } text) return;
            if (!Display()) { _pendingAnalysis = null; return; }
            // Follow-up suggestions become buttons, so their section is hidden from the streamed text.
            AnalysisText = prefix + CopilotResponse.SplitFollowUps(text).Body;
            _pendingAnalysis = null;
            AnalysisStatus = "Receiving guidance... You can cancel at any time.";
        };
        try
        {
            _insightCancellation?.Cancel();
            await InsightsTask;
            var approved = await prepare(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (approved is null)
            {
                AnalysisStatus = "Automatic summary skipped. Nothing was sent.";
                return;
            }
            if (comparison is not null && question is null)
            {
                comparisonKey = approved.Prompt;
                if (_comparisonInsights.TryGetValue(comparisonKey, out var cached))
                {
                    if (Display())
                    {
                        ShowInsight(cached);
                        _conversationIsComparison = true;
                        _conversationComparisonKey = comparisonKey;
                        AnalysisCaption = $"What changed since {comparison.Baseline.CapturedAt.LocalDateTime:g}";
                        AnswerScope = ChangesScope(comparison);
                    }
                    answered = true;
                    return;
                }
                if (requireAutomaticSharing && !AutoSummarize)
                {
                    if (Display()) AnalysisStatus = "Local changes are ready. Auto-summary is off; use What changed? Ask Copilot for an AI summary.";
                    return;
                }
            }
            if (Display())
            {
                AnalysisText = prefix;
                if (question is null || conversationPayload is null)
                {
                    AnalysisCaption = comparison is null ? approved.IsStandaloneQuestion ? approved.Title : approved.Type?.Name ?? ""
                        : $"What changed since {comparison.Baseline.CapturedAt.LocalDateTime:g}";
                    AnswerScope = comparison is null ? ScopeOf(approved) : ChangesScope(comparison);
                }
                AnalysisStatus = question is not null ? "Asking Copilot..."
                    : comparison is null ? approved.Activity
                    : $"Explaining {approved.FolderCount} folder changes with Copilot...";
            }
            timer.Start();
            var progress = new Progress<string>(text =>
            {
                if (ReferenceEquals(_analysisCancellation, cts) && !cts.IsCancellationRequested) _pendingAnalysis = approved.RestoreProfiles(text);
            });
            sent = true;
            var (body, questions) = CopilotResponse.SplitFollowUps(approved.RestoreProfiles(await _analyze(approved, progress, cts.Token)));
            cts.Token.ThrowIfCancellationRequested();
            timer.Stop();
            string text = prefix + body;
            string status = question is not null
                ? $"AI-generated; verify before cleaning. Answered from the same {(comparison is not null || wasComparison ? "comparison" : approved.IsStandaloneQuestion ? "conversation (no scan shared)" : "folder summary")}."
                : comparison is null ? $"AI-generated; verify before cleaning. {approved.RestoreProfiles(approved.Basis)}"
                : $"AI-generated; verify before cleaning. Based on the {approved.FolderCount} largest folder changes since {comparison.Baseline.CapturedAt.LocalDateTime:g}.";
            if (ReferenceEquals(_snapshot, snapshot) && approved.Kind is { } kind && (question is null || !wasComparison))
            {
                var basis = question is null ? approved : conversationPayload ?? approved;
                _insights[(kind, kind == AnalysisKind.SelectedFolder ? key.Folder : null)] = new(basis, text, questions, status);
                if (AutoSummarize) _insightsEnabled = true;
            }
            if (ReferenceEquals(_snapshot, snapshot) && comparisonKey is not null)
                _comparisonInsights[comparisonKey] = new(question is null ? approved : conversationPayload ?? approved, text, questions, status);
            if (Display())
            {
                _conversation = text;
                if (question is null || conversationPayload is null)
                {
                    _conversationPayload = approved;
                    _conversationIsComparison = comparison is not null;
                    _conversationComparisonKey = comparisonKey;
                }
                AnalysisText = text;
                foreach (var suggestion in questions) FollowUps.Add(suggestion);
                AnalysisStatus = status;
            }
            answered = true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !sent)
        {
            if (Display()) AnalysisStatus = question is null ? $"{subject} cancelled. Nothing was sent." : "Question cancelled. Nothing was sent.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (Display())
            {
                if (_pendingAnalysis is { } partial) AnalysisText = prefix + CopilotResponse.SplitFollowUps(partial).Body;
                AnalysisStatus = "Analysis stopped (cancelled or timed out). Any partial advice is incomplete. Sent data cannot be recalled.";
            }
        }
        catch (OperationCanceledException)
        {
            if (Display()) AnalysisStatus = CopilotStopped;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or TimeoutException
            or System.ComponentModel.Win32Exception or Microsoft.Copilot.RemoteRpcException
            or UnauthorizedAccessException or System.Text.Json.JsonException or AggregateException)
        {
            if (Display())
            {
                AnalysisStatus = CopilotUnavailable;
                AnalysisText = question is null
                    ? $"## {subject} unavailable\n\n{CopilotCli.FailureHelp(ex)}"
                    : $"{prefix}**Copilot could not answer.**\n\n{CopilotCli.FailureHelp(ex)}";
            }
        }
        finally
        {
            timer.Stop();
            _pendingAnalysis = null;
            _analysisCancellation = null;
            _analysisIsComparison = false;
            // A failed or cancelled follow-up keeps the earlier suggestions so another can be tried.
            if (!answered && question is not null && Display() && FollowUps.Count == 0)
                foreach (var suggestion in previousFollowUps) FollowUps.Add(suggestion);
            IsAnalyzing = false;
            if (answered && !_conversationIsComparison) StartInsights();
        }
    }

    private void CancelAnalysis_Click(object sender, RoutedEventArgs e)
    {
        _analysisCancellation?.Cancel();
        _insightCancellation?.Cancel();
        AnalysisStatus = IsAnalyzing ? "Stopping Copilot..." : "Remaining insights cancelled. Completed answers are still available.";
    }

    private void InsightsMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = InsightsMenuButton.ContextMenu;
        menu.PlacementTarget = InsightsMenuButton;
        menu.IsOpen = true;
    }

    private void AnalysisTypes_Click(object sender, RoutedEventArgs e) => ShowInfo("What each analysis does",
        "Pick a question to see its own answer and follow-up questions. With Auto-summary on, the first answer is followed by background requests for the other whole-scan questions. Completed answers are kept for this scan and shown only when selected. " +
        "\"Explain this folder\" runs only when you choose it for a folder you selected or opened. The line above each answer names the drive, folder or changes it is about; browsing the map or table does not change it. With Auto-summary off, use Review & summarize to preview and send a missing answer.\n\n" +
        string.Join("\n\n", AnalysisType.Available.Select(t => $"{t.Name}\n{t.Examines} {t.Limits}")) +
        "\n\nNot available, because they need data the scanner does not capture:\n" +
        string.Join("\n", AnalysisType.Unavailable.Select(t => $"•  {t.Name}: needs {t.MissingData}")) +
        "\n\nEvery analysis shares at most 100 folders with sizes and file counts, never file contents or individual file names. Profile masking applies to every analysis, " +
        "and Review & summarize always shows the exact message first. Advice is read-only: DiskVibe never deletes or changes files.");

    private void Privacy_Click(object sender, RoutedEventArgs e) => ShowInfo("Privacy & accounting",
        "Scanning is read-only and local. Standard mode reads filesystem metadata. Fast MFT reads raw NTFS metadata records; these can contain small resident-file bytes, which are never interpreted, retained in results, or sent to AI. It never opens user files or performs cleanup.\n\n" +
        "When Auto-summary is on, completing a scan sends the selected analysis first, then obtains the other whole-scan insights in the background. Choosing \"Explain this folder\" also sends the folder you selected or opened. Browsing, selecting folders and \"Show in map\" never send anything. Each request contains up to 100 folders with sizes and file counts, plus drive metadata and accounting notes. Listed Git repositories include locally prepared remote status, metadata paths and measured Git sizes; remote names, URLs and Git errors are never sent. Profile names in \\Users\\ paths are masked; other names are not anonymized. The drive root itself is not listed. Turning automatic sharing off stops remaining requests.\n\n" +
        "Git candidates are found from .git files and directories during scanning, then checked with up to eight local Git processes. No remote is contacted. Git is optional: failed checks show git · unchecked. Git storage is measured only when its metadata directory is in this scan; worktrees may share it. Remote configuration is not proof of backup and does not make .git safe to delete.\n\n" +
        "Turn automatic summaries off before scanning to keep the scan local. Comparing also sends both scans' totals and up to 100 masked folder changes when Auto-summary is on; otherwise it stays local until you review a message. Completed comparison answers and conversations are cached for this scan. Review & summarize always opens an exact-message preview and requires confirmation. A follow-up question resends the same folder summary the conversation already shared, together with the question and the earlier answer. Ask Copilot on This PC also works without a scan: only your typed disk question and earlier answer are sent, with no automatic anonymization. No shell, file, MCP, skill, or extension tools are exposed. Every permission request is rejected. AI text is untrusted advice, not an action.\n\n" +
        "Total sizes include everything scanned inside a folder. Direct sizes count only the files directly inside it. The map uses non-overlapping immediate children plus direct files. Never add nested total sizes.\n\n" +
        "Logical lengths differ from allocated storage: compression, sparse files, filesystem metadata and skipped reparse paths affect accounting. Standard mode may count hard links repeatedly. Fast MFT counts each file ID once at its first reachable long path, excludes alternate streams and NTFS internal records, and can expose protected-folder names. Scans are not point-in-time filesystem snapshots.\n\n" +
        "Symbolic links, junctions and cloud/virtual reparse paths are not followed. They may contain data not represented here. No cloud placeholders are deliberately opened.\n\n" +
        $"DiskVibe keeps full scan results in memory. Completed scans are also saved on this PC for comparisons, unless you turn that off in Scan history: drive name, capacity and free space, scan time and method, totals and error counts, and the paths and sizes of up to {_history.MaxFolders:N0} of the largest folders. No file names or contents are saved. Fast MFT scans can include protected folder names. Comparison messages share up to {ScanComparison.DefaultLargestChanges} folder changes and both scans' totals, never the whole saved history file. \"What changed? Ask Copilot\" lets you preview those messages.\n\n" +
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
        var dialog = CreateCopilotHelpWindow();
        dialog.Owner = this;
        dialog.ShowDialog();
    }

    internal Window CreateCopilotHelpWindow()
    {
        var text = new System.Windows.Controls.TextBox
        {
            Text = ("AI is optional. DiskVibe uses your installed GitHub Copilot CLI and existing GitHub sign-in. " +
                "It does not bundle a CLI, collect passwords, or require a Microsoft account. You need Copilot access for your GitHub account.\n\n" +
                $"1. Install or find the CLI\n\n{CopilotCli.InstallationHelp}\n\n" +
                $"2. Sign in and test a basic query\n\n{CopilotCli.ConnectionHelp}\n\n" +
                $"3. Return and retry\n\n{CopilotCli.ReturnHelp}").Replace("`", "").Replace("**", ""),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12)
        };
        AutomationProperties.SetName(text, "Copilot installation, sign-in, test query, and retry instructions. Select text to copy commands.");
        var documentation = new System.Windows.Controls.Button { Content = "GitHub CLI documentation", Margin = new Thickness(0, 0, 12, 0) };
        documentation.Click += OpenCopilotDocumentation_Click;
        var close = new System.Windows.Controls.Button { Content = "Close", IsCancel = true };
        var actions = new System.Windows.Controls.WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(documentation);
        actions.Children.Add(close);
        var content = new System.Windows.Controls.DockPanel { Margin = new Thickness(20) };
        System.Windows.Controls.DockPanel.SetDock(actions, System.Windows.Controls.Dock.Bottom);
        content.Children.Add(actions);
        content.Children.Add(text);
        var dialog = new Window
        {
            Title = "Copilot setup & sign-in help", Width = 760, Height = 620, MinWidth = 460, MinHeight = 360,
            Content = content, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush");
        dialog.SourceInitialized += (_, _) => NativeWindow.ApplyTheme(dialog, IsLightTheme);
        return dialog;
    }

    private void OpenCopilotDocumentation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli") { UseShellExecute = true });
        }
        catch (Win32Exception ex) { Notice = $"Could not open your browser: {ex.Message}. Visit GitHub Docs and search for Copilot CLI setup."; }
    }

    private async void RecheckCopilot_Click(object sender, RoutedEventArgs e) => await RecheckCopilotAsync();

    internal async Task RecheckCopilotAsync()
    {
        if (_checkingCopilot || _lifetime.IsCancellationRequested) return;
        _checkingCopilot = true;
        Notify(nameof(CanRecheckCopilot));
        CopilotCheckText = "Checking the Copilot CLI and sign-in. No scan data is sent...";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await _checkCopilot(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            CopilotCheckText = "Copilot CLI is responding and signed in. No AI query or scan data was sent. " +
                "Use Review & summarize, What changed? Ask Copilot, or ask your question again to retry.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            CopilotCheckText = "Copilot check timed out. Test the basic query in PowerShell using the setup help, then re-check.";
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException
            or HttpRequestException or TimeoutException or Win32Exception or Microsoft.Copilot.RemoteRpcException
            or UnauthorizedAccessException or System.Text.Json.JsonException or AggregateException)
        {
            CopilotCheckText = $"Copilot check failed: {ex.Message}. Follow the setup help, then re-check.";
        }
        finally
        {
            _checkingCopilot = false;
            Notify(nameof(CanRecheckCopilot));
        }
    }

    private void Updates_Click(object sender, RoutedEventArgs e) =>
        new UpdatesWindow(!IsScanning && !CanCancelAnalysis && !_loadingComparison) { Owner = this }.ShowDialog();

    private void BackToDrives_Click(object sender, RoutedEventArgs e)
    {
        StopScan();
        ShowDrives = true;
    }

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
        // A click is a press and release on the same card, outside its buttons.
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
    public const string HugeFileLabel = "One huge file";
    public const string HugeFileHint = "This folder directly contains exactly one file, with no files in its subfolders. "
        + "The file is at least 32 MiB and either at least 256 MiB or at least 5% of all data found by this scan. "
        + "This label does not change while browsing. No file name or contents were collected.";
    public long ScannedBytes { get; init; }
    public bool HasSingleHugeFile => !IsMissing && Folder.IsSingleHugeFileFolder(ScannedBytes);
    public string GitLabel => Folder.Git?.Label ?? "";
    public string GitDescription => Folder.Git?.Description ?? "";
    public bool HasGit => Folder.Git is not null;
    public Brush GitBackground => GitBadge.Background(Folder.Git?.RemoteStatus ?? GitRemoteStatus.Unchecked);
    public Brush GitForeground => GitBadge.Foreground(Folder.Git?.RemoteStatus ?? GitRemoteStatus.Unchecked);
    public long? GitStorageBytes => Folder.Git?.StorageBytes;
    public string GitStorageLabel => Folder.Git is not { } git ? "" : git.StorageBytes is { } bytes
        ? ByteSize.Format(bytes) + (git.StorageIncomplete ? " (partial)" : "") + (git.SharedStorage ? " *" : "") : "unknown";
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
    /// <summary>The folder's part of the folder that holds it; empty when there is nothing to compare with.</summary>
    public string ShareText
    {
        get
        {
            if (IsMissing || Folder.Parent is not { RecursiveBytes: > 0 } parent) return "";
            double percent = 100.0 * RecursiveBytes / parent.RecursiveBytes;
            string share = RecursiveBytes == 0 ? "0%" : percent < 0.1 ? "less than 0.1%" : percent < 10 ? $"{percent:0.#}%" : $"{percent:0}%";
            return $"{share} of {parent.Name}";
        }
    }
    /// <summary>Why the size shown may be wrong or missing; empty when the folder was fully read.</summary>
    public string Caution => Change?.Kind switch
    {
        FolderChangeKind.Removed => "Only in the earlier scan; this scan did not find it.",
        FolderChangeKind.NotFound => "Not found in this scan, which could not fully read the folder holding it.",
        _ => Folder.Incomplete ? "Partial: some areas inside could not be read, so this folder can be larger."
            : Change?.Incomplete == true ? "Partly unreadable in one of the compared scans, so the change may come from unreadable areas." : ""
    };
    public string CountsText => IsMissing ? ""
        : $"Files directly inside: {DirectLabel} ({Folder.DirectFileCount:N0})  •  All files: {FileCount:N0}";
    /// <summary>A confirmed change large enough for the comparison summary to name.</summary>
    public bool IsLargeChange { get; init; }
    public string BeforeLabel => Change is null ? "" : Change.Kind == FolderChangeKind.Added ? "—" : Change.BeforeText();
    public long BeforeBytes => Change is null ? 0 : Change.Before ?? Change.BeforeBound ?? 0;
    public string ChangeLabel => Change is null ? "" : Change.Kind == FolderChangeKind.Added ? Change.ChangeText() + " (new)" : Change.ChangeText();
    public long ChangeBytes => Change?.Delta ?? 0;
    public string ChangeHint => Change is null ? "" : $"{Change.BeforeText()} → {Change.AfterText()}: {ChangeLabel}. {(Change.IsApproximate || Change.IsUnknown
        ? "The scans cannot tell exactly how much this folder changed." : "Includes every change inside this folder.")}";
}
