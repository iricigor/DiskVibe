using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiskVibe.Core;

/// <summary>
/// Samples the local Windows PhysicalDisk performance counters through PDH, the source Performance Monitor uses, plus
/// DiskVibe's own process I/O counters. It needs no administrator access, reads nothing from the disks themselves,
/// and sends nothing anywhere.
/// </summary>
public sealed class WindowsDiskActivitySource : IDiskActivitySource
{
    // English counter paths resolve on every display language through PdhAddEnglishCounter.
    private static readonly string[] Paths =
    [
        @"\PhysicalDisk(*)\% Idle Time",
        @"\PhysicalDisk(*)\Disk Read Bytes/sec",
        @"\PhysicalDisk(*)\Disk Write Bytes/sec",
        @"\PhysicalDisk(*)\Disk Transfers/sec",
        @"\PhysicalDisk(*)\Avg. Disk sec/Transfer"
    ];
    private const uint MoreData = 0x800007D2, FormatDouble = 0x00000200, NoCap100 = 0x00008000;
    // PDH_FMT_COUNTERVALUE_ITEM_W: a name pointer, then the 8-byte aligned CStatus and double value.
    private const int ItemBytes = 24, StatusOffset = 8, ValueOffset = 16;

    private readonly Lock _lock = new();
    private readonly nint[] _counters = new nint[Paths.Length];
    private readonly string? _error;
    private nint _query;
    private ProcessIo? _lastIo;
    private long _lastIoTimestamp;

    public WindowsDiskActivitySource()
    {
        _lastIo = ProcessIo.Current();
        _lastIoTimestamp = Stopwatch.GetTimestamp();
        if (!OperatingSystem.IsWindows())
        {
            _error = "Disk performance counters are available only on Windows.";
            return;
        }
        uint status = PdhOpenQuery(null, 0, out _query);
        for (int i = 0; status == 0 && i < Paths.Length; i++) status = PdhAddEnglishCounter(_query, Paths[i], 0, out _counters[i]);
        if (status != 0)
        {
            _error = Explain(status);
            Close();
            return;
        }
        // Rates need two collections; this first one lets the next sample report values.
        _ = PdhCollectQueryData(_query);
    }

    public ActivitySample Sample()
    {
        lock (_lock)
        {
            var io = ProcessIo.Current();
            long timestamp = Stopwatch.GetTimestamp();
            var rate = io is { } now && _lastIo is { } then ? ProcessIoRate.Between(then, now, Stopwatch.GetElapsedTime(_lastIoTimestamp, timestamp)) : null;
            _lastIo = io;
            _lastIoTimestamp = timestamp;
            var sample = new ActivitySample(DateTimeOffset.Now, []) { Process = io, ProcessRate = rate };
            if (_query == 0) return sample with { DiskError = _error ?? "Disk monitoring was stopped." };
            uint status = PdhCollectQueryData(_query);
            if (status != 0) return sample with { DiskError = Explain(status) };

            var values = new Dictionary<string, double?[]>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Paths.Length; i++) Read(i, values);
            var disks = values.Where(v => !v.Key.Equals("_Total", StringComparison.OrdinalIgnoreCase))
                .Select(v => DiskActivity.FromInstance(v.Key) with
                {
                    ActivePercent = v.Value[0] is { } idle ? 100 - Math.Clamp(idle, 0, 100) : null,
                    ReadBytesPerSecond = v.Value[1],
                    WriteBytesPerSecond = v.Value[2],
                    TransfersPerSecond = v.Value[3],
                    ResponseMilliseconds = v.Value[4] * 1000
                })
                .OrderBy(d => d.Number ?? int.MaxValue).ThenBy(d => d.Instance, StringComparer.OrdinalIgnoreCase).ToArray();
            return sample with
            {
                Disks = disks,
                DiskError = disks.Length == 0 ? "Windows reported no physical disk activity counters." : null
            };
        }
    }

    /// <summary>Adds one counter's per-disk values. Invalid or missing values stay null, so they are never shown as zero.</summary>
    private void Read(int index, Dictionary<string, double?[]> values)
    {
        // Percentages are capped at 100 by default; rates and times are not percentages, so they keep their values.
        uint format = FormatDouble | (index == 0 ? 0 : NoCap100);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint size = 0, count = 0;
            if (PdhGetFormattedCounterArray(_counters[index], format, ref size, ref count, 0) != MoreData || size == 0) return;
            nint buffer = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                uint status = PdhGetFormattedCounterArray(_counters[index], format, ref size, ref count, buffer);
                // A disk can appear between the two calls; ask for the size again.
                if (status == MoreData) continue;
                if (status != 0) return;
                for (int i = 0; i < count; i++)
                {
                    nint item = buffer + i * ItemBytes;
                    if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) is not { Length: > 0 } name) continue;
                    if (!values.TryGetValue(name, out var row)) values[name] = row = new double?[Paths.Length];
                    uint itemStatus = unchecked((uint)Marshal.ReadInt32(item, StatusOffset));
                    double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, ValueOffset));
                    // PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA; any other status means no value.
                    row[index] = itemStatus <= 1 && double.IsFinite(value) && value >= 0 ? value : null;
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    internal static string Explain(uint status) => (status switch
    {
        0xC0000BB8 or 0xC0000BB9 or 0xC0000BC0 or 0xC0000BC4 or 0xC0000BC8 or 0xC0000BD4 =>
            "Windows disk performance counters are not available on this PC. They may be disabled or damaged.",
        0xC0000BDB or 5 => "Windows denied access to its disk performance counters.",
        0xC0000BFE => "Windows timed out while collecting disk performance counters. The system may be busy.",
        0x800007D5 => "Windows returned no disk performance data.",
        _ => "Windows could not read its disk performance counters."
    }) + $" (PDH status 0x{status:X8})";

    public void Dispose()
    {
        lock (_lock) Close();
    }

    private void Close()
    {
        if (_query == 0) return;
        // Closing the query also closes its counters.
        _ = PdhCloseQuery(_query);
        _query = 0;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? dataSource, nint userData, out nint query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize, ref uint itemCount, nint buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}

internal static class ProcessIoCounters
{
    internal static ProcessIo? Read() => OperatingSystem.IsWindows() && GetProcessIoCounters(GetCurrentProcess(), out var c)
        ? new ProcessIo(c.ReadTransferCount, c.WriteTransferCount, c.OtherTransferCount) : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
}
