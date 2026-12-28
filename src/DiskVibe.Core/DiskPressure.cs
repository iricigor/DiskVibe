namespace DiskVibe.Core;

/// <summary>What a disk's recent activity means for the user.</summary>
public enum DiskPressureState
{
    /// <summary>Too few samples yet.</summary>
    Measuring,
    /// <summary>Windows did not report enough values to tell. Neither healthy nor a problem.</summary>
    Unavailable,
    /// <summary>Not continuously busy.</summary>
    Normal,
    /// <summary>Continuously busy, without a sustained slowdown.</summary>
    Busy,
    /// <summary>Continuously busy and responding slowly, long enough to be noticed in other work.</summary>
    Slow,
    /// <summary>DiskVibe's own scan can explain the load, so the disk is not judged.</summary>
    Scanning
}

/// <summary>
/// Judges one physical disk from its one-second samples. A disk is slow only when it is continuously busy and its measured
/// response time is high for most of ten seconds; 100% active time alone never is. Leaving that state takes longer and
/// needs clearly better values, so it does not flicker. This describes the current load, not the disk's health or its cause.
/// </summary>
public sealed class DiskPressure
{
    /// <summary>Active time from which a sample counts as busy, and below which it counts as recovered.</summary>
    public const double BusyPercent = 90, RecoveredPercent = 75;
    /// <summary>Samples judged, and how many of them must agree. Fewer usable samples than that give no verdict.</summary>
    public const int Window = 10, Required = 8;
    /// <summary>Samples judged for recovery, and how many of them must have recovered.</summary>
    public const int RecoveryWindow = 15, RecoveryRequired = 12;
    /// <summary>A busy disk stays "busy" until fewer than this many of the judged samples are.</summary>
    private const int StillBusy = 5;
    /// <summary>
    /// Samples ignored after a scan. The first one covers the end of the scan, and Windows can still be writing folder
    /// timestamps the scan caused.
    /// </summary>
    public const int SettleSamples = 5;

    private readonly Queue<Reading> _readings = new();
    private int _settling;
    private bool _closed;

    public DiskPressureState State { get; private set; }

    /// <summary>
    /// Response time from which a request counts as slow. Solid-state disks normally answer in well under a millisecond and
    /// hard disks in about ten, so they need different limits. Anything else, including an unknown type, uses the higher one.
    /// </summary>
    public static double SlowMilliseconds(DriveMedia media) => media is DriveMedia.Ssd or DriveMedia.Nvme ? 50 : 100;

    /// <summary>Adds one sample and judges the disk again. Samples taken during or just after a scan are ignored.</summary>
    public void Add(DiskActivity sample, DriveMedia media)
    {
        if (_closed || State == DiskPressureState.Scanning) return;
        if (_settling > 0)
        {
            _settling--;
            return;
        }
        _readings.Enqueue(Read(sample, SlowMilliseconds(media)));
        while (_readings.Count > RecoveryWindow) _readings.Dequeue();
        var recent = _readings.Skip(_readings.Count - Window).ToArray();
        // A busy second in which no request completed has no response time of its own. It supports measured slow responses,
        // but is no evidence of latency without them.
        bool measuredSlow = State == DiskPressureState.Slow || recent.Any(r => r.Slow);
        int usable = recent.Count(r => r.Usable || (r.Stalled && measuredSlow));
        int slow = measuredSlow ? recent.Count(r => r.Slow || r.Stalled) : 0;
        int busy = recent.Count(r => r.Busy);

        if (usable < Required)
            State = recent.Length - usable > Window - Required ? DiskPressureState.Unavailable : DiskPressureState.Measuring;
        else if (slow >= Required || (State == DiskPressureState.Slow && _readings.Count(r => r.Recovered) < RecoveryRequired))
            State = DiskPressureState.Slow;
        else
            State = busy >= (State == DiskPressureState.Busy ? StillBusy : Required) ? DiskPressureState.Busy : DiskPressureState.Normal;
    }

    /// <summary>
    /// Tells whether DiskVibe's own scan can load this disk. Nothing measured before or during such a scan counts afterwards:
    /// the disk is measured afresh when it ends.
    /// </summary>
    public void SetScanning(bool scanning)
    {
        if (_closed || scanning == (State == DiskPressureState.Scanning)) return;
        _settling = scanning ? 0 : SettleSamples;
        Reset(scanning ? DiskPressureState.Scanning : DiskPressureState.Measuring);
    }

    /// <summary>No more samples are coming, so the last verdict must not stay on screen.</summary>
    public void Close()
    {
        _closed = true;
        Reset(DiskPressureState.Unavailable);
    }

    private void Reset(DiskPressureState state)
    {
        _readings.Clear();
        State = state;
    }

    private static Reading Read(DiskActivity sample, double limit)
    {
        if (sample.ActivePercent is not { } active) return default;
        bool busy = active >= BusyPercent, relaxed = active < RecoveredPercent;
        // Windows reports a response time of zero when nothing completed.
        if (sample.TransfersPerSecond == 0) return new() { Usable = !busy, Busy = busy, Stalled = busy, Recovered = relaxed };
        if (sample.ResponseMilliseconds is not { } response || (response == 0 && sample.TransfersPerSecond is null)) return default;
        return new() { Usable = true, Busy = busy, Slow = busy && response >= limit, Recovered = relaxed || response < limit / 2 };
    }

    /// <summary>The state in a few words, shown for every disk.</summary>
    public static string Describe(DiskPressureState state) => state switch
    {
        DiskPressureState.Measuring => "Measuring...",
        DiskPressureState.Unavailable => "Unavailable: too few values from Windows",
        DiskPressureState.Normal => "No lasting slowdown",
        DiskPressureState.Busy => "Busy, but no lasting slowdown",
        DiskPressureState.Slow => "Busy and responding slowly",
        _ => "DiskVibe's scan can keep this disk busy"
    };

    /// <summary>What a slow disk is called and doing, such as "C: and D: share a disk that is continuously busy and responding slowly."</summary>
    public static string SlowHeadline(DiskActivity disk) => $"{Subject(disk)} is continuously busy and responding slowly.";

    /// <summary>All slow disks in one short line, for places without room for the full text.</summary>
    public static string SlowBrief(IReadOnlyList<DiskActivity> disks) => disks switch
    {
        [] => "",
        [var only] => $"{(only.Volumes is [var letter] ? letter : only.Label)} is busy and responding slowly",
        _ => $"{disks.Count} disks are busy and responding slowly"
    };

    /// <summary>What is said once when a slow disk leaves that state; empty when the user's own scan explains it.</summary>
    public static string AfterSlow(DiskActivity disk, DiskPressureState state) => state switch
    {
        DiskPressureState.Normal or DiskPressureState.Busy => $"{Subject(disk)} is no longer responding slowly.",
        DiskPressureState.Unavailable => $"{Subject(disk)} can no longer be checked for slowdowns.",
        _ => ""
    };

    private static string Subject(DiskActivity disk) => disk.Volumes.Count switch
    {
        0 => $"{disk.Label} (no drive letter)",
        1 => disk.Volumes[0],
        _ => $"{string.Join(", ", disk.Volumes.SkipLast(1))} and {disk.Volumes[^1]} share a disk that"
    };

    private readonly record struct Reading(bool Usable, bool Busy, bool Slow, bool Recovered, bool Stalled);
}
