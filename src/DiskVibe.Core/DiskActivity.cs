using System.Globalization;

namespace DiskVibe.Core;

/// <summary>
/// One physical disk's activity over the latest sampling interval, from the Windows PhysicalDisk performance counters.
/// A null metric was not reported by Windows. It is shown as unavailable, never as zero.
/// </summary>
public sealed record DiskActivity(string Instance)
{
    /// <summary>The Windows disk number, as in Disk Management, when the counter instance starts with one.</summary>
    public int? Number { get; init; }
    /// <summary>Drive letters with a volume on this disk, such as "C:". Volumes that share a disk share its activity.</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];
    /// <summary>Percentage of the interval with at least one request in progress: 100 minus "% Idle Time", as in Task Manager.</summary>
    public double? ActivePercent { get; init; }
    public double? ReadBytesPerSecond { get; init; }
    public double? WriteBytesPerSecond { get; init; }
    /// <summary>Completed read and write requests per second.</summary>
    public double? TransfersPerSecond { get; init; }
    /// <summary>Average time to complete one request.</summary>
    public double? ResponseMilliseconds { get; init; }

    /// <summary>Task Manager style identity, such as "Disk 0 (C: D:)".</summary>
    public string Label => Number is not { } number ? Instance
        : Volumes.Count == 0 ? $"Disk {number}" : $"Disk {number} ({string.Join(" ", Volumes)})";

    /// <summary>True when the drive with this root, such as @"C:\", has a volume on this disk.</summary>
    public bool Holds(string root) => root.Length >= 2 && root[1] == ':' && char.IsAsciiLetter(root[0])
        && Volumes.Contains($"{char.ToUpperInvariant(root[0])}:");

    /// <summary>Reads a PhysicalDisk counter instance name: the disk number, then the drive letters on it, such as "0 C: D:".</summary>
    public static DiskActivity FromInstance(string instance)
    {
        var parts = instance.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int? number = parts.Length > 0 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;
        var volumes = parts.Skip(number is null ? 0 : 1)
            .Where(p => p.Length == 2 && p[1] == ':' && char.IsAsciiLetter(p[0]))
            .Select(p => $"{char.ToUpperInvariant(p[0])}:").Distinct().Order(StringComparer.Ordinal).ToArray();
        return new(instance) { Number = number, Volumes = volumes };
    }
}

/// <summary>
/// Cumulative I/O requested by one process on all devices, from Windows process I/O counters. It includes reads served
/// from the file cache and directory listings ("other" I/O), so it is not a measurement of any one physical disk.
/// </summary>
public readonly record struct ProcessIo(ulong ReadBytes, ulong WriteBytes, ulong OtherBytes)
{
    /// <summary>The current DiskVibe process's counters, or null when Windows does not report them.</summary>
    public static ProcessIo? Current() => ProcessIoCounters.Read();

    public ProcessIo Since(ProcessIo start) => new(Delta(ReadBytes, start.ReadBytes), Delta(WriteBytes, start.WriteBytes), Delta(OtherBytes, start.OtherBytes));

    private static ulong Delta(ulong now, ulong then) => now >= then ? now - then : 0;
}

public sealed record ProcessIoRate(double ReadBytesPerSecond, double WriteBytesPerSecond, double OtherBytesPerSecond)
{
    public static ProcessIoRate? Between(ProcessIo start, ProcessIo end, TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return null;
        var delta = end.Since(start);
        double seconds = elapsed.TotalSeconds;
        return new(delta.ReadBytes / seconds, delta.WriteBytes / seconds, delta.OtherBytes / seconds);
    }
}

/// <summary>One monitoring sample: every physical disk Windows reports, plus DiskVibe's own process I/O.</summary>
public sealed record ActivitySample(DateTimeOffset Time, IReadOnlyList<DiskActivity> Disks)
{
    /// <summary>Why whole-disk counters could not be read, or null when they were.</summary>
    public string? DiskError { get; init; }
    /// <summary>DiskVibe's cumulative process I/O, or null when Windows did not report it.</summary>
    public ProcessIo? Process { get; init; }
    /// <summary>DiskVibe's process I/O rate since the previous sample.</summary>
    public ProcessIoRate? ProcessRate { get; init; }
}

/// <summary>Reads local disk activity. Rates cover the time since the previous sample, or since the source was created.</summary>
public interface IDiskActivitySource : IDisposable
{
    ActivitySample Sample();
}

/// <summary>Formats activity metrics with their units. Unavailable values read "n/a" rather than zero.</summary>
public static class ActivityFormat
{
    public const string Unavailable = "n/a";

    public static string Percent(double? value) => value is { } v ? $"{v:0}%" : Unavailable;
    public static string Rate(double? bytesPerSecond) => bytesPerSecond is { } v ? $"{ByteSize.Format((long)Math.Round(v))}/s" : Unavailable;
    public static string PerSecond(double? value) => value is { } v ? $"{v:N0}/s" : Unavailable;
    public static string Milliseconds(double? value) => value is { } v ? v < 10 ? $"{v:0.0} ms" : $"{v:N0} ms" : Unavailable;
    public static string Seconds(TimeSpan value) => $"{value.TotalSeconds:0.0} s";
}
