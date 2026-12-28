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
    public void PreparedGitMetadataIsMaskedAndUnknownStorageIsNotZero()
    {
        var snapshot = Synthetic(@"C:\", [( @"C:\Users\alice\project", 100L )]);
        var repo = Assert.Single(snapshot.Folders, f => f.Name == "project");
        repo.Git = new(GitRemoteStatus.Unchecked, @"C:\Users\alice\shared\.git", null, false, true,
            "private-url-and-error-must-not-be-shared");
        var payload = AnalysisPayloadBuilder.Build(snapshot, true);
        Assert.DoesNotContain("alice", payload.Prompt);
        Assert.DoesNotContain("private-url-and-error", payload.Prompt);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var git = json.RootElement.GetProperty("folders").EnumerateArray()
            .Single(f => f.GetProperty("path").GetString()!.EndsWith("\\project")).GetProperty("git");
        Assert.Equal("unchecked", git.GetProperty("remoteStatus").GetString());
        Assert.Equal(JsonValueKind.Null, git.GetProperty("storageSize").ValueKind);
        Assert.False(git.GetProperty("backupVerified").GetBoolean());
        Assert.True(git.GetProperty("sharedStorage").GetBoolean());
    }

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
        Assert.Equal("105 B", folders[0].GetProperty("recursiveSize").GetString());
        Assert.Equal("6 B", folders[^1].GetProperty("recursiveSize").GetString());
        var drive = json.RootElement.GetProperty("drive");
        Assert.Equal(50, drive.GetProperty("freePercent").GetInt32());
        Assert.Equal("complete", drive.GetProperty("status").GetString());
        Assert.DoesNotContain(folders, f => f.GetProperty("path").GetString() == snapshot.Scope);
        Assert.DoesNotContain("not-shared-file-name", payload.Prompt);
        Assert.Equal(Encoding.UTF8.GetByteCount(payload.Prompt), payload.Utf8Bytes);
        Assert.Equal((int)Math.Ceiling(payload.Prompt.Length / 4d), payload.ApproximateTokens);
        Assert.Equal(payload.Prompt, AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.LargestFolders, false).Prompt);
        var included = AnalysisPayloadBuilder.Build(snapshot, false, includeRoot: true);
        using var includedJson = JsonDocument.Parse(included.SnapshotJson);
        Assert.Equal(snapshot.Scope, includedJson.RootElement.GetProperty("folders")[0].GetProperty("path").GetString());
        // A folder scan does not cover the volume, so its used space is not compared with the measured total.
        using var distribution = JsonDocument.Parse(AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.SpaceDistribution, false).SnapshotJson);
        Assert.False(distribution.RootElement.TryGetProperty("volumeUsedSize", out _));
        var cleanup = AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.CleanupOpportunities, false);
        Assert.Equal(0, cleanup.FolderCount);
        Assert.Equal("No folders matched well-known cleanup locations.", cleanup.Basis);
    }

    [Fact]
    public void SpaceDistributionPartitionsEachLevelAndGroupsSmallFolders()
    {
        List<(string, long)> files =
        [
            (@"C:\Users\alice\Videos", 800), (@"C:\Users\alice", 100), (@"C:\Users\bob", 100), (@"C:\Windows", 500), (@"C:\", 100), (@"C:\Empty", 0),
            .. Enumerable.Range(1, 40).Select(i => ($@"C:\Small{i:00}", 10L))
        ];
        var payload = AnalysisPayloadBuilder.Build(Synthetic(@"C:\", files), AnalysisKind.SpaceDistribution, maskProfiles: true);
        Assert.Equal(AnalysisKind.SpaceDistribution, payload.Kind);
        Assert.StartsWith(AnalysisPayloadBuilder.DistributionInstructions, payload.Prompt);
        Assert.DoesNotContain("alice", payload.Prompt);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var top = json.RootElement.GetProperty("topLevelFolders").EnumerateArray().ToArray();
        Assert.Equal(40, top.Length);
        Assert.Equal((@"C:\Users", "50%"), (top[0].GetProperty("path").GetString(), top[0].GetProperty("share").GetString()));
        Assert.Equal([(@"C:\Users\<user-1>", "90%"), (@"C:\Users\<user-2>", "10%")], top[0].GetProperty("subfolders").EnumerateArray()
            .Select(f => (f.GetProperty("path").GetString(), f.GetProperty("share").GetString())));
        Assert.Equal((@"C:\Windows", "25%"), (top[1].GetProperty("path").GetString(), top[1].GetProperty("share").GetString()));
        Assert.False(top[1].TryGetProperty("subfolders", out _));
        Assert.Equal("100%", top[1].GetProperty("filesDirectlyInside").GetProperty("share").GetString());
        Assert.Equal(@"C:\Small38", top[^1].GetProperty("path").GetString());
        // Folders beyond the limit and empty folders are grouped, so each level still adds up to its parent.
        var other = json.RootElement.GetProperty("otherFolders");
        Assert.Equal((3, "20 B", "1%"), (other.GetProperty("count").GetInt32(), other.GetProperty("size").GetString(), other.GetProperty("share").GetString()));
        Assert.Equal("5%", json.RootElement.GetProperty("filesDirectlyInside").GetProperty("share").GetString());
        Assert.Equal("5.9 KiB", json.RootElement.GetProperty("volumeUsedSize").GetString());
        Assert.Equal(42, payload.FolderCount);
    }

    [Fact]
    public void CleanupListsOutermostWellKnownLocationsOutsideProtectedAreas()
    {
        var snapshot = Synthetic(@"C:\",
        [
            (@"C:\Users\alice\AppData\Local\Temp", 300), (@"C:\Users\alice\AppData\Local\Temp\build\Cache", 50),
            (@"C:\Users\alice\Downloads", 400), (@"C:\Users\alice\AppData\Local\Docker\wsl", 500),
            (@"C:\Users\alice\source\app\node_modules", 90), (@"C:\Users\alice\source\app\node_modules\dep\node_modules", 10),
            (@"C:\Windows\Temp", 70), (@"C:\Windows\Logs", 900), (@"C:\Program Files\App\Cache", 800), (@"C:\ProgramData\Package Cache", 700),
            (@"C:\$Recycle.Bin\S-1-5-21", 60), (@"C:\Data\Photos", 5000), (@"C:\Users\alice\AppData\Roaming\Code\Cache", 0)
        ]);
        var payload = AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.CleanupOpportunities, maskProfiles: true);
        Assert.DoesNotContain("alice", payload.Prompt);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var candidates = json.RootElement.GetProperty("candidates").EnumerateArray()
            .Select(c => (c.GetProperty("path").GetString(), c.GetProperty("category").GetString())).ToArray();
        Assert.Equal(
        [
            (@"C:\Users\<user-1>\AppData\Local\Docker", "Containers and virtual machines"), (@"C:\Users\<user-1>\Downloads", "Downloads"),
            (@"C:\Users\<user-1>\AppData\Local\Temp", "Temporary files"), (@"C:\Users\<user-1>\source\app\node_modules", "Developer packages and build caches"),
            (@"C:\Windows\Temp", "Temporary files"), (@"C:\$Recycle.Bin", "Recycle Bin")
        ], candidates);
        // Candidates never overlap, so their total is a plain sum: 500 + 400 + 350 + 100 + 70 + 60 bytes.
        Assert.Equal("1.4 KiB", json.RootElement.GetProperty("matchedSize").GetString());
        var categories = json.RootElement.GetProperty("categories").EnumerateObject().ToArray();
        Assert.Equal(candidates.Select(c => c.Item2).Distinct(), categories.Select(c => c.Name));
        Assert.All(categories, c => Assert.False(string.IsNullOrWhiteSpace(c.Value.GetProperty("safeStep").GetString())));
        Assert.Equal("Based on 6 folders matched by name and location; contents were not inspected.", payload.Basis);

        var followUp = AnalysisPayloadBuilder.FollowUp(payload, "Earlier answer.", "How do I clear Temp safely?");
        Assert.Equal(AnalysisKind.CleanupOpportunities, followUp.Kind);
        Assert.Equal(payload.SnapshotJson, followUp.SnapshotJson);
        Assert.Contains("\"What can I review to free space?\" analysis", followUp.Prompt);

        var crowded = AnalysisPayloadBuilder.Build(Synthetic(@"C:\", Enumerable.Range(1, 120).Select(i => ($@"C:\Apps\App{i:000}\Cache", 5L))),
            AnalysisKind.CleanupOpportunities, maskProfiles: false);
        using var crowdedJson = JsonDocument.Parse(crowded.SnapshotJson);
        Assert.Equal(100, crowded.FolderCount);
        Assert.Equal(120, crowdedJson.RootElement.GetProperty("matchedLocations").GetInt32());
    }

    [Fact]
    public void CleanupPrefersBuildOutputsToWholeRepositoryReviewsWithoutCountingNestedFoldersTwice()
    {
        var snapshot = Synthetic(@"C:\",
        [
            (@"C:\Work\repo\src\app\bin\Debug", 100), (@"C:\Work\repo\src\app\obj", 40),
            (@"C:\Work\repo\dist", 60), (@"C:\Work\repo\node_modules\dep\bin", 30),
            (@"C:\Work\repo\.git\logs", 900), (@"C:\Work\repo\.git\objects\build", 800),
            (@"C:\Work\repo\source", 5000), (@"C:\Work\archive\source", 50), (@"C:\Work\archive\Cache", 0)
        ]);
        foreach (var repo in snapshot.Folders.Where(f => f.Name is "repo" or "archive"))
            repo.Git = new(GitRemoteStatus.None, repo.Path + @"\.git", null, false, false, null);
        var payload = AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.CleanupOpportunities, false);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var candidates = json.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(
        [
            @"C:\Work\repo\src\app\bin", @"C:\Work\repo\dist", @"C:\Work\archive",
            @"C:\Work\repo\src\app\obj", @"C:\Work\repo\node_modules"
        ], candidates.Select(c => c.GetProperty("path").GetString()));
        Assert.Equal("280 B", json.RootElement.GetProperty("matchedSize").GetString());
        var categories = json.RootElement.GetProperty("categories");
        Assert.Equal("Regenerable build outputs", candidates[0].GetProperty("category").GetString());
        Assert.Contains("IDE", categories.GetProperty("Regenerable build outputs").GetProperty("safeStep").GetString());
        Assert.Contains("not source", categories.GetProperty("Regenerable build outputs").GetProperty("checkFirst").GetString());
        Assert.All(candidates, candidate => Assert.DoesNotContain(candidates, other =>
            AnalysisPayloadBuilder.IsDescendant(candidate.GetProperty("path").GetString()!, other.GetProperty("path").GetString()!)));
    }

    [Theory]
    [InlineData(@"C:\Work\repo", @"C:\Work\repo\bin", GitRemoteStatus.Configured, true)]
    [InlineData(@"C:\Work\repo", @"C:\Work\repo\src\obj", GitRemoteStatus.None, true)]
    [InlineData(@"C:\Work\repo", @"C:\Work\repo\BUILD", GitRemoteStatus.Unchecked, false)]
    [InlineData(@"C:\Work\repo", @"C:\Work\repo2\dist", GitRemoteStatus.Configured, false)]
    [InlineData(@"C:\Work\repo", @"C:\Tools\bin", GitRemoteStatus.Configured, false)]
    [InlineData(@"C:\Program Files\repo", @"C:\Program Files\repo\build", GitRemoteStatus.Configured, false)]
    [InlineData(@"C:\Work\repo", @"C:\Work\repo\.git\build", GitRemoteStatus.Configured, false)]
    [InlineData(@"C:\Work\repo", @"C:\Work\repo\node_modules\dependency\bin", GitRemoteStatus.Configured, false)]
    public void BuildOutputHintsNeedVerifiedRepositoryContextOutsideProtectedAndDependencyAreas(
        string repository, string path, GitRemoteStatus status, bool expected)
    {
        var snapshot = Synthetic(@"C:\", [(repository, 1), (path, 100)]);
        snapshot.Folders.Single(f => f.Path == repository).Git = new(status, null, null, false, false, null);
        using var json = JsonDocument.Parse(AnalysisPayloadBuilder.Build(snapshot, false).SnapshotJson);
        var cleanup = json.RootElement.GetProperty("folders").EnumerateArray()
            .Single(f => f.GetProperty("path").GetString() == path).GetProperty("cleanup");
        Assert.Equal(expected, cleanup.ValueKind != JsonValueKind.Null);
        if (expected) Assert.Equal("Regenerable build outputs", cleanup.GetProperty("category").GetString());
    }

    [Fact]
    public void CleanupCarriesSpecificRestoreAndCloudChecksRatherThanGenericDeletionAdvice()
    {
        var snapshot = Synthetic(@"C:\",
        [
            (@"C:\Users\alice\.nuget\packages", 100), (@"C:\Users\alice\AppData\Local\npm-cache", 90),
            (@"C:\Users\alice\OneDrive - Work\Documents", 80), (@"C:\Users\alice\OneDrive\Photos", 70),
            (@"C:\Users\alice\AppData\Local\Docker", 60), (@"C:\Windows.old", 50),
            (@"C:\Data\OneDrive", 40)
        ]);
        using var json = JsonDocument.Parse(AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.CleanupOpportunities, true).SnapshotJson);
        var categories = json.RootElement.GetProperty("categories");
        var nuget = categories.GetProperty("NuGet packages and caches");
        Assert.Contains("Visual Studio", nuget.GetProperty("safeStep").GetString());
        Assert.Contains("private feeds", nuget.GetProperty("checkFirst").GetString());
        Assert.Contains("self-healing", categories.GetProperty("npm download cache").GetProperty("safeStep").GetString());
        var cloud = categories.GetProperty("OneDrive local copies");
        Assert.Contains("Free up space, not Delete", cloud.GetProperty("safeStep").GetString());
        Assert.Contains("sync completed", cloud.GetProperty("checkFirst").GetString());
        Assert.Contains("not local space savings", cloud.GetProperty("checkFirst").GetString());
        Assert.Contains("databases", categories.GetProperty("Containers and virtual machines").GetProperty("checkFirst").GetString());
        Assert.Contains("option to go back", categories.GetProperty("Previous Windows installation").GetProperty("checkFirst").GetString());
        var candidates = json.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(6, candidates.Length);
        Assert.DoesNotContain(candidates, c => c.GetProperty("path").GetString() == @"C:\Data\OneDrive");
        Assert.DoesNotContain("alice", json.RootElement.ToString());
    }

    [Fact]
    public void FolderAdviceIsSharedAcrossAnalysisTypesWithoutAddingFoldersToFollowUps()
    {
        var snapshot = Synthetic(@"C:\", [(@"C:\Cache", 100)]);
        var folder = snapshot.Folders.Single(f => f.Name == "Cache");
        using var largest = JsonDocument.Parse(AnalysisPayloadBuilder.Build(snapshot, false).SnapshotJson);
        using var distribution = JsonDocument.Parse(AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.SpaceDistribution, false).SnapshotJson);
        var selectedPayload = AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.SelectedFolder, false, folder: folder);
        using var selected = JsonDocument.Parse(selectedPayload.SnapshotJson);
        var advice = largest.RootElement.GetProperty("folders")[0].GetProperty("cleanup");
        foreach (var other in new[] { selected.RootElement.GetProperty("folder").GetProperty("cleanup"),
            distribution.RootElement.GetProperty("topLevelFolders")[0].GetProperty("cleanup") })
            Assert.Equal(advice.EnumerateObject().Select(p => (p.Name, p.Value.GetString())),
                other.EnumerateObject().Select(p => (p.Name, p.Value.GetString())));
        var followUp = AnalysisPayloadBuilder.FollowUp(selectedPayload, "Review cached files.", "What should I keep?");
        Assert.Equal(selectedPayload.SnapshotJson, followUp.SnapshotJson);
        Assert.Equal(0, followUp.FolderCount);
    }

    [Fact]
    public void SelectedFolderCoversOnlyItsSubtreeAndLabelsNestedOverlaps()
    {
        List<(string, long)> files =
        [
            (@"C:\Users\alice\Projects", 10), (@"C:\Users\alice\Projects\web", 100), (@"C:\Users\alice\Projects\web\node_modules", 500),
            (@"C:\Users\alice\Projects\api\bin", 200), (@"C:\Users\alice\Music", 9000), (@"C:\Windows", 4000),
            .. Enumerable.Range(1, 45).Select(i => ($@"C:\Users\alice\Projects\tiny{i:00}", 1L))
        ];
        var snapshot = Synthetic(@"C:\", files);
        var folder = snapshot.Folders.Single(f => f.Path == @"C:\Users\alice\Projects");
        var payload = AnalysisPayloadBuilder.Build(snapshot, AnalysisKind.SelectedFolder, maskProfiles: true, folder: folder);
        Assert.Equal("Explain this folder: C:\\Users\\<user-1>\\Projects", payload.Title);
        Assert.DoesNotContain("alice", payload.Prompt);
        Assert.DoesNotContain("Music", payload.Prompt);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        Assert.Equal("6.2%", json.RootElement.GetProperty("folder").GetProperty("shareOfScan").GetString());
        var subfolders = json.RootElement.GetProperty("subfolders").EnumerateArray().ToArray();
        Assert.Equal(40, subfolders.Length);
        Assert.Equal(("C:\\Users\\<user-1>\\Projects\\web", "70.2%"), (subfolders[0].GetProperty("path").GetString(), subfolders[0].GetProperty("share").GetString()));
        Assert.Equal(7, json.RootElement.GetProperty("otherFolders").GetProperty("count").GetInt32());
        Assert.Equal([("C:\\Users\\<user-1>\\Projects\\web\\node_modules", "C:\\Users\\<user-1>\\Projects\\web"),
            ("C:\\Users\\<user-1>\\Projects\\api\\bin", "C:\\Users\\<user-1>\\Projects\\api")],
            json.RootElement.GetProperty("largestNested").EnumerateArray().Select(f => (f.GetProperty("path").GetString(), f.GetProperty("includedIn").GetString())));
        Assert.Equal(42, payload.FolderCount);
        var otherScan = Synthetic(@"C:\", [(@"C:\Users\alice\Projects", 10)]);
        Assert.Throws<ArgumentException>(() => AnalysisPayloadBuilder.Build(otherScan, AnalysisKind.SelectedFolder, true, folder: folder));
    }

    [Fact]
    public void TypesNeedingUncapturedScanDataCannotBeBuilt()
    {
        var snapshot = Synthetic(@"C:\", [(@"C:\Data", 10)]);
        Assert.NotEmpty(AnalysisType.Unavailable);
        foreach (var type in AnalysisType.Unavailable)
        {
            var error = Assert.Throws<ArgumentException>(() => AnalysisPayloadBuilder.Build(snapshot, type.Kind, false));
            Assert.Contains(type.MissingData!, error.Message);
        }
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

    [Fact]
    public void ResponsesRestoreOnlyThisPayloadsProfilesAndFollowUpsMaskThemAgain()
    {
        var snapshot = Synthetic(@"C:\", [(@"C:\Users\alice\Downloads", 500), (@"C:\Users\bob\Cache", 300)]);
        var payload = AnalysisPayloadBuilder.Build(snapshot, true);
        string response = "Check `C:\\Users\\<USER-1>\\Downloads` and `C:/Users/<user-2>/Cache` for <user-1>.\n\n"
            + "## Follow-up questions\n- What holds C:\\Users\\<user-1>\\Downloads?\n- What holds <user-2>?\n- What holds <user-99>?";
        string restored = payload.RestoreProfiles(response);
        Assert.Contains(@"C:\Users\alice\Downloads", restored);
        Assert.Contains("C:/Users/bob/Cache", restored);
        Assert.Contains("for alice.", restored);
        Assert.Contains("<user-99>", restored);
        var (body, questions) = CopilotResponse.SplitFollowUps(restored);
        Assert.Contains("alice", questions[0]);
        var followUp = AnalysisPayloadBuilder.FollowUp(payload, body, questions[0]);
        Assert.DoesNotContain("alice", followUp.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob", followUp.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(payload.SnapshotJson, followUp.SnapshotJson);
        Assert.Equal(restored, followUp.RestoreProfiles(response));
        var next = AnalysisPayloadBuilder.FollowUp(followUp, restored, questions[1]);
        Assert.DoesNotContain("bob", next.Prompt);
        Assert.Contains("<user-2>", next.Prompt);
        Assert.Contains("alice2", AnalysisPayloadBuilder.FollowUp(payload, "", @"What holds C:\Users\alice2?").Prompt);
        Assert.Equal(response, AnalysisPayloadBuilder.Build(snapshot, false).RestoreProfiles(response));
        var other = AnalysisPayloadBuilder.Build(Synthetic(@"C:\", [(@"C:\Users\carol\Cache", 100)]), true);
        Assert.Equal("carol / <user-2>", other.RestoreProfiles("<user-1> / <user-2>"));
        Assert.DoesNotContain("alice", JsonSerializer.Serialize(payload));
        Assert.DoesNotContain("bob", JsonSerializer.Serialize(payload));
    }

    [Theory]
    [InlineData(AnalysisKind.LargestFolders)]
    [InlineData(AnalysisKind.SpaceDistribution)]
    [InlineData(AnalysisKind.CleanupOpportunities)]
    [InlineData(AnalysisKind.SelectedFolder)]
    public void EveryAnalysisTypeKeepsItsLocalProfileMapping(AnalysisKind kind)
    {
        var snapshot = Synthetic(@"C:\", [(@"C:\Users\alice\Downloads", 100)]);
        var folder = snapshot.Folders.Single(f => f.Path == @"C:\Users\alice");
        var payload = AnalysisPayloadBuilder.Build(snapshot, kind, true, folder: folder);
        Assert.DoesNotContain("alice", payload.Prompt);
        Assert.Equal(@"C:\Users\alice\Downloads", payload.RestoreProfiles(@"C:\Users\<user-1>\Downloads"));
    }

    [Theory]
    [InlineData(@"C:\Users\<user-1>\Cache", @"C:\Users\alice\Cache")]
    [InlineData(@"C:\Users\<user-2>\Cache", @"C:\Users\bob\Cache")]
    [InlineData(@"c:/USERS/<user-1>/cache/", @"C:\Users\alice\Cache")]
    [InlineData("\"C:\\Data\"", @"C:\Data")]
    // Paths that this scan does not hold, however plausible, lead nowhere.
    [InlineData(@"C:\Users\<user-1>\Downloads", null)]
    [InlineData(@"C:\Users\<user-3>\Cache", null)]
    [InlineData(@"C:\Users\alice2\Cache", null)]
    [InlineData(@"C:\Data2", null)]
    [InlineData(@"C:\Users\bob\..\alice\Cache", null)]
    [InlineData(@"C:\Data\\", null)]
    [InlineData(@"D:\Data", null)]
    [InlineData("Cache", null)]
    [InlineData(@"C:\", null)]
    [InlineData("C:", null)]
    [InlineData("", null)]
    public void AnswerPathsLeadOnlyToFoldersOfTheScan(string path, string? expected)
    {
        var snapshot = Synthetic(@"C:\", [(@"C:\Users\alice\Cache", 500), (@"C:\Users\bob\Cache", 300), (@"C:\Data", 100)]);
        var payload = AnalysisPayloadBuilder.Build(snapshot, true);
        Assert.Equal(expected, FolderLookup.Find(snapshot.Root, ByParent(snapshot.Folders), payload.RestoreProfiles(path))?.Path);
    }

    [Fact]
    public void AnswerPathsAreNotGuessedBetweenNamesThatDifferOnlyByCase()
    {
        // A scan of a folder, not a drive: paths above or beside it are outside the scan.
        var root = new FolderEntry(@"C:\Work", null);
        FolderEntry upper = new(@"C:\Work\Build", root), lower = new(@"C:\Work\build", root);
        var children = ByParent([root, upper, lower]);
        Assert.Same(upper, FolderLookup.Find(root, children, @"C:\Work\Build"));
        Assert.Same(lower, FolderLookup.Find(root, children, @"C:\Work\build"));
        Assert.Null(FolderLookup.Find(root, children, @"C:\Work\BUILD"));
        Assert.Null(FolderLookup.Find(root, children, @"C:\Workbench\Build"));
        Assert.Null(FolderLookup.Find(root, children, @"C:\Build"));
    }

    [Fact]
    public async Task SizesAreCultureInvariantAndFollowUpsReuseTheSharedSnapshot()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "Users", "alice", "Cache")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "data.bin"), new byte[1536]);
        var snapshot = await ScanAsync();
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        AnalysisPayload basis;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
            basis = AnalysisPayloadBuilder.Build(snapshot, true);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
        using var json = JsonDocument.Parse(basis.SnapshotJson);
        Assert.Equal("1.5 KiB", json.RootElement.GetProperty("folders")[0].GetProperty("recursiveSize").GetString());

        var followUp = AnalysisPayloadBuilder.FollowUp(basis, "Earlier answer about Cache.", "What is stored in Cache?");
        Assert.Equal(basis.SnapshotJson, followUp.SnapshotJson);
        Assert.Contains(basis.SnapshotJson, followUp.Prompt);
        Assert.Contains("What is stored in Cache?", followUp.Prompt);
        Assert.Contains("Earlier answer about Cache.", followUp.Prompt);
        Assert.DoesNotContain("alice", followUp.Prompt);
        Assert.True(followUp.Masked);
    }

    [Fact]
    public void StandaloneDiskQuestionsNeedNoScanAndFollowUpsKeepThatContext()
    {
        var payload = AnalysisPayloadBuilder.Question("  What is Storage Sense?  ");
        Assert.True(payload.IsStandaloneQuestion);
        Assert.False(payload.Masked);
        Assert.Equal("{}", payload.SnapshotJson);
        Assert.Equal(0, payload.FolderCount);
        Assert.Null(payload.Kind);
        Assert.Equal("Ask Copilot", payload.Title);
        Assert.Contains("What is Storage Sense?", payload.Prompt);
        Assert.DoesNotContain("SNAPSHOT:", payload.Prompt);
        var followUp = AnalysisPayloadBuilder.FollowUp(payload, "Windows manages temporary files.", "How do I enable it?");
        Assert.True(followUp.IsStandaloneQuestion);
        Assert.Equal("{}", followUp.SnapshotJson);
        Assert.Contains("read-only Windows storage advisor", followUp.Prompt);
        Assert.Throws<ArgumentException>(() => AnalysisPayloadBuilder.Question(" "));
        Assert.Throws<ArgumentException>(() => AnalysisPayloadBuilder.Question(new string('x', 2001)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public void EmptyQuestionsAreRejected(string question)
    {
        var basis = new AnalysisPayload("prompt", "{}", 0, true);
        Assert.Throws<ArgumentException>(() => AnalysisPayloadBuilder.FollowUp(basis, "", question));
    }

    [Fact]
    public void FreeTextQuestionsAreBoundedAndPreserveTheApprovedContext()
    {
        var basis = new AnalysisPayload("prompt", "{\"folders\":[]}", 0, true)
            { Kind = AnalysisKind.SelectedFolder, Subject = @"C:\Cache" };
        string question = new('x', 2000);
        var payload = AnalysisPayloadBuilder.FollowUp(basis, "", question);
        Assert.Contains(question, payload.Prompt);
        Assert.Equal(basis.SnapshotJson, payload.SnapshotJson);
        Assert.Equal(basis.Kind, payload.Kind);
        Assert.Equal(basis.Subject, payload.Subject);
        Assert.Throws<ArgumentException>(() => AnalysisPayloadBuilder.FollowUp(basis, "", question + "x"));
    }

    [Theory]
    [InlineData("## Follow-up questions")]
    [InlineData("### Suggested follow-ups:")]
    [InlineData("**Follow-up questions:**")]
    public void FollowUpQuestionsAreSeparatedFromTheDisplayedAnswer(string heading)
    {
        string answer = $"**Most of the space is packages.**\n\n## Next steps\n\n1. **Packages** – `C:\\Data`, 12 GiB\n   - **Do:** clear them.\n   - **Check first:** nothing is building.\n\n{heading}\n\n"
            + "1. What is `node_modules`?\n2. **How can I clean temp files?**\n- \"Is Docker data safe to prune?\"\n- A fourth question is ignored";
        var (body, questions) = CopilotResponse.SplitFollowUps(answer);
        Assert.StartsWith("**Most of the space is packages.**", body);
        Assert.EndsWith("   - **Check first:** nothing is building.", body);
        Assert.Equal(["What is node_modules?", "How can I clean temp files?", "Is Docker data safe to prune?"], questions);
        var (unchanged, none) = CopilotResponse.SplitFollowUps("## Biggest space users\n\n- Follow-up items are not a heading");
        Assert.Equal("## Biggest space users\n\n- Follow-up items are not a heading", unchanged);
        Assert.Empty(none);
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

    private static Dictionary<FolderEntry, FolderEntry[]> ByParent(IEnumerable<FolderEntry> folders) =>
        folders.Where(f => f.Parent is not null).GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray());

    /// <summary>A whole-volume scan of made-up paths: each entry adds one file of the given size to a folder and creates its ancestors.</summary>
    private static ScanSnapshot Synthetic(string volumeRoot, IEnumerable<(string Path, long Bytes)> files)
    {
        var folders = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase) { [volumeRoot] = new(volumeRoot, null) };
        FolderEntry Folder(string path) => folders.TryGetValue(path, out var folder) ? folder
            : folders[path] = new FolderEntry(path, Folder(Path.GetDirectoryName(path)!));
        foreach (var (path, bytes) in files)
        {
            var folder = Folder(path);
            folder.DirectBytes += bytes;
            folder.DirectFileCount++;
        }
        foreach (var folder in folders.Values.OrderByDescending(f => f.Depth))
        {
            folder.RecursiveBytes += folder.DirectBytes;
            folder.FileCount += folder.DirectFileCount;
            if (folder.Parent is { } parent) { parent.RecursiveBytes += folder.RecursiveBytes; parent.FileCount += folder.FileCount; }
        }
        return new(new(volumeRoot, "Tests", "NTFS", 10_000, 4_000), volumeRoot, "Synthetic", DateTimeOffset.Now, TimeSpan.Zero, [.. folders.Values], 0, 0, []);
    }
}
