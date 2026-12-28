using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DiskVibe.Core;

namespace DiskVibe;

/// <summary>
/// The optional, local disk-activity monitor. While running, it samples Windows disk counters on a background thread at a
/// fixed cadence, keeps one minute of history per disk, and records the activity observed during each scan.
/// Nothing is sampled while it is off, and nothing it measures leaves the PC.
/// </summary>
public sealed class DiskActivityMonitor : INotifyPropertyChanged, IDisposable
{
    internal const int HistoryLength = 60;
    private readonly Func<IDiskActivitySource> _createSource;
    private readonly Func<IEnumerable<VolumeInfo>> _drives;
    private CancellationTokenSource? _loop;
    private ScanActivityRecorder? _recorder;
    private bool _isRunning, _recorderObserved, _showGraphs;
    private string _status = "", _diskError = "", _processText = "", _scanContext = "";
    private string _pressureText = "", _pressureDetail = "", _pressureBrief = "";
    private ScanActivityReport? _lastReport;
    private VirtualDiskBacking? _scanBacking;

    public DiskActivityMonitor(Func<IDiskActivitySource> createSource, Func<IEnumerable<VolumeInfo>> drives, TimeSpan? interval = null)
    {
        _createSource = createSource;
        _drives = drives;
        Interval = interval ?? TimeSpan.FromSeconds(1);
        VisibleDisks = CollectionViewSource.GetDefaultView(Disks);
        VisibleDisks.Filter = item => _recorder is null || ((DiskActivityRow)item).Disk.Holds(_recorder.Root)
            || IsBackingDisk(((DiskActivityRow)item).Disk);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Raised once when a disk starts or stops responding slowly, with the text to announce; never for single samples.</summary>
    public event Action<string>? PressureChanged;
    public TimeSpan Interval { get; }
    /// <summary>One row per physical disk, in disk-number order.</summary>
    public ObservableCollection<DiskActivityRow> Disks { get; } = [];
    public ICollectionView VisibleDisks { get; }
    public bool HasScanDisk => _recorder is not { } recorder || Disks.Any(r => r.Disk.Holds(recorder.Root));
    public string ScanBackingNotice
    {
        get
        {
            if (_scanBacking is not { } backing) return "";
            string missing = string.Join(", ", backing.DiskNumbers.Where(n => !Disks.Any(r => r.Disk.Number == n)).Select(n => $"Disk {n}"));
            return (backing.Error is { } error ? $"Backing disk lookup: {error} " : "")
                + (missing.Length > 0 ? $"No performance counters reported yet for backing {missing}. " : "")
                + (backing.DiskNumbers.Count > 0
                    ? "Identified backing disks are included below when available. Their activity includes other drives and apps; do not add it to the virtual disk's activity."
                    : "");
        }
    }
    public string ScanLoadExplanation
    {
        get
        {
            if (!IsRunning) return "Turn on Monitor performance to see whether storage is holding up the scan.";
            var busy = VisibleDisks.Cast<DiskActivityRow>().Where(r => r.Disk.ActivePercent >= DiskPressure.BusyPercent).ToArray();
            return busy.Length == 0 ? "Disk activity does not currently identify a storage bottleneck."
                : string.Join(" ", busy.Select(r => $"{r.Label} is {r.Active} active, with response time {r.Response}."))
                    + " Small metadata requests can keep storage busy even at low MiB/s; this does not prove which app is responsible.";
        }
    }
    public string ScanDiskUnavailable => _recorder is { } recorder
        ? $"Windows has not identified a local physical disk holding {recorder.Root.TrimEnd('\\')}. Network and optical drives have no local disk row."
        : "";
    public bool IsRunning
    {
        get => _isRunning;
        private set { if (Set(ref _isRunning, value)) Notify(nameof(ToggleText)); }
    }
    /// <summary>Whether the panel shows graphs and every counter instead of one line per disk. Applies to every place the panel appears.</summary>
    public bool ShowGraphs { get => _showGraphs; set => Set(ref _showGraphs, value); }
    public string ToggleText => IsRunning ? "Stop monitoring" : "Monitor performance";
    public string Status { get => _status; private set => Set(ref _status, value); }
    /// <summary>Why whole-disk counters are unavailable; empty while they are read.</summary>
    public string DiskError
    {
        get => _diskError;
        private set { if (Set(ref _diskError, value)) Notify(nameof(HasDiskError)); }
    }
    public bool HasDiskError => DiskError.Length > 0;
    /// <summary>Which disks are continuously busy and responding slowly, one sentence each; empty while none is.</summary>
    public string PressureText
    {
        get => _pressureText;
        private set { if (Set(ref _pressureText, value)) Notify(nameof(HasPressure)); }
    }
    public bool HasPressure => PressureText.Length > 0;
    /// <summary>What that means for the user and where Windows can show more.</summary>
    public string PressureDetail { get => _pressureDetail; private set => Set(ref _pressureDetail, value); }
    /// <summary>The same in one short line, for the title bar.</summary>
    public string PressureBrief { get => _pressureBrief; private set => Set(ref _pressureBrief, value); }
    public string ProcessText { get => _processText; private set => Set(ref _processText, value); }
    /// <summary>The running scan's drive and method, so activity can be matched to it; empty when no scan runs.</summary>
    public string ScanContext
    {
        get => _scanContext;
        private set { if (Set(ref _scanContext, value)) Notify(nameof(IsScanning)); }
    }
    public bool IsScanning => ScanContext.Length > 0;
    /// <summary>The activity observed during the latest scan, when monitoring ran at some point during it.</summary>
    public ScanActivityReport? LastReport
    {
        get => _lastReport;
        private set
        {
            _lastReport = value;
            Notify();
            Notify(nameof(HasReport));
            Notify(nameof(ReportHeadline));
        }
    }
    public bool HasReport => LastReport is not null;
    public string ReportHeadline => LastReport is { } report
        ? $"Last scan: {report.Root.TrimEnd('\\')}, {report.Method}, {report.Outcome.ToLowerInvariant()} after {ActivityFormat.Seconds(report.Elapsed)}. {report.Headline}"
        : "";

    public void Toggle()
    {
        if (IsRunning) Stop();
        else Start();
    }

    public void Start()
    {
        if (IsRunning) return;
        IsRunning = true;
        Status = "Starting...";
        DiskError = "";
        ProcessText = "DiskVibe (this app, all drives): measuring...";
        if (_recorder is not null) _recorderObserved = true;
        var loop = new CancellationTokenSource();
        _loop = loop;
        _ = RunAsync(loop);
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _loop?.Cancel();
        _loop = null;
        IsRunning = false;
        Status = "";
        DiskError = "";
        ProcessText = "";
        Disks.Clear();
        RefreshVisibleDisks();
        UpdatePressure();
    }

    /// <summary>Starts recording a scan. Samples are added only while monitoring runs.</summary>
    public void BeginScan(string root, string method)
    {
        _scanBacking = null;
        Notify(nameof(ScanBackingNotice));
        _recorder = new ScanActivityRecorder(root, method, Interval, ProcessIo.Current());
        _recorderObserved = IsRunning;
        ScanContext = $"Scanning {root.TrimEnd('\\')} with {method}. Samples taken during the scan are shaded.";
        foreach (var row in Disks) Update(row, row.Disk, true, sampled: false);
        RefreshVisibleDisks();
        UpdatePressure();
        LastReport = null;
    }

    public void SetScanBacking(VirtualDiskBacking backing)
    {
        if (_recorder is null) return;
        _scanBacking = backing;
        Notify(nameof(ScanBackingNotice));
        foreach (var row in Disks) Update(row, row.Disk, true, sampled: false);
        RefreshVisibleDisks();
        UpdatePressure();
    }

    private bool IsBackingDisk(DiskActivity disk) => disk.Number is { } number
        && _scanBacking?.DiskNumbers.Contains(number) == true;

    /// <summary>Ends the scan's recording. A report is kept only when monitoring ran at some point during the scan.</summary>
    public void EndScan(string outcome, TimeSpan? elapsed = null)
    {
        if (_recorder is { } recorder && (_recorderObserved || recorder.Samples > 0))
            LastReport = recorder.Complete(outcome, elapsed, ProcessIo.Current()) with
            {
                Notes = Disks.Where(r => (r.IsScanTarget || IsBackingDisk(r.Disk)) && r.HasNote)
                    .Select(r => $"{r.Label}: {r.Note}").Concat(ScanBackingNotice.Length > 0 ? [ScanBackingNotice] : []).ToArray()
            };
        _recorder = null;
        _scanBacking = null;
        Notify(nameof(ScanBackingNotice));
        _recorderObserved = false;
        ScanContext = "";
        foreach (var row in Disks) Update(row, row.Disk, false, sampled: false);
        RefreshVisibleDisks();
        UpdatePressure();
    }

    private async Task RunAsync(CancellationTokenSource loop)
    {
        IDiskActivitySource? source = null;
        try
        {
            // Opening counters and sampling run off the UI thread; results are applied on the thread that started monitoring.
            source = await Task.Run(_createSource, loop.Token);
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(loop.Token))
            {
                var sample = await Task.Run(source.Sample, loop.Token);
                if (loop.IsCancellationRequested) break;
                Apply(sample);
            }
        }
        catch (OperationCanceledException) when (loop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // The monitor is optional: a failure is shown in its panel and never affects scanning or browsing.
            if (ReferenceEquals(_loop, loop)) Fail(ex.Message);
        }
        finally { source?.Dispose(); }
    }

    /// <summary>Sampling ended on its own: no value or verdict from before may look current.</summary>
    internal void Fail(string reason)
    {
        DiskError = $"Disk monitoring stopped: {reason}";
        Status = "";
        ProcessText = "";
        foreach (var row in Disks)
        {
            ShowUnavailable(row, _recorder is not null);
            row.Pressure.Close();
        }
        UpdatePressure();
    }

    /// <summary>Shows one sample. Metrics Windows did not report stay "n/a"; a failed read never becomes zero activity.</summary>
    internal void Apply(ActivitySample sample)
    {
        if (!IsRunning) return;
        _recorder?.Add(sample);
        bool scanning = _recorder is not null;
        DiskError = sample.DiskError ?? "";
        Status = $"Live, updated every {Interval.TotalSeconds:0.#} s. Stays on this PC.";
        if (sample.DiskError is null)
        {
            var present = sample.Disks.Select(d => d.Instance).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = Disks.Count - 1; i >= 0; i--)
                if (!present.Contains(Disks[i].Instance)) Disks.RemoveAt(i);
            for (int i = 0; i < sample.Disks.Count; i++)
            {
                var disk = sample.Disks[i];
                var row = Disks.FirstOrDefault(r => string.Equals(r.Instance, disk.Instance, StringComparison.OrdinalIgnoreCase));
                if (row is null) Disks.Insert(Math.Min(i, Disks.Count), row = new DiskActivityRow(disk.Instance));
                Update(row, disk, scanning);
            }
        }
        else
        {
            foreach (var row in Disks) ShowUnavailable(row, scanning);
        }
        RefreshVisibleDisks();
        UpdatePressure(sampled: true);
        ProcessText = sample.ProcessRate is { } rate
            ? $"DiskVibe (this app, all drives): read {ActivityFormat.Rate(rate.ReadBytesPerSecond)}, write {ActivityFormat.Rate(rate.WriteBytesPerSecond)}, other {ActivityFormat.Rate(rate.OtherBytesPerSecond)}"
            : sample.Process is null ? "DiskVibe's own I/O: not reported by Windows." : "DiskVibe (this app, all drives): measuring...";
    }

    /// <summary>
    /// Judges every disk and refreshes the notice. A scan can explain the load of the disk it reads, and of any virtual disk
    /// involved, because Windows does not tell which disk stores a virtual one. Those disks are not judged while it runs.
    /// </summary>
    private void UpdatePressure(bool sampled = false)
    {
        var media = Disks.ToDictionary(r => r, r => MediaOf(r.Disk));
        bool Separate(DiskActivityRow row) => media[row] is not (DriveMedia.Unknown or DriveMedia.Virtual);
        var target = _recorder is { } recorder ? Disks.FirstOrDefault(r => r.Disk.Holds(recorder.Root)) : null;
        bool targetSeparate = target is not null && Separate(target);
        var changes = new List<string>();
        foreach (var row in Disks)
        {
            var before = row.PressureState;
            row.Pressure.SetScanning(_recorder is not null && !(targetSeparate && row != target && Separate(row)));
            if (sampled) row.Pressure.Add(row.Disk, media[row]);
            if (!row.RefreshPressure()) continue;
            string change = row.IsSlow ? $"{DiskPressure.SlowHeadline(row.Disk)} Other work may feel slower."
                : before == DiskPressureState.Slow ? DiskPressure.AfterSlow(row.Disk, row.PressureState) : "";
            if (change.Length > 0) changes.Add(change);
        }
        var slow = Disks.Where(r => r.IsSlow).ToArray();
        // The detail is set first, so it is complete when the notice appears.
        PressureDetail = slow.Length == 0 ? "" : "Other work may feel slower. To see what is using a disk, open Resource Monitor in Windows. DiskVibe can't tell."
            + (slow.Any(r => media[r] == DriveMedia.Virtual) ? " A virtual disk is stored on another disk, so its activity also appears there." : "");
        PressureBrief = DiskPressure.SlowBrief(slow.Select(r => r.Disk).ToArray());
        PressureText = string.Join(Environment.NewLine, slow.Select(r => DiskPressure.SlowHeadline(r.Disk)));
        if (changes.Count > 0) PressureChanged?.Invoke(string.Join(" ", changes));
    }

    private DriveMedia MediaOf(DiskActivity disk)
        => _drives().Where(d => disk.Holds(d.Root)).Select(d => d.Media).Distinct().ToArray() is [var only] ? only : DriveMedia.Unknown;

    /// <summary>Keeps a disk's identity and history, but shows its values as unavailable rather than stale or zero.</summary>
    private void ShowUnavailable(DiskActivityRow row, bool scanning)
        => Update(row, new DiskActivity(row.Disk.Instance) { Number = row.Disk.Number, Volumes = row.Disk.Volumes }, scanning);

    private void Update(DiskActivityRow row, DiskActivity disk, bool scanning, bool sampled = true)
    {
        var volumes = _drives().Where(d => disk.Holds(d.Root)).ToArray();
        var details = new List<string>();
        var notes = new List<string>();
        if (volumes.Select(v => v.MediaLabel).Distinct().ToArray() is [var media]) details.Add(media);
        if (disk.Volumes.Count == 0) details.Add("no drive letter");
        if (disk.Volumes.Count > 1)
        {
            details.Add($"{disk.Volumes.Count} volumes share this disk");
            notes.Add($"{string.Join(" and ", disk.Volumes)} are volumes on this one physical disk. They share its activity; the values are for the whole disk, not for each drive.");
        }
        if (volumes.Any(v => v.Media == DriveMedia.Virtual))
            notes.Add("A virtual disk is an image file stored on another disk, so its reads and writes also appear on that disk.");
        bool target = _recorder is { } recorder && disk.Holds(recorder.Root);
        if (target) details.Add("scanning");
        if (IsBackingDisk(disk))
        {
            details.Add("backing disk");
            notes.Add("Stores the scanned virtual disk. These whole-disk values include other activity; do not add them to the virtual disk's values.");
        }
        row.Update(disk, string.Join(" • ", details), string.Join(" ", notes), scanning, target, IsBackingDisk(disk), sampled);
    }

    private void RefreshVisibleDisks()
    {
        VisibleDisks.Refresh();
        Notify(nameof(HasScanDisk));
        Notify(nameof(ScanDiskUnavailable));
        Notify(nameof(ScanBackingNotice));
    }

    public void Dispose() => Stop();

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>One physical disk on the monitor, with its latest values and one minute of active-time history.</summary>
public sealed class DiskActivityRow(string instance) : INotifyPropertyChanged
{
    private readonly Queue<double?> _history = new();
    private readonly Queue<double?> _reads = new(), _writes = new(), _transfers = new(), _responses = new();
    private readonly Queue<bool> _marks = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Instance => instance;
    internal DiskActivity Disk { get; private set; } = new(instance);
    public string Label => Disk.Label;
    /// <summary>Storage type and sharing, such as "Hard disk • 2 volumes share this disk".</summary>
    public string Details { get; private set; } = "";
    /// <summary>Explains shared and virtual disks; empty when there is nothing to explain.</summary>
    public string Note { get; private set; } = "";
    public bool HasNote => Note.Length > 0;
    /// <summary>True while this disk holds the drive being scanned.</summary>
    public bool IsScanTarget { get; private set; }
    public bool IsScanBacking { get; private set; }
    public string ScanRole => IsScanBacking ? "Backing disk" : IsScanTarget ? "Scanned disk" : "";
    public string Active => ActivityFormat.Percent(Disk.ActivePercent);
    public string Read => ActivityFormat.Rate(Disk.ReadBytesPerSecond);
    public string Write => ActivityFormat.Rate(Disk.WriteBytesPerSecond);
    public string Transfers => ActivityFormat.PerSecond(Disk.TransfersPerSecond);
    public string Response => ActivityFormat.Milliseconds(Disk.ResponseMilliseconds);
    internal DiskPressure Pressure { get; } = new();
    public DiskPressureState PressureState { get; private set; }
    /// <summary>What the disk's recent activity means, shown ahead of the measurements.</summary>
    public string PressureText => DiskPressure.Describe(PressureState);
    public bool IsSlow => PressureState == DiskPressureState.Slow;
    /// <summary>The few measurements shown per disk until graphs are requested.</summary>
    public string Overview => $"Active time {Active}  •  Read {Read}  •  Write {Write}";
    /// <summary>All metrics on one line, for narrow layouts.</summary>
    public string Summary => $"Read {Read}  •  Write {Write}  •  I/O {Transfers}  •  Response {Response}";
    /// <summary>Active time per sample, oldest first; null where Windows reported no value.</summary>
    public double?[] History { get; private set; } = [];
    public double?[] ReadHistory => _reads.ToArray();
    public double?[] WriteHistory => _writes.ToArray();
    public double?[] TransferHistory => _transfers.ToArray();
    public double?[] ResponseHistory => _responses.ToArray();
    public string ReadScale => $"Read (max {ActivityFormat.Rate(Peak(_reads))})";
    public string WriteScale => $"Write (max {ActivityFormat.Rate(Peak(_writes))})";
    public string TransferScale => $"I/O (max {ActivityFormat.PerSecond(Peak(_transfers))})";
    public string ResponseScale => $"Response (max {ActivityFormat.Milliseconds(Peak(_responses))})";
    /// <summary>Whether a scan was running at each history sample.</summary>
    public bool[] ScanMarks { get; private set; } = [];

    internal void Update(DiskActivity disk, string details, string note, bool scanning, bool target, bool backing = false, bool sampled = true)
    {
        Disk = disk;
        Details = details;
        Note = note;
        IsScanTarget = target;
        IsScanBacking = backing;
        if (sampled)
        {
            _history.Enqueue(disk.ActivePercent);
            Add(_reads, disk.ReadBytesPerSecond);
            Add(_writes, disk.WriteBytesPerSecond);
            Add(_transfers, disk.TransfersPerSecond);
            Add(_responses, disk.ResponseMilliseconds);
            _marks.Enqueue(scanning);
            while (_history.Count > DiskActivityMonitor.HistoryLength) _history.Dequeue();
            while (_marks.Count > DiskActivityMonitor.HistoryLength) _marks.Dequeue();
            History = _history.ToArray();
            ScanMarks = _marks.ToArray();
        }
        PropertyChanged?.Invoke(this, new(string.Empty));
    }

    /// <summary>Takes over the current verdict. Returns whether it changed.</summary>
    internal bool RefreshPressure()
    {
        if (PressureState == Pressure.State) return false;
        PressureState = Pressure.State;
        PropertyChanged?.Invoke(this, new(nameof(PressureText)));
        PropertyChanged?.Invoke(this, new(nameof(IsSlow)));
        return true;
    }

    private static double? Peak(IEnumerable<double?> values) => values.Max();

    private static void Add(Queue<double?> history, double? value)
    {
        history.Enqueue(value);
        while (history.Count > DiskActivityMonitor.HistoryLength) history.Dequeue();
    }
}

/// <summary>Task Manager style active-time graph from 0 to 100%, newest sample at the right. Samples taken during a scan are shaded.</summary>
public sealed class ActivityGraph : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = Register<IReadOnlyList<double?>>(nameof(Values), []);
    public static readonly DependencyProperty MarksProperty = Register<IReadOnlyList<bool>>(nameof(Marks), []);
    public static readonly DependencyProperty CapacityProperty = Register<int>(nameof(Capacity), DiskActivityMonitor.HistoryLength);
    public static readonly DependencyProperty StrokeProperty = Register<Brush?>(nameof(Stroke), null);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);
    public static readonly DependencyProperty MarkFillProperty = Register<Brush?>(nameof(MarkFill), null);
    public static readonly DependencyProperty MaximumProperty = Register<double>(nameof(Maximum), 100);

    public IReadOnlyList<double?> Values { get => (IReadOnlyList<double?>)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public IReadOnlyList<bool> Marks { get => (IReadOnlyList<bool>)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }
    public int Capacity { get => (int)GetValue(CapacityProperty); set => SetValue(CapacityProperty, value); }
    public Brush? Stroke { get => (Brush?)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public Brush? MarkFill { get => (Brush?)GetValue(MarkFillProperty); set => SetValue(MarkFillProperty, value); }
    /// <summary>Fixed scale, or zero to scale to the largest reported value in this history.</summary>
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    private static DependencyProperty Register<T>(string name, T value) => DependencyProperty.Register(name, typeof(T), typeof(ActivityGraph),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override Size MeasureOverride(Size available) => new(0, double.IsInfinity(available.Height) ? 28 : Math.Min(28, available.Height));

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 4 || height < 4) return;
        var bounds = new Rect(0, 0, width, height);
        dc.DrawRoundedRectangle(Track, null, bounds, 3, 3);
        // Strokes and shading stay inside the rounded track, even at the newest (right-edge) sample.
        dc.PushClip(new RectangleGeometry(bounds, 3, 3));
        var values = Values ?? [];
        var marks = Marks ?? [];
        int capacity = Math.Max(2, Math.Max(Capacity, values.Count));
        double step = width / (capacity - 1);
        double X(int i) => (capacity - values.Count + i) * step;
        double maximum = Maximum > 0 ? Maximum : Math.Max(1, values.Max() ?? 0);
        double Y(double value) => height - 1 - Math.Clamp(value, 0, maximum) / maximum * (height - 2);

        dc.PushOpacity(0.22);
        for (int i = 0; i < values.Count && i < marks.Count; i++)
        {
            if (!marks[i]) continue;
            int end = i;
            while (end + 1 < values.Count && end + 1 < marks.Count && marks[end + 1]) end++;
            double left = Math.Max(0, X(i) - step / 2), right = Math.Min(width, X(end) + step / 2);
            dc.DrawRectangle(MarkFill, null, new Rect(left, 0, Math.Max(1, right - left), height));
            i = end;
        }
        dc.Pop();

        var pen = Stroke is null ? null : new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round };
        for (int start = 0; start < values.Count; start++)
        {
            // Unreported samples leave gaps instead of being drawn as zero activity.
            if (values[start] is null) continue;
            int end = start;
            while (end + 1 < values.Count && values[end + 1] is not null) end++;
            var line = new StreamGeometry();
            var area = new StreamGeometry();
            using (var lineContext = line.Open())
            using (var areaContext = area.Open())
            {
                var first = new Point(X(start), Y(values[start]!.Value));
                lineContext.BeginFigure(first, false, false);
                areaContext.BeginFigure(new Point(first.X, height), true, true);
                areaContext.LineTo(first, false, false);
                for (int i = start + 1; i <= end; i++)
                {
                    var point = new Point(X(i), Y(values[i]!.Value));
                    lineContext.LineTo(point, true, true);
                    areaContext.LineTo(point, false, false);
                }
                if (start == end) lineContext.LineTo(new Point(first.X - Math.Min(step, 3), first.Y), true, false);
                areaContext.LineTo(new Point(X(end), height), false, false);
            }
            line.Freeze();
            area.Freeze();
            dc.PushOpacity(0.25);
            dc.DrawGeometry(Stroke, null, area);
            dc.Pop();
            dc.DrawGeometry(null, pen, line);
            start = end;
        }
        dc.Pop();
    }
}
