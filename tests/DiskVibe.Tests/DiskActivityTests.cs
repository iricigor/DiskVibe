using System.Globalization;
using System.IO;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class DiskActivityTests
{
    private const double MiB = 1024 * 1024;

    [Fact]
    public void PhysicalDiskInstancesIdentifyTheDiskAndEveryVolumeOnIt()
    {
        var shared = DiskActivity.FromInstance("0 C: d:");
        Assert.Equal(0, shared.Number);
        Assert.Equal(["C:", "D:"], shared.Volumes);
        Assert.Equal("Disk 0 (C: D:)", shared.Label);
        Assert.True(shared.Holds(@"d:\"));
        Assert.False(shared.Holds(@"E:\"));
        Assert.Equal("Disk 3", DiskActivity.FromInstance("3").Label);
        Assert.Null(DiskActivity.FromInstance("HarddiskVolume7").Number);
        Assert.Equal("HarddiskVolume7", DiskActivity.FromInstance("HarddiskVolume7").Label);
    }

    [Fact]
    public void ScanReportAveragesReportedValuesAndNeverTurnsMissingOnesIntoZero()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var recorder = new ScanActivityRecorder(@"D:\", "Standard enumeration (2 workers)", TimeSpan.FromSeconds(1), new ProcessIo(100, 7, 1000));
            recorder.Add(Sample(Disk("0 C:", 10, 1 * MiB, response: null), Disk("1 D:", 100, 2 * MiB, response: 30)));
            recorder.Add(new ActivitySample(DateTimeOffset.Now, []) { DiskError = "Windows denied access to its disk performance counters." });
            recorder.Add(Sample(Disk("0 C:", 20, 1 * MiB, response: null), Disk("1 D:", 50, 4 * MiB, response: null)));
            var report = recorder.Complete("Completed", TimeSpan.FromSeconds(42.5), new ProcessIo(100 + 5 * 1024 * 1024, 7, 1000 + 1024 * 1024));

            var scanned = report.Disks[0];
            Assert.Equal("Disk 1 (D:)", scanned.Label);
            Assert.True(scanned.HoldsScannedDrive);
            Assert.Equal(new MetricSummary(2, 75, 100), scanned.Active);
            Assert.Equal(new MetricSummary(2, 3 * MiB, 4 * MiB), scanned.Read);
            // Only the sample that reported a response time counts toward it.
            Assert.Equal(new MetricSummary(1, 30, 30), scanned.Response);
            Assert.Null(report.Disks[1].Response);
            Assert.Equal(new ProcessIo(5 * 1024 * 1024, 0, 1024 * 1024), report.DiskVibeIo);
            Assert.Equal(1, report.UnavailableSamples);

            string text = report.ToText();
            Assert.Contains("Scan method: Standard enumeration (2 workers)", text);
            Assert.Contains("Duration: 42.5 s", text);
            Assert.Contains("Disk samples: 3, one every 1.0 s", text);
            Assert.Contains("Disk counters were unavailable in 1 samples: Windows denied access", text);
            Assert.Contains("Disk 1 (D:), holds the scanned drive\n  Active time: average 75%, peak 100%\n  Read: average 3 MiB/s, peak 4 MiB/s",
                text.ReplaceLineEndings("\n"));
            Assert.Contains("Disk 0 (C:)\n  Active time: average 15%, peak 20%", text.ReplaceLineEndings("\n"));
            Assert.Contains("Response time: not reported", text);
            Assert.DoesNotContain("0.0 ms", text);
            Assert.Contains("read 5 MiB, write 0 B, other 1 MiB", text);
            Assert.StartsWith("Disk 1 (D:): active time average 75%, peak 100%", report.Headline);

            var tooShort = new ScanActivityRecorder(@"C:\", "Fast NTFS MFT scan", TimeSpan.FromSeconds(1)).Complete("Cancelled");
            Assert.Empty(tooShort.Disks);
            Assert.Contains("before the first disk sample", tooShort.Headline);
            Assert.Contains("not reported by Windows", tooShort.ToText());

            // Response time is an average per request, so idle seconds (no requests, reported as 0 ms) do not lower it.
            var weighted = new ScanActivityRecorder(@"C:\", "Standard enumeration (2 workers)", TimeSpan.FromSeconds(1));
            weighted.Add(Sample(Disk("0 C:", 90, 0, response: 2) with { TransfersPerSecond = 1000 }, Disk("1 D:", 0, 0, response: 0) with { TransfersPerSecond = 0 }));
            weighted.Add(Sample(Disk("0 C:", 90, 0, response: 50) with { TransfersPerSecond = 10 }, Disk("1 D:", 0, 0, response: 0) with { TransfersPerSecond = 0 }));
            weighted.Add(Sample(Disk("0 C:", 0, 0, response: 0) with { TransfersPerSecond = 0 }, Disk("1 D:", 0, 0, response: 0) with { TransfersPerSecond = 0 }));
            var system = weighted.Complete("Completed");
            Assert.Equal(2, system.Disks[0].Response!.Samples);
            Assert.Equal(2500d / 1010, system.Disks[0].Response!.Average, 6);
            Assert.Equal(50, system.Disks[0].Response!.Peak);
            Assert.Contains("Disk 1 (D:)\n  Active time: average 0%, peak 0%", system.ToText().ReplaceLineEndings("\n"));
            Assert.Contains("Response time: no requests", system.ToText());
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public void WindowsCountersReportEachPhysicalDiskOrExplainWhyNot()
    {
        using var source = new WindowsDiskActivitySource();
        Thread.Sleep(250);
        var sample = source.Sample();
        Assert.NotNull(sample.Process);
        Assert.NotNull(sample.ProcessRate);
        if (sample.DiskError is { } error)
        {
            Assert.Contains("PDH status 0x", error);
            Assert.Empty(sample.Disks);
            return;
        }
        Assert.All(sample.Disks, disk =>
        {
            Assert.NotNull(disk.Number);
            Assert.InRange(disk.ActivePercent ?? 0, 0, 100);
            Assert.True(disk.ReadBytesPerSecond is null or >= 0 && disk.ResponseMilliseconds is null or >= 0);
        });
        Assert.DoesNotContain(sample.Disks, disk => disk.Instance.Equals("_Total", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sample.Disks, disk => disk.Holds(Path.GetPathRoot(Environment.SystemDirectory)!));
    }

    [Fact]
    public void ProcessCountersAttributeThisProcessOwnFileIo()
    {
        string file = Path.Combine(Path.GetTempPath(), "DiskVibe-io-" + Guid.NewGuid().ToString("N"));
        try
        {
            var before = ProcessIo.Current()!.Value;
            File.WriteAllBytes(file, new byte[1024 * 1024]);
            Assert.Equal(1024 * 1024, File.ReadAllBytes(file).Length);
            var used = ProcessIo.Current()!.Value.Since(before);
            Assert.InRange(used.WriteBytes, 1024UL * 1024, ulong.MaxValue);
            Assert.InRange(used.ReadBytes, 1024UL * 1024, ulong.MaxValue);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void MonitorExplainsSharedAndVirtualDisksKeepsBoundedHistoryAndRecordsScans()
    {
        VolumeInfo[] drives =
        [
            new(@"C:\", "System", "NTFS", 100, 50) { Media = DriveMedia.Ssd },
            new(@"D:\", "Data", "NTFS", 100, 50) { Media = DriveMedia.Ssd },
            new(@"R:\", "Repos", "ReFS", 100, 50) { Media = DriveMedia.Virtual }
        ];
        var live = Sample(Disk("0 C: D:", 40, 2 * MiB, response: 0.5), Disk("2 R:", 100, 1 * MiB, response: null)) with
        {
            Process = new ProcessIo(0, 0, 0), ProcessRate = new ProcessIoRate(1024, 0, 2048)
        };
        // The loop never ticks during the test; samples are applied directly.
        using var monitor = new DiskActivityMonitor(() => new FakeSource(live), () => drives, TimeSpan.FromHours(1));
        monitor.Apply(live);
        Assert.Empty(monitor.Disks);

        monitor.Start();
        Assert.Equal("Stop monitoring", monitor.ToggleText);
        monitor.Apply(live);
        var shared = monitor.Disks[0];
        Assert.Equal("Disk 0 (C: D:)", shared.Label);
        Assert.Equal("SSD • 2 volumes share this disk", shared.Details);
        Assert.Contains("C: and D: are volumes on this one physical disk", shared.Note);
        var virtualDisk = monitor.Disks[1];
        Assert.Contains("image file stored on another disk", virtualDisk.Note);
        Assert.Equal("n/a", virtualDisk.Response);
        Assert.Equal("40%", shared.Active);
        Assert.Contains("read 1 KiB/s", monitor.ProcessText);

        monitor.Apply(new ActivitySample(DateTimeOffset.Now, []) { DiskError = "Windows denied access to its disk performance counters. (PDH status 0xC0000BDB)" });
        Assert.True(monitor.HasDiskError);
        Assert.Equal("Disk 0 (C: D:)", shared.Label);
        Assert.Equal("n/a", shared.Active);
        Assert.Null(shared.History[^1]);
        Assert.Contains("not reported by Windows", monitor.ProcessText);

        monitor.BeginScan(@"R:\", "Standard enumeration (2 workers)");
        Assert.Same(virtualDisk, Assert.Single(monitor.VisibleDisks.Cast<DiskActivityRow>()));
        for (int i = 0; i < DiskActivityMonitor.HistoryLength + 10; i++) monitor.Apply(live);
        Assert.Equal(DiskActivityMonitor.HistoryLength, shared.History.Length);
        Assert.Equal(DiskActivityMonitor.HistoryLength, shared.ReadHistory.Length);
        Assert.Equal(DiskActivityMonitor.HistoryLength, shared.WriteHistory.Length);
        Assert.Equal(DiskActivityMonitor.HistoryLength, shared.TransferHistory.Length);
        Assert.Equal(DiskActivityMonitor.HistoryLength, shared.ResponseHistory.Length);
        Assert.All(virtualDisk.ResponseHistory, Assert.Null);
        Assert.All(shared.ScanMarks, Assert.True);
        Assert.True(virtualDisk.IsScanTarget);
        Assert.False(shared.IsScanTarget);
        Assert.Contains("scanning", virtualDisk.Details);
        monitor.EndScan("Completed", TimeSpan.FromSeconds(70));
        Assert.Equal(2, monitor.VisibleDisks.Cast<DiskActivityRow>().Count());
        var report = Assert.IsType<ScanActivityReport>(monitor.LastReport);
        Assert.Equal(DiskActivityMonitor.HistoryLength + 10, report.Samples);
        Assert.Equal("Disk 2 (R:)", report.Disks[0].Label);
        Assert.Contains("Note: Disk 2 (R:): A virtual disk is an image file stored on another disk", report.ToText());
        Assert.StartsWith("Last scan: R:, Standard enumeration (2 workers), completed after", monitor.ReportHeadline);
        monitor.Apply(live);
        Assert.False(shared.ScanMarks[^1]);

        monitor.Stop();
        Assert.Empty(monitor.Disks);
        Assert.Equal("Monitor performance", monitor.ToggleText);
        // Scans without monitoring keep nothing; starting the monitor during a scan records the rest of it.
        monitor.BeginScan(@"C:\", "Fast NTFS MFT scan");
        Assert.Null(monitor.LastReport);
        monitor.EndScan("Completed");
        Assert.Null(monitor.LastReport);
        monitor.BeginScan(@"C:\", "Fast NTFS MFT scan");
        monitor.Start();
        monitor.EndScan("Cancelled");
        Assert.Equal("Cancelled", monitor.LastReport?.Outcome);
        monitor.Apply(live);
        monitor.BeginScan(@"Z:\", "Standard enumeration (2 workers)");
        Assert.Empty(monitor.VisibleDisks.Cast<DiskActivityRow>());
        Assert.False(monitor.HasScanDisk);
        Assert.Contains("Z:", monitor.ScanDiskUnavailable);
        monitor.EndScan("Completed");
    }

    [Fact]
    public void MonitoringPreferencePersistsAndInvalidSettingsAreReported()
    {
        string directory = Path.Combine(Path.GetTempPath(), "DiskVibe-performance-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "performance.json");
        try
        {
            Assert.False(PerformanceSettings.Load(path).MonitorPerformance);
            new PerformanceSettings(true).Save(path);
            Assert.True(PerformanceSettings.Load(path).MonitorPerformance);
            new PerformanceSettings(false).Save(path);
            Assert.False(PerformanceSettings.Load(path).MonitorPerformance);
            File.WriteAllText(path, "invalid");
            Assert.Throws<System.Text.Json.JsonException>(() => PerformanceSettings.Load(path));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    internal static ActivitySample Sample(params DiskActivity[] disks) => new(DateTimeOffset.Now, disks);

    internal static DiskActivity Disk(string instance, double active, double read, double? response) => DiskActivity.FromInstance(instance) with
    {
        ActivePercent = active, ReadBytesPerSecond = read, WriteBytesPerSecond = 0, TransfersPerSecond = 10, ResponseMilliseconds = response
    };

    internal sealed class FakeSource(ActivitySample sample) : IDiskActivitySource
    {
        public ActivitySample Sample() => sample;
        public void Dispose() { }
    }
}
