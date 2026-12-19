using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DiskVibe.Core;

/// <summary>Average and peak of one metric, over the samples in which Windows reported it.</summary>
public sealed record MetricSummary(int Samples, double Average, double Peak);

/// <summary>What one physical disk did while a scan ran.</summary>
public sealed record DiskScanActivity(string Label, bool HoldsScannedDrive)
{
    public MetricSummary? Active { get; init; }
    public MetricSummary? Read { get; init; }
    public MetricSummary? Write { get; init; }
    public MetricSummary? Transfers { get; init; }
    public MetricSummary? Response { get; init; }
}

/// <summary>
/// Collects the disk activity sampled while one scan runs. Memory is bounded by the number of disks, whatever the scan
/// length. DiskVibe's own process I/O is measured exactly between the start and the end of the scan.
/// </summary>
public sealed class ScanActivityRecorder(string root, string method, TimeSpan sampleInterval, ProcessIo? startIo = null)
{
    private readonly Dictionary<string, DiskTotals> _disks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private int _unavailable;
    private string? _unavailableReason;

    public string Root => root;
    public string Method => method;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public int Samples { get; private set; }

    public void Add(ActivitySample sample)
    {
        Samples++;
        if (sample.DiskError is { } error)
        {
            _unavailable++;
            _unavailableReason = error;
            return;
        }
        foreach (var disk in sample.Disks)
        {
            if (!_disks.TryGetValue(disk.Instance, out var totals)) _disks[disk.Instance] = totals = new();
            totals.Add(disk);
        }
    }

    /// <param name="elapsed">The scanner's own duration when known; otherwise the time since recording started.</param>
    public ScanActivityReport Complete(string outcome, TimeSpan? elapsed = null, ProcessIo? endIo = null)
    {
        var disks = _disks.Values.Select(t => t.Summarize(root))
            .OrderByDescending(d => d.HoldsScannedDrive).ToArray();
        return new(root, method, outcome, StartedAt, elapsed ?? _timer.Elapsed, sampleInterval, Samples, disks)
        {
            DiskVibeIo = startIo is { } start && endIo is { } end ? end.Since(start) : null,
            UnavailableSamples = _unavailable,
            UnavailableReason = _unavailableReason
        };
    }

    private sealed class DiskTotals
    {
        private DiskActivity _latest = new("");
        private readonly Accumulator _active = new(), _read = new(), _write = new(), _transfers = new(), _response = new();

        public void Add(DiskActivity disk)
        {
            _latest = disk;
            _active.Add(disk.ActivePercent);
            _read.Add(disk.ReadBytesPerSecond);
            _write.Add(disk.WriteBytesPerSecond);
            _transfers.Add(disk.TransfersPerSecond);
            // Weighted by requests, so idle seconds (no requests, 0 ms) do not lower the average per request.
            _response.Add(disk.ResponseMilliseconds, disk.TransfersPerSecond ?? 1);
        }

        public DiskScanActivity Summarize(string root) => new(_latest.Label, _latest.Holds(root))
        {
            Active = _active.Summary, Read = _read.Summary, Write = _write.Summary,
            Transfers = _transfers.Summary, Response = _response.Summary
        };
    }

    private sealed class Accumulator
    {
        private int _count;
        private double _sum, _weight, _peak;

        public void Add(double? value, double weight = 1)
        {
            if (value is not { } v || weight <= 0) return;
            _count++;
            _sum += v * weight;
            _weight += weight;
            _peak = Math.Max(_peak, v);
        }

        public MetricSummary? Summary => _count == 0 ? null : new(_count, _sum / _weight, _peak);
    }
}

/// <summary>A local, plain-text record of the disk activity observed during one scan. It is never uploaded.</summary>
public sealed record ScanActivityReport(
    string Root, string Method, string Outcome, DateTimeOffset StartedAt, TimeSpan Elapsed,
    TimeSpan SampleInterval, int Samples, IReadOnlyList<DiskScanActivity> Disks)
{
    /// <summary>DiskVibe's own I/O between the start and end of the scan, across all drives.</summary>
    public ProcessIo? DiskVibeIo { get; init; }
    public int UnavailableSamples { get; init; }
    public string? UnavailableReason { get; init; }
    /// <summary>Explanations for the scanned drive's disk, such as volumes that share it or a virtual disk's host.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    private string Drive => Root.TrimEnd('\\');

    /// <summary>One line about the disk that holds the scanned drive, for the results page.</summary>
    public string Headline
    {
        get
        {
            if (Samples == 0) return "The scan ended before the first disk sample; only DiskVibe's own I/O was recorded.";
            if (Disks.Count == 0) return $"Disk counters were unavailable during this scan. {UnavailableReason}";
            var disk = Disks.FirstOrDefault(d => d.HoldsScannedDrive);
            string prefix = disk is null ? $"The disk holding {Drive} was not identified. Busiest disk: " : "";
            disk ??= Disks.MaxBy(d => d.Active?.Average ?? -1)!;
            return $"{prefix}{disk.Label}: active time {Describe(disk.Active, ActivityFormat.Percent)}; " +
                $"read {Describe(disk.Read, ActivityFormat.Rate)}; response {ResponseText(disk)}.";
        }
    }

    public string ToText()
    {
        var text = new StringBuilder();
        text.AppendLine("DiskVibe scan activity report");
        text.AppendLine($"Drive: {Root}");
        text.AppendLine($"Scan method: {Method}");
        text.AppendLine($"Outcome: {Outcome}");
        text.AppendLine($"Started: {StartedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)}");
        text.AppendLine($"Duration: {ActivityFormat.Seconds(Elapsed)}");
        text.AppendLine($"Disk samples: {Samples:N0}, one every {ActivityFormat.Seconds(SampleInterval)}. Whole-disk counters include every app and Windows.");
        if (UnavailableSamples > 0) text.AppendLine($"Disk counters were unavailable in {UnavailableSamples:N0} samples: {UnavailableReason}");
        foreach (var disk in Disks)
        {
            text.AppendLine();
            text.AppendLine(disk.HoldsScannedDrive ? $"{disk.Label}, holds the scanned drive" : disk.Label);
            text.AppendLine($"  Active time: {Describe(disk.Active, ActivityFormat.Percent)}");
            text.AppendLine($"  Read: {Describe(disk.Read, ActivityFormat.Rate)}");
            text.AppendLine($"  Write: {Describe(disk.Write, ActivityFormat.Rate)}");
            text.AppendLine($"  I/O operations: {Describe(disk.Transfers, ActivityFormat.PerSecond)}");
            text.AppendLine($"  Response time: {ResponseText(disk)}");
        }
        if (Notes.Count > 0) text.AppendLine();
        foreach (var note in Notes) text.AppendLine($"Note: {note}");
        text.AppendLine();
        text.AppendLine("DiskVibe process I/O during the scan, all drives (includes cached reads and directory listings):");
        text.AppendLine(DiskVibeIo is { } io
            ? $"  read {ByteSize.Format((long)Math.Min(io.ReadBytes, long.MaxValue))}, write {ByteSize.Format((long)Math.Min(io.WriteBytes, long.MaxValue))}, other {ByteSize.Format((long)Math.Min(io.OtherBytes, long.MaxValue))}"
            : "  not reported by Windows");
        text.AppendLine();
        text.Append("Active time is the share of time a disk had at least one request in progress. 100% means continuously busy, ")
            .Append("not necessarily at maximum throughput; compare it with the throughput, I/O operations and response time.");
        return text.ToString();
    }

    private static string Describe(MetricSummary? metric, Func<double?, string> format)
        => metric is null ? "not reported" : $"average {format(metric.Average)}, peak {format(metric.Peak)}";

    /// <summary>A disk that served no requests has no response time to report.</summary>
    private static string ResponseText(DiskScanActivity disk) => disk.Response is null && disk.Transfers is { Peak: 0 }
        ? "no requests" : Describe(disk.Response, ActivityFormat.Milliseconds);
}
