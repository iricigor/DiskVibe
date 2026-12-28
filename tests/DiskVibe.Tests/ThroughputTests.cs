using System.Globalization;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class ThroughputTests
{
    [Fact]
    public void StandardScanCoverageUsesUsedSpaceWithoutClaimingCompletion()
    {
        var volume = new VolumeInfo(@"R:\", "Data", "ReFS", 1000, 200);
        var progress = new ScanProgress(10, 20, 400, 0, 0, TimeSpan.FromSeconds(10));
        Assert.Equal(50, ScanFeedback.EstimatedPercent(volume, progress, false));
        Assert.Equal(99, ScanFeedback.EstimatedPercent(volume, progress with { Bytes = 1200 }, false));
        Assert.Equal(0, ScanFeedback.EstimatedPercent(volume, progress with { Bytes = 0 }, false));
        Assert.Null(ScanFeedback.EstimatedPercent(volume, progress, true));
        Assert.Null(ScanFeedback.EstimatedPercent(volume, progress with { Phase = "Checking Git repositories locally" }, false));
        Assert.Null(ScanFeedback.EstimatedPercent(volume with { FreeBytes = 1000 }, progress, false));
        Assert.Null(ScanFeedback.EstimatedPercent(volume with { FreeBytes = -1 }, progress, false));
        Assert.Null(ScanFeedback.EstimatedPercent(volume, progress with { Bytes = -1 }, false));
    }

    [Fact]
    public void StandardScanExplainsTheActualFastModeConstraint()
    {
        var volume = new VolumeInfo(@"R:\", "Data", "ReFS", 1000, 200);
        Assert.Contains("ReFS, not NTFS", ScanFeedback.MethodExplanation(volume, false, false, true));
        var ntfs = volume with { FileSystem = "NTFS" };
        Assert.Contains("administrator access", ScanFeedback.MethodExplanation(ntfs, false, false, true));
        Assert.Contains("turned off", ScanFeedback.MethodExplanation(ntfs, false, true, false));
        Assert.Contains("not a local NTFS", ScanFeedback.MethodExplanation(ntfs with { IsLocal = false }, false, true, true));
        Assert.StartsWith("Fast scan", ScanFeedback.MethodExplanation(ntfs, true, true, true));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(0.25, "0.25")]
    [InlineData(1, "1.0")]
    [InlineData(9.96, "10")]
    [InlineData(99.5, "100")]
    [InlineData(132, "130")]
    [InlineData(999.4, "1.0k")]
    [InlineData(1_049, "1.0k")]
    [InlineData(1_050, "1.1k")]
    [InlineData(9_949, "9.9k")]
    [InlineData(9_950, "10k")]
    [InlineData(110_000, "110k")]
    [InlineData(132_000, "130k")]
    [InlineData(999_500, "1.0M")]
    [InlineData(1_234_567, "1.2M")]
    [InlineData(12_345_678_901, "12G")]
    public void RoundsToTwoSignificantDigitsAcrossSuffixBoundaries(double value, string expected) =>
        Assert.Equal(expected, CompactNumber.Format(value, CultureInfo.InvariantCulture));

    [Fact]
    public void RateIsTheFolderChangeOverTheMeasuredIntervalNotTheTimerPeriod()
    {
        var rate = new ScanThroughput();
        rate.Report(Progress(1_000), At(0));
        rate.Report(Progress(133_000), At(1));
        // A late tick still divides by the time between the reports.
        rate.Update(At(1.4));
        Assert.Equal(132_000, rate.FoldersPerSecond);
        Assert.Equal("130k folders/second", rate.Text);
        rate.Report(Progress(200_000), At(2.25));
        rate.Update(At(2.3));
        Assert.Equal(53_600, rate.FoldersPerSecond);
    }

    [Fact]
    public void FirstSamplesZeroProgressAndShortIntervalsNeverProduceInvalidRates()
    {
        var rate = new ScanThroughput();
        rate.Update(At(1));
        Assert.Null(rate.FoldersPerSecond);
        rate.Report(Progress(500), At(1));
        rate.Update(At(1));
        rate.Update(At(1.2));
        Assert.Null(rate.FoldersPerSecond);
        // No folder has been counted yet, so there is no rate rather than a misleading zero.
        rate.Update(At(2.5));
        Assert.Null(rate.FoldersPerSecond);
        Assert.Equal("", rate.Text);
        rate.Report(Progress(600), At(2.6));
        rate.Update(At(3.5));
        Assert.Equal(100, rate.FoldersPerSecond);
        // A silent second is a live zero, not the previous rate.
        rate.Update(At(4.5));
        Assert.Equal(0, rate.FoldersPerSecond);
        Assert.Equal("0 folders/second", rate.Text);
        // A burst reported just after a measurement is averaged over the whole interval instead of spiking.
        rate.Report(Progress(1_600), At(4.51));
        rate.Update(At(5.5));
        Assert.Equal(1_000, rate.FoldersPerSecond);
    }

    [Fact]
    public void NewPhasesAndScansAreMeasuredAfresh()
    {
        var rate = new ScanThroughput();
        rate.Report(Progress(0, "Reading NTFS MFT records"), At(0));
        rate.Report(Progress(30_000, "Reading NTFS MFT records"), At(1));
        rate.Update(At(1));
        Assert.Equal(30_000, rate.FoldersPerSecond);
        // Resolving MFT paths leaves the folder count unchanged, so it shows no rate instead of a stalled zero.
        rate.Report(Progress(31_000, "Resolving folder paths and unique files"), At(1.1));
        Assert.Null(rate.FoldersPerSecond);
        rate.Update(At(2.1));
        Assert.Null(rate.FoldersPerSecond);
        // A count that goes backwards starts a new measurement rather than a negative rate.
        rate.Report(Progress(100, "Resolving folder paths and unique files"), At(2.2));
        rate.Report(Progress(400, "Resolving folder paths and unique files"), At(3.2));
        rate.Update(At(3.2));
        Assert.Equal(300, rate.FoldersPerSecond);

        rate.Reset();
        Assert.Null(rate.FoldersPerSecond);
        rate.Update(At(5));
        Assert.Null(rate.FoldersPerSecond);
        rate.Report(Progress(500_000), At(5));
        rate.Report(Progress(500_010), At(6));
        rate.Update(At(6));
        Assert.Equal(10, rate.FoldersPerSecond);
    }

    private static ScanProgress Progress(long folders, string phase = "Enumerating directories") =>
        new(folders, 0, 0, 0, 0, TimeSpan.Zero) { Phase = phase };

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
}
