using System.IO;
using System.Text;
using System.Text.Json;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class PayloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DiskVibe-payload-" + Guid.NewGuid().ToString("N"));
    public PayloadTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task PayloadIsBoundedSortedRootExcludedAndEstimatesExactApprovedMessage()
    {
        for (int i = 1; i <= 105; i++)
        {
            string path = Directory.CreateDirectory(Path.Combine(_root, $"folder-{i:000}")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(path, "not-shared-file-name.bin"), new byte[i]);
        }
        var snapshot = await ScanAsync();
        var payload = AnalysisPayloadBuilder.Build(snapshot, false);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var folders = json.RootElement.GetProperty("folders").EnumerateArray().ToArray();
        Assert.Equal(100, folders.Length);
        Assert.Equal(105, folders[0].GetProperty("recursiveBytes").GetInt64());
        Assert.Equal(6, folders[^1].GetProperty("recursiveBytes").GetInt64());
        Assert.DoesNotContain(folders, f => f.GetProperty("path").GetString() == snapshot.Scope);
        Assert.DoesNotContain("not-shared-file-name", payload.Prompt);
        Assert.Equal(Encoding.UTF8.GetByteCount(payload.Prompt), payload.Utf8Bytes);
        Assert.Equal((int)Math.Ceiling(payload.Prompt.Length / 4d), payload.ApproximateTokens);
        var included = AnalysisPayloadBuilder.Build(snapshot, false, includeRoot: true);
        using var includedJson = JsonDocument.Parse(included.SnapshotJson);
        Assert.Equal(snapshot.Scope, includedJson.RootElement.GetProperty("folders")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task MasksAllProfilesConsistentlyWithoutMergingDistinctUsersAndLabelsOverlap()
    {
        foreach (var name in new[] { "alice", "bob" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, "Users", name, "Cache")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(directory, "data.bin"), new byte[10]);
        }
        var snapshot = await ScanAsync();
        var masked = AnalysisPayloadBuilder.Build(snapshot, true);
        Assert.DoesNotContain("alice", masked.Prompt);
        Assert.DoesNotContain("bob", masked.Prompt);
        using var json = JsonDocument.Parse(masked.SnapshotJson);
        var paths = json.RootElement.GetProperty("folders").EnumerateArray().Select(e => e.GetProperty("path").GetString()!).ToArray();
        Assert.Contains(paths, p => p.Contains("<user-1>"));
        Assert.Contains(paths, p => p.Contains("<user-2>"));
        Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var folder in json.RootElement.GetProperty("folders").EnumerateArray())
        {
            var included = folder.GetProperty("includedIn").GetString();
            if (included is not null) Assert.True(AnalysisPayloadBuilder.IsDescendant(included, folder.GetProperty("path").GetString()!));
        }
        Assert.Contains("alice", AnalysisPayloadBuilder.Build(snapshot, false).Prompt);
        Assert.DoesNotContain("alice", masked.Prompt);
    }

    [Theory]
    [InlineData(@"C:\Users\Alice", @"c:\users\alice\Cache", true)]
    [InlineData(@"C:\Users\Alice", @"C:\Users\Alice2\Cache", false)]
    [InlineData(@"C:\", @"C:\Windows", true)]
    [InlineData(@"C:\Users\Alice", @"C:\Users\Alice", false)]
    [InlineData(@"C:\Cache\", @"C:\Cache\nested", true)]
    public void OverlapUsesCaseInsensitiveDirectoryBoundaries(string parent, string child, bool expected) =>
        Assert.Equal(expected, AnalysisPayloadBuilder.IsDescendant(parent, child));

    private Task<ScanSnapshot> ScanAsync() =>
        new DiskScanner().ScanAsync(new(Path.GetPathRoot(_root)!, "Tests", "NTFS", 100_000, 50_000), _root, false, null, CancellationToken.None);
}
