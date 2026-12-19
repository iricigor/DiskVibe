using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DiskVibe-tests-" + Guid.NewGuid().ToString("N"));
    public ScannerTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);
    private VolumeInfo Volume => new(Path.GetPathRoot(_root)!, "Test", "NTFS", 1_000_000, 500_000);

    [Fact]
    public async Task AggregatesDirectAndRecursiveSizesWithoutFollowingJunctions()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "parent", "nested")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "empty"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "root.bin"), new byte[7]);
        await File.WriteAllBytesAsync(Path.Combine(_root, "parent", "child.bin"), new byte[11]);
        await File.WriteAllBytesAsync(Path.Combine(nested, "nested.bin"), new byte[23]);
        // Junctions need no developer-mode symlink privilege on Windows.
        var junction = Path.Combine(nested, "loop");
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(junction);
        start.ArgumentList.Add(_root);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var snapshot = await new DiskScanner().ScanAsync(Volume, _root, false, null, timeout.Token);
            Assert.Equal(41, snapshot.Root.RecursiveBytes);
            Assert.Equal(7, snapshot.Root.DirectBytes);
            Assert.Equal(3, snapshot.Root.FileCount);
            var parent = Assert.Single(snapshot.Folders, f => f.Name == "parent");
            Assert.Equal(34, parent.RecursiveBytes);
            Assert.Equal(11, parent.DirectBytes);
            Assert.Equal(2, parent.FileCount);
            Assert.Equal(4, snapshot.Folders.Count);
            Assert.Equal(1, snapshot.ReparseSkipped);
            Assert.Equal(0, snapshot.ErrorCount);
            Assert.DoesNotContain(snapshot.Folders, f => f.Name == "loop");
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public async Task PreCancelledScanNeverReturnsASuccessSnapshot()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DiskScanner().ScanAsync(Volume, _root, false, null, cts.Token));
    }

    [Fact]
    public async Task CanCancelAnInFlightScanWithoutPublishingPartialResults()
    {
        for (int i = 0; i < 1200; i++) Directory.CreateDirectory(Path.Combine(_root, $"folder-{i}"));
        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress<ScanProgress>(_ => cts.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DiskScanner().ScanAsync(Volume, _root, false, progress, cts.Token));
    }

    [Fact]
    public async Task MissingRootProducesAnActionableErrorInsteadOfEmptySuccess()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            new DiskScanner().ScanAsync(Volume, Path.Combine(_root, "missing"), false, null, CancellationToken.None));
    }

    [Fact]
    public async Task InaccessibleAreasAreCountedAndMarkTheirAncestorsIncomplete()
    {
        var locked = Directory.CreateDirectory(Path.Combine(_root, "locked"));
        await File.WriteAllBytesAsync(Path.Combine(locked.FullName, "private.bin"), new byte[2048]);
        await File.WriteAllBytesAsync(Path.Combine(_root, "readable.bin"), new byte[7]);
        var original = locked.GetAccessControl().GetSecurityDescriptorBinaryForm();
        var restricted = locked.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
        locked.SetAccessControl(restricted);
        try
        {
            var snapshot = await new DiskScanner().ScanAsync(Volume, _root, false, null, CancellationToken.None);
            Assert.Equal(1, snapshot.ErrorCount);
            Assert.True(snapshot.Root.Incomplete);
            Assert.Equal(7, snapshot.Root.RecursiveBytes);
            var lockedFolder = Assert.Single(snapshot.Folders, f => f.Name == "locked");
            Assert.True(lockedFolder.Incomplete);
            // Only the folder that could not be listed is marked, not the ancestors that inherit Incomplete.
            Assert.True(lockedFolder.ListingIncomplete);
            Assert.False(snapshot.Root.ListingIncomplete);
            Assert.Equal(locked.FullName, Assert.Single(snapshot.Issues).Path);
            Assert.Contains("\"incomplete\": true", AnalysisPayloadBuilder.Build(snapshot, false).SnapshotJson);
        }
        finally
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            locked.SetAccessControl(restored);
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
