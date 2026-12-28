using System.Globalization;
using System.IO;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class DiskActivityTests
{
    private const double MiB = 1024 * 1024;

    [Fact]
    public void VirtualScanShowsOnlyConfirmedBackingDisksAndExplainsLookupFailures()
    {
        VolumeInfo[] drives =
        [
            new(@"C:\", "Host", "NTFS", 100, 50) { Media = DriveMedia.Ssd },
            new(@"D:\", "Unrelated", "NTFS", 100, 50) { Media = DriveMedia.Hdd },
            new(@"R:\", "Virtual", "ReFS", 100, 50) { Media = DriveMedia.Virtual }
        ];
        var sample = Sample(Disk("0 C:", 100, MiB, 150), Disk("1 D:", 100, MiB, 150), Disk("2 R:", 100, MiB, 150));
        using var monitor = new DiskActivityMonitor(() => new FakeSource(sample), () => drives, TimeSpan.FromHours(1));
        monitor.Start();
        monitor.Apply(sample);
        monitor.BeginScan(@"R:\", "Standard enumeration (2 workers)");
        Assert.Equal("Disk 2 (R:)", Assert.Single(monitor.VisibleDisks.Cast<DiskActivityRow>()).Label);
        monitor.SetScanBacking(new([8], null));
        Assert.Contains("No performance counters reported yet for backing Disk 8", monitor.ScanBackingNotice);
        Assert.Single(monitor.VisibleDisks.Cast<DiskActivityRow>());
        monitor.SetScanBacking(new([0], null));
        Assert.Equal(["Disk 0 (C:)", "Disk 2 (R:)"], monitor.VisibleDisks.Cast<DiskActivityRow>().Select(r => r.Label));
        Assert.Equal("Backing disk", monitor.Disks[0].ScanRole);
        Assert.All(monitor.Disks, r => Assert.Single(r.History));
        Assert.Contains("response time", monitor.ScanLoadExplanation);
        Assert.Contains("do not add", monitor.ScanBackingNotice);
        monitor.Apply(sample);
        monitor.EndScan("Completed");
        Assert.Contains("Stores the scanned virtual disk", monitor.LastReport!.ToText());
        Assert.All(monitor.Disks, r => Assert.False(r.IsScanBacking));
        Assert.Empty(monitor.ScanBackingNotice);
        monitor.BeginScan(@"R:\", "Standard enumeration (2 workers)");
        monitor.SetScanBacking(new([], "Access is denied"));
        Assert.Single(monitor.VisibleDisks.Cast<DiskActivityRow>());
        Assert.Contains("Access is denied", monitor.ScanBackingNotice);
        monitor.EndScan("Cancelled");
        Assert.Contains("Access is denied", monitor.LastReport!.ToText());
    }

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

    [Theory]
    [InlineData(DriveMedia.Hdd, 100, 201, DiskPressureState.Slow)]
    [InlineData(DriveMedia.Hdd, 100, 226, DiskPressureState.Slow)]
    [InlineData(DriveMedia.Ssd, 99, 13, DiskPressureState.Busy)]
    // 100% active time alone is never a problem, and neither is one slow request on an otherwise idle disk.
    [InlineData(DriveMedia.Hdd, 100, 42, DiskPressureState.Busy)]
    [InlineData(DriveMedia.Hdd, 60, 400, DiskPressureState.Normal)]
    // A solid-state disk is slow much earlier; an unknown type gets the benefit of the doubt.
    [InlineData(DriveMedia.Nvme, 100, 60, DiskPressureState.Slow)]
    [InlineData(DriveMedia.Hdd, 100, 60, DiskPressureState.Busy)]
    [InlineData(DriveMedia.Unknown, 100, 60, DiskPressureState.Busy)]
    [InlineData(DriveMedia.Unknown, 100, 150, DiskPressureState.Slow)]
    public void DiskIsSlowOnlyWhenBusyAndRespondingSlowly(DriveMedia media, double active, double response, DiskPressureState expected)
    {
        var pressure = new DiskPressure();
        for (int i = 1; i < DiskPressure.Required; i++)
        {
            pressure.Add(Disk("0 D:", active, 0, response), media);
            Assert.Equal(DiskPressureState.Measuring, pressure.State);
        }
        pressure.Add(Disk("0 D:", active, 0, response), media);
        Assert.Equal(expected, pressure.State);
    }

    [Fact]
    public void SlowStateNeedsSustainedSlownessAndClearRecovery()
    {
        var pressure = new DiskPressure();
        DiskPressureState Add(int count, double active, double response)
        {
            for (int i = 0; i < count; i++) pressure.Add(Disk("0 D:", active, 0, response), DriveMedia.Hdd);
            return pressure.State;
        }
        // Repeated short spikes are not sustained.
        for (int i = 0; i < 10; i++)
        {
            Add(4, 100, 300);
            Assert.NotEqual(DiskPressureState.Slow, Add(6, 100, 20));
        }
        Assert.Equal(DiskPressureState.Slow, Add(DiskPressure.Window, 100, 210));
        // Values hovering around the limit, or a pause between bursts, do not switch the state off and on.
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(DiskPressureState.Slow, Add(1, 95, 60));
            Assert.Equal(DiskPressureState.Slow, Add(1, 100, 130));
        }
        Assert.Equal(DiskPressureState.Slow, Add(5, 5, 8));
        Assert.Equal(DiskPressureState.Slow, Add(4, 100, 210));
        Assert.Equal(DiskPressureState.Slow, Add(DiskPressure.RecoveryRequired - 1, 5, 8));
        Assert.Equal(DiskPressureState.Normal, Add(1, 5, 8));
        // Answering quickly again is a recovery too, even while the disk stays busy.
        Assert.Equal(DiskPressureState.Slow, Add(DiskPressure.Window, 100, 210));
        Assert.Equal(DiskPressureState.Busy, Add(DiskPressure.RecoveryRequired, 100, 12));
    }

    [Fact]
    public void MissingCountersAreNeitherHealthyNorAProblem()
    {
        var known = Disk("0 D:", 100, 0, 210);
        DiskActivity[] missing =
        [
            known with { ActivePercent = null },
            known with { ResponseMilliseconds = null },
            // Zero is what Windows reports without a completed request, so it is no measurement unless transfers confirm it.
            known with { ResponseMilliseconds = 0, TransfersPerSecond = null },
            new DiskActivity("0 D:")
        ];
        foreach (var sample in missing)
        {
            var pressure = new DiskPressure();
            for (int i = 0; i < DiskPressure.Window; i++) pressure.Add(sample, DriveMedia.Hdd);
            Assert.Equal(DiskPressureState.Unavailable, pressure.State);
            // A verdict from before does not outlive its values, and returning values are judged again.
            for (int i = 0; i < DiskPressure.Window; i++) pressure.Add(known, DriveMedia.Hdd);
            Assert.Equal(DiskPressureState.Slow, pressure.State);
            pressure.Add(sample, DriveMedia.Hdd);
            pressure.Add(sample, DriveMedia.Hdd);
            Assert.Equal(DiskPressureState.Slow, pressure.State);
            pressure.Add(sample, DriveMedia.Hdd);
            Assert.Equal(DiskPressureState.Unavailable, pressure.State);
        }

        // An idle disk completes no requests: that is a reported value, not a missing one.
        var idle = new DiskPressure();
        for (int i = 0; i < DiskPressure.Window; i++) idle.Add(known with { ActivePercent = 0, TransfersPerSecond = 0, ResponseMilliseconds = 0 }, DriveMedia.Hdd);
        Assert.Equal(DiskPressureState.Normal, idle.State);

        // Busy without completing anything has no measured latency, so it only counts next to measured slow responses.
        var stalled = known with { TransfersPerSecond = 0, ResponseMilliseconds = 0 };
        var stuck = new DiskPressure();
        for (int i = 0; i < DiskPressure.Window; i++) stuck.Add(stalled, DriveMedia.Hdd);
        Assert.Equal(DiskPressureState.Unavailable, stuck.State);
        for (int i = 0; i < 3; i++) stuck.Add(known, DriveMedia.Hdd);
        Assert.Equal(DiskPressureState.Slow, stuck.State);
    }

    [Fact]
    public void OwnScanIsNotReportedAsAProblemAndLeavesNoEvidenceBehind()
    {
        VolumeInfo[] drives =
        [
            new(@"C:\", "System", "NTFS", 100, 50) { Media = DriveMedia.Ssd },
            new(@"D:\", "Data", "NTFS", 100, 50) { Media = DriveMedia.Hdd },
            new(@"R:\", "Repos", "ReFS", 100, 50) { Media = DriveMedia.Virtual },
            new(@"U:\", "Unknown", "NTFS", 100, 50)
        ];
        var slow = Sample(Disk("0 C:", 100, 0, 210), Disk("1 D:", 100, 0, 210), Disk("2 R:", 100, 0, 210), Disk("3 U:", 100, 0, 210));
        using var monitor = new DiskActivityMonitor(() => new FakeSource(slow), () => drives, TimeSpan.FromHours(1));
        var announced = new List<string>();
        monitor.PressureChanged += announced.Add;
        void Apply(int count) { for (int i = 0; i < count; i++) monitor.Apply(slow); }
        DiskPressureState[] States() => monitor.Disks.Select(d => d.PressureState).ToArray();
        monitor.Start();
        Apply(DiskPressure.Window);
        Assert.All(States(), state => Assert.Equal(DiskPressureState.Slow, state));
        Assert.Single(announced);
        announced.Clear();

        // The scanned disk is not judged, nor are disks that could store it or be stored on it. Other disks still are.
        monitor.BeginScan(@"D:\", "Standard enumeration (2 workers)");
        Assert.Equal([DiskPressureState.Slow, DiskPressureState.Scanning, DiskPressureState.Scanning, DiskPressureState.Scanning], States());
        Assert.Equal("C: is continuously busy and responding slowly.", monitor.PressureText);
        Assert.Equal("DiskVibe's scan can keep this disk busy", monitor.Disks[1].PressureText);
        Apply(30);
        Assert.Equal(DiskPressureState.Scanning, monitor.Disks[1].PressureState);
        monitor.EndScan("Completed");
        Apply(DiskPressure.SettleSamples + DiskPressure.Required - 1);
        Assert.Equal([DiskPressureState.Slow, DiskPressureState.Measuring, DiskPressureState.Measuring, DiskPressureState.Measuring], States());
        Assert.Empty(announced);
        Apply(1);
        Assert.All(States(), state => Assert.Equal(DiskPressureState.Slow, state));
        Assert.StartsWith("D: is continuously busy", Assert.Single(announced));

        // A virtual, unknown or unlisted scan target may load any of the disks.
        foreach (string root in new[] { @"R:\", @"U:\", @"Z:\" })
        {
            monitor.BeginScan(root, "Standard enumeration (2 workers)");
            Assert.All(States(), state => Assert.Equal(DiskPressureState.Scanning, state));
            Assert.False(monitor.HasPressure);
            monitor.EndScan("Completed");
        }
    }

    [Fact]
    public void PressureIsPutIntoWordsAndAnnouncedOnlyWhenItChanges()
    {
        VolumeInfo[] drives =
        [
            // Little free space is a different matter: it neither causes nor silences the notice.
            new(@"C:\", "System", "NTFS", 100, 5) { Media = DriveMedia.Ssd },
            new(@"D:\", "Data", "NTFS", 100, 50) { Media = DriveMedia.Hdd },
            new(@"E:\", "More data", "NTFS", 100, 50) { Media = DriveMedia.Hdd },
            new(@"R:\", "Repos", "ReFS", 100, 50) { Media = DriveMedia.Virtual }
        ];
        ActivitySample Of(double data, double letterless = 5, double virtualDisk = 5) => Sample(
            Disk("0 C:", 99, 236 * MiB, 13), Disk("1 D:", 100, 0, data), Disk("2", 100, 0, letterless), Disk("3 R:", 100, 0, virtualDisk));
        using var monitor = new DiskActivityMonitor(() => new FakeSource(Of(5)), () => drives, TimeSpan.FromHours(1));
        var announced = new List<string>();
        monitor.PressureChanged += announced.Add;
        void Apply(int count, ActivitySample sample) { for (int i = 0; i < count; i++) monitor.Apply(sample); }
        monitor.Start();
        Apply(20, Of(5));
        Assert.False(monitor.HasPressure);
        Assert.All(monitor.Disks, disk => Assert.Equal("Busy, but no lasting slowdown", disk.PressureText));
        Assert.Empty(announced);

        Apply(30, Of(210));
        Assert.Equal("D: is continuously busy and responding slowly.", monitor.PressureText);
        Assert.Equal("Other work may feel slower. To see what is using a disk, open Resource Monitor in Windows. DiskVibe can't tell.", monitor.PressureDetail);
        Assert.Equal("D: is busy and responding slowly", monitor.PressureBrief);
        Assert.Equal("D: is continuously busy and responding slowly. Other work may feel slower.", Assert.Single(announced));
        Assert.Equal([false, true, false, false], monitor.Disks.Select(d => d.IsSlow));

        Apply(30, Of(210, letterless: 210, virtualDisk: 210));
        Assert.Equal(["D: is continuously busy and responding slowly.", "Disk 2 (no drive letter) is continuously busy and responding slowly.",
            "R: is continuously busy and responding slowly."], monitor.PressureText.Split(Environment.NewLine));
        Assert.EndsWith("A virtual disk is stored on another disk, so its activity also appears there.", monitor.PressureDetail);
        Assert.Equal("3 disks are busy and responding slowly", monitor.PressureBrief);
        Assert.Equal(2, announced.Count);

        Apply(30, Of(5));
        Assert.False(monitor.HasPressure);
        Assert.Equal("D: is no longer responding slowly. Disk 2 (no drive letter) is no longer responding slowly. R: is no longer responding slowly.", announced[^1]);

        // Lost counters and a failed monitor withdraw the verdict instead of calling the disk healthy.
        Apply(10, Of(210));
        Apply(3, new ActivitySample(DateTimeOffset.Now, []) { DiskError = "No counters." });
        Assert.False(monitor.HasPressure);
        Assert.Equal("D: can no longer be checked for slowdowns.", announced[^1]);
        Assert.All(monitor.Disks, disk => Assert.StartsWith("Unavailable", disk.PressureText));
        Apply(10, Of(210));
        Assert.True(monitor.HasPressure);
        monitor.Fail("the counters were removed");
        Assert.False(monitor.HasPressure);
        Assert.Equal("Disk monitoring stopped: the counters were removed", monitor.DiskError);
        Assert.Equal(("n/a", "n/a"), (monitor.Disks[1].Active, monitor.Disks[1].Response));

        int count = announced.Count;
        monitor.Stop();
        Assert.Equal(count, announced.Count);

        // Two letters on one disk are one slow disk, not two.
        monitor.Start();
        Apply(10, Sample(Disk("1 D: E:", 100, 0, 210)));
        Assert.Equal("D: and E: share a disk that is continuously busy and responding slowly.", monitor.PressureText);
        Assert.Equal("Disk 1 (D: E:) is busy and responding slowly", monitor.PressureBrief);
        monitor.Stop();
        Assert.False(monitor.HasPressure);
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
