using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DiskVibe-tests-" + Guid.NewGuid().ToString("N"));
    public ScannerTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }
    private VolumeInfo Volume => new(Path.GetPathRoot(_root)!, "Test", "NTFS", 1_000_000, 500_000);

    [Theory]
    [InlineData((32L << 20) - 1, 32L << 20, false)]
    [InlineData(32L << 20, 640L << 20, true)]
    [InlineData(32L << 20, (640L << 20) + 1, false)]
    [InlineData(64L << 20, 1024L << 20, true)]
    [InlineData(64L << 20, 2048L << 20, false)]
    [InlineData((256L << 20) - 1, 1L << 40, false)]
    [InlineData(256L << 20, 1L << 40, true)]
    [InlineData(256L << 20, 0, false)]
    [InlineData(long.MaxValue / 20, long.MaxValue, true)]
    public void HugeSingleFileRuleUsesWholeScanShareWithAMinimumAndAnAbsoluteAlternative(long bytes, long scannedBytes, bool expected)
    {
        var folder = new FolderEntry(_root, null)
            { DirectBytes = bytes, RecursiveBytes = bytes, DirectFileCount = 1, FileCount = 1 };
        Assert.Equal(expected, folder.IsSingleHugeFileFolder(scannedBytes));
    }

    [Fact]
    public void HugeSingleFileRuleDoesNotMislabelMultipleNestedOrUnknownFiles()
    {
        const long bytes = 512L << 20;
        var folder = new FolderEntry(_root, null)
            { DirectBytes = bytes, RecursiveBytes = bytes, DirectFileCount = 1, FileCount = 1 };
        Assert.True(folder.IsSingleHugeFileFolder(bytes));
        folder.FileCount = 2;
        Assert.False(folder.IsSingleHugeFileFolder(bytes));
        folder.FileCount = 1;
        folder.DirectFileCount = 0;
        Assert.False(folder.IsSingleHugeFileFolder(bytes));
        folder.DirectFileCount = 1;
        folder.RecursiveBytes++;
        Assert.False(folder.IsSingleHugeFileFolder(bytes + 1));
        folder.RecursiveBytes = bytes;
        folder.Incomplete = true;
        Assert.False(folder.IsSingleHugeFileFolder(bytes));
    }

    [Fact]
    public async Task GitDiscoveryChecksRemotesGitFilesAndSharedStorageWithoutChangingTotals()
    {
        string repo = Path.Combine(_root, "repo");
        await Git("init", repo);
        await Git("-C", repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "-m", "fixture");
        await Git("-C", repo, "remote", "add", "origin", "https://example.invalid/private-do-not-share");
        string worktree = Path.Combine(_root, "worktree");
        await Git("-C", repo, "worktree", "add", "--detach", worktree);
        string local = Path.Combine(_root, "local");
        await Git("init", local);
        Directory.CreateDirectory(Path.Combine(_root, "invalid", ".git"));
        await File.WriteAllBytesAsync(Path.Combine(repo, "untracked.bin"), new byte[23]);

        var scan = await new DiskScanner().ScanAsync(Volume, _root, false, null, CancellationToken.None);
        var withRemote = Assert.Single(scan.Folders, f => f.Path == repo).Git!;
        var shared = Assert.Single(scan.Folders, f => f.Path == worktree).Git!;
        Assert.Equal(GitRemoteStatus.Configured, withRemote.RemoteStatus);
        Assert.Equal("git", withRemote.Label);
        Assert.Equal(withRemote.CommonDirectory, shared.CommonDirectory);
        Assert.True(withRemote.SharedStorage);
        Assert.True(shared.SharedStorage);
        Assert.Equal(Assert.Single(scan.Folders, f => f.Path == Path.Combine(repo, ".git")).RecursiveBytes, withRemote.StorageBytes);
        Assert.Equal(withRemote.StorageBytes, shared.StorageBytes);
        Assert.Equal(GitRemoteStatus.None, Assert.Single(scan.Folders, f => f.Path == local).Git!.RemoteStatus);
        Assert.Equal(GitRemoteStatus.Unchecked, Assert.Single(scan.Folders, f => f.Name == "invalid").Git!.RemoteStatus);
        Assert.NotEmpty(Assert.Single(scan.Folders, f => f.Name == "invalid").Git!.Error!);
        Assert.Null(scan.Root.Git);
        Assert.Equal(scan.Folders.Sum(f => f.DirectBytes), scan.Root.RecursiveBytes);
        var isolated = await new DiskScanner().ScanAsync(Volume, worktree, false, null, CancellationToken.None);
        Assert.Equal(GitRemoteStatus.Configured, isolated.Root.Git!.RemoteStatus);
        Assert.Null(isolated.Root.Git.StorageBytes);
        Assert.True(isolated.Root.Git.SharedStorage);
        foreach (var kind in new[] { AnalysisKind.LargestFolders, AnalysisKind.SpaceDistribution,
            AnalysisKind.CleanupOpportunities, AnalysisKind.SelectedFolder })
        {
            var payload = AnalysisPayloadBuilder.Build(scan, kind, false, folder: Assert.Single(scan.Folders, f => f.Path == repo));
            Assert.Contains("\"remoteStatus\": \"configured\"", payload.SnapshotJson);
            Assert.Contains("\"sharedStorage\": true", payload.SnapshotJson);
            Assert.Contains("not verified backups", payload.Prompt);
            Assert.DoesNotContain("private-do-not-share", payload.Prompt);
            Assert.DoesNotContain("untracked.bin", payload.Prompt);
            Assert.Equal(payload.SnapshotJson, AnalysisPayloadBuilder.FollowUp(payload, "answer", "question").SnapshotJson);
        }
        await Git("-C", repo, "worktree", "remove", "--force", worktree);
    }

    private static async Task Git(params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await output;
        Assert.True(process.ExitCode == 0, await error);
    }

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
