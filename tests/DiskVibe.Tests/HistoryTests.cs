using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class HistoryTests : IDisposable
{
    private const string Standard = "Standard enumeration (2 workers)";
    private static readonly VolumeInfo Drive = new(@"Q:\", "Data", "NTFS", 1_000_000, 400_000);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DiskVibe-history-" + Guid.NewGuid().ToString("N"));
    private string HistoryFolder => Path.Combine(_root, "History");

    public HistoryTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void LargeComparisonLoadsHistoryAndFindsChangesWithinTwoSeconds()
    {
        var beforeRoot = new FolderEntry(@"Q:\", null) { RecursiveBytes = 19_999 };
        var beforeFolders = new List<FolderEntry> { beforeRoot };
        for (int i = 0; i < 19_999; i++)
            beforeFolders.Add(new FolderEntry($@"Q:\old-{i}", beforeRoot) { RecursiveBytes = 1 });
        var before = new ScanSnapshot(Drive, @"Q:\", Standard, DateTimeOffset.Now.AddDays(-1), TimeSpan.Zero, beforeFolders, 0, 0, []);
        var store = new ScanHistoryStore(HistoryFolder);
        var saved = store.Save(before)!;
        var root = new FolderEntry(@"Q:\", null) { RecursiveBytes = 400_000 };
        var folders = new List<FolderEntry> { root };
        var parent = root;
        for (int i = 0; i < 80; i++)
        {
            parent = new FolderEntry(Path.Combine(parent.Path, "sub"), parent) { RecursiveBytes = 400_000 };
            folders.Add(parent);
        }
        for (int i = 0; i < 400_000; i++)
            folders.Add(new FolderEntry(Path.Combine(parent.Path, $"new-{i}"), parent) { RecursiveBytes = 1 });
        var current = new ScanSnapshot(Drive, @"Q:\", Standard, DateTimeOffset.Now, TimeSpan.Zero, folders, 0, 0, []);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var comparison = ScanComparison.Create(current, store.Load(saved));
        timer.Stop();
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"Loading and comparing 400,000 folders took {timer.Elapsed.TotalSeconds:0.00}s.");
        Assert.Equal(400_000 - 19_999, comparison.MeasuredChange);
        Assert.Equal(100, comparison.LargestChanges.Count);
        Assert.Equal(FolderChangeKind.Added, comparison.ChangeOf(parent).Kind);
        Assert.Equal(19_999, comparison.MissingChildren(root).Count);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.Load(saved, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => ScanComparison.Create(current, store.Load(saved),
            cancellationToken: cancelled.Token));
    }

    [Fact]
    public void ManyNewBranchesCompareWithinTwoSeconds()
    {
        var store = new ScanHistoryStore(HistoryFolder);
        var saved = store.Save(Tree(@"Q:\", []))!;
        var root = new FolderEntry(@"Q:\", null) { RecursiveBytes = 600_000 };
        var folders = new List<FolderEntry> { root };
        for (int i = 0; i < 300_000; i++)
        {
            var parent = new FolderEntry($@"Q:\new-{i:000000}", root) { RecursiveBytes = 2 };
            folders.Add(parent);
            folders.Add(new FolderEntry(parent.Path + @"\child", parent) { RecursiveBytes = 1 });
        }
        var current = new ScanSnapshot(Drive, @"Q:\", Standard, DateTimeOffset.Now, TimeSpan.Zero, folders, 0, 0, []);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var comparison = ScanComparison.Create(current, store.Load(saved));
        timer.Stop();

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"Loading and comparing 600,000 new folders took {timer.Elapsed.TotalSeconds:0.00}s.");
        Assert.Equal(600_000, comparison.MeasuredChange);
        Assert.Equal(100, comparison.LargestChanges.Count);
        Assert.NotNull(comparison.SelectionNote);
        Assert.Equal(FolderChangeKind.Added, comparison.ChangeOf(folders[^1]).Kind);
    }

    [Fact]
    public void QuickSummaryBoundsNewFoldersButKeepsIndividualChangesAndSavedRemovals()
    {
        var before = Tree(@"Q:\", [("kept", 10), ("removed", 500)]);
        var after = Tree(@"Q:\", Enumerable.Range(0, 150).Select(i => ($"new-{i:000}", 1_000L + i))
            .Append(("kept", 10L)).ToArray());
        var store = new ScanHistoryStore(HistoryFolder);
        var baseline = store.Load(store.Save(before)!);
        var comparison = ScanComparison.Create(after, baseline, largestChanges: 200);

        Assert.Equal(101, comparison.LargestChanges.Count);
        Assert.Contains(comparison.LargestChanges, c => c.Path == @"Q:\removed" && c.Kind == FolderChangeKind.Removed);
        Assert.DoesNotContain(comparison.LargestChanges, c => c.Path == @"Q:\new-049");
        Assert.Equal(FolderChangeKind.Added, comparison.ChangeOf(Folder(after, "new-049")).Kind);
        Assert.Equal(FolderChangeKind.Unchanged, comparison.ChangeOf(Folder(after, "kept")).Kind);
        Assert.Equal(after.Root.RecursiveBytes - before.Root.RecursiveBytes, comparison.MeasuredChange);
        Assert.Contains("100 largest current folders", comparison.SelectionNote);
        using var payload = JsonDocument.Parse(ComparisonPayloadBuilder.Build(comparison, false).SnapshotJson);
        Assert.Equal(comparison.SelectionNote, payload.RootElement.GetProperty("selectionNote").GetString());

        var reversed = ScanComparison.Create(after with { Folders = after.Folders.Reverse().ToArray() }, baseline, largestChanges: 200);
        Assert.Equal(comparison.LargestChanges, reversed.LargestChanges);
    }

    [Fact]
    public void QuickSummaryBreaksEqualSizeCandidateTiesByPath()
    {
        var before = Tree(@"Q:\", []);
        var after = Tree(@"Q:\", Enumerable.Range(0, 150).Reverse().Select(i => ($"new-{i:000}", 1L)).ToArray());
        var store = new ScanHistoryStore(HistoryFolder);
        var comparison = ScanComparison.Create(after, store.Load(store.Save(before)!));

        Assert.Equal(Enumerable.Range(0, 100).Select(i => $@"Q:\new-{i:000}"), comparison.LargestChanges.Select(c => c.Path));
        Assert.Equal(FolderChangeKind.Added, comparison.ChangeOf(Folder(after, "new-149")).Kind);
        Assert.NotNull(comparison.SelectionNote);
    }

    [Fact]
    public void MissingDescendantsUseTheirNearestSharedAncestorsListingStatus()
    {
        var before = Tree(@"Q:\", [(@"missing\child\leaf", 40), (@"unreadable\child\leaf", 80)]);
        var after = Tree(@"Q:\", [("unreadable", 0)], unreadable: ["unreadable"]);
        var store = new ScanHistoryStore(HistoryFolder);
        var comparison = ScanComparison.Create(after, store.Load(store.Save(before)!));

        Assert.Contains(comparison.LargestChanges, c => c.Path == @"Q:\missing\child\leaf"
            && c.Kind == FolderChangeKind.Removed && !c.Incomplete);
        Assert.DoesNotContain(comparison.LargestChanges, c => c.Path == @"Q:\unreadable\child\leaf");
        var unknown = Assert.Single(comparison.MissingChildren(Folder(after, "unreadable")));
        Assert.Equal(FolderChangeKind.NotFound, unknown.Kind);
        Assert.True(unknown.Incomplete);
    }

    [Fact]
    public async Task CompletedScansSurviveARestartWithoutFileNames()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "Data")).FullName;
        Directory.CreateDirectory(Path.Combine(data, "Photos", "2026"));
        Directory.CreateDirectory(Path.Combine(data, "Empty"));
        await File.WriteAllBytesAsync(Path.Combine(data, "Photos", "2026", "secret-file-name.jpg"), new byte[300]);
        await File.WriteAllBytesAsync(Path.Combine(data, "top-level-file.bin"), new byte[7]);
        var snapshot = await new DiskScanner().ScanAsync(Drive with { Root = Path.GetPathRoot(data)! }, data, false, null, CancellationToken.None);

        var saved = new ScanHistoryStore(HistoryFolder).Save(snapshot)!;
        string file = Path.Combine(HistoryFolder, saved.Id + ".json.gz");
        string text;
        using (var reader = new StreamReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress))) text = await reader.ReadToEndAsync();
        Assert.Contains("Photos", text);
        Assert.DoesNotContain("secret-file-name", text);
        Assert.DoesNotContain("top-level-file", text);

        // A new store instance stands in for a restarted app.
        var reopened = new ScanHistoryStore(HistoryFolder);
        var listed = Assert.Single(reopened.List());
        Assert.Equal(saved.Id, listed.Id);
        Assert.Equal(snapshot.CapturedAt, listed.CapturedAt);
        Assert.Equal(snapshot.Scope, listed.Scope);
        Assert.Equal(snapshot.Method, listed.Method);
        Assert.Equal(snapshot.Accounting, listed.Accounting);
        Assert.Equal(307, listed.MeasuredBytes);
        Assert.Equal(2, listed.FileCount);
        Assert.Equal(4, listed.FolderCount);
        Assert.Equal(400_000, listed.FreeBytes);
        Assert.Equal("Data", listed.VolumeLabel);
        Assert.False(listed.IsIncomplete);
        Assert.True(listed.AllFoldersRecorded);
        Assert.True(listed.FileBytes > 0);

        var loaded = reopened.Load(listed);
        Assert.Equal(4, loaded.Folders.Count);
        Assert.Equal(data, loaded.Folders[0].Path);
        foreach (var folder in loaded.Folders.Skip(1))
        {
            var original = Assert.Single(snapshot.Folders, f => f.Path == folder.Path);
            Assert.Equal(original.Parent!.Path, loaded.Folders[folder.Parent].Path);
            Assert.Equal((original.RecursiveBytes, original.DirectBytes, original.FileCount), (folder.RecursiveBytes, folder.DirectBytes, folder.FileCount));
        }
        var same = ScanComparison.Create(snapshot, loaded);
        Assert.Empty(same.Warnings);
        Assert.Empty(same.LargestChanges);
        Assert.All(snapshot.Folders, f => Assert.Equal(FolderChangeKind.Unchanged, same.ChangeOf(f).Kind));
    }

    [Fact]
    public void KeepsTheLargestFoldersAsANavigableTreeAndAccountsForTheRest()
    {
        var snapshot = Tree(@"Q:\", [("", 1), (@"A\big", 500), (@"A\mid", 300), (@"A\small", 5), (@"A\tiny", 1), ("B", 50), (@"B\x", 40), ("C", 2)]);
        var recorded = ScanHistoryStore.Record(snapshot, 5, out long threshold);
        Assert.Equal(90, threshold);
        Assert.Equal([@"Q:\", @"Q:\A", @"Q:\B", @"Q:\A\big", @"Q:\A\mid"], recorded.Select(f => f.Path));
        Assert.Equal(-1, recorded[0].Parent);
        Assert.All(recorded.Skip(1), f => Assert.Equal(Path.GetDirectoryName(f.Path), recorded[f.Parent].Path));
        Assert.Equal((2L, 1), (recorded[0].UnrecordedBytes, recorded[0].UnrecordedFolders));
        Assert.Equal((6L, 2), (recorded[1].UnrecordedBytes, recorded[1].UnrecordedFolders));
        Assert.Equal((40L, 1), (recorded[2].UnrecordedBytes, recorded[2].UnrecordedFolders));

        // Equal sizes along a chain keep the shallower folder, so the kept set still contains every ancestor.
        var chain = ScanHistoryStore.Record(Tree(@"Q:\", [(@"P\Q\R", 10)]), 2, out long chainThreshold);
        Assert.Equal([@"Q:\", @"Q:\P"], chain.Select(f => f.Path));
        Assert.Equal(10, chainThreshold);
        Assert.Equal((10L, 1), (chain[1].UnrecordedBytes, chain[1].UnrecordedFolders));

        var store = new ScanHistoryStore(HistoryFolder, maxFolders: 5);
        var saved = store.Save(snapshot)!;
        Assert.Equal((5, 9L, 90L), (saved.RecordedFolders, saved.FolderCount, saved.RecordedThreshold));
        Assert.False(saved.AllFoldersRecorded);
        Assert.Equal(recorded, store.Load(saved).Folders);
    }

    [Fact]
    public void RetentionDeletionAndTheSaveSettingPersist()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(1));
        var store = new ScanHistoryStore(HistoryFolder, maxScansPerScope: 2);
        for (int i = 0; i < 3; i++) store.Save(Tree(@"Q:\", [("A", 10 + i)], captured: start.AddDays(i)));
        var other = store.Save(Tree(@"R:\", [("A", 1)], volume: Drive with { Root = @"R:\" }, captured: start))!;

        var listed = store.List();
        Assert.Equal([start.AddDays(2), start.AddDays(1)], listed.Where(s => s.Scope == @"Q:\").Select(s => s.CapturedAt));
        Assert.Contains(listed, s => s.Id == other.Id);
        Assert.True(store.Delete(listed[0]));
        Assert.False(store.Delete(listed[0]));
        Assert.Equal(2, store.List().Count);
        Assert.Throws<ArgumentException>(() => store.Delete(listed[0] with { Id = @"..\settings" }));

        store.SaveEnabled = false;
        var restarted = new ScanHistoryStore(HistoryFolder, maxScansPerScope: 2);
        Assert.False(restarted.SaveEnabled);
        Assert.Null(restarted.Save(Tree(@"Q:\", [("A", 99)])));
        Assert.Equal(2, restarted.List().Count);

        File.WriteAllText(Path.Combine(HistoryFolder, "leftover.json.gz.0123.tmp"), "");
        Assert.Equal(2, restarted.DeleteAll());
        Assert.Empty(restarted.List());
        Assert.Equal(["settings.json"], Directory.GetFiles(HistoryFolder).Select(Path.GetFileName));
        Assert.False(new ScanHistoryStore(HistoryFolder).SaveEnabled);
        restarted.SaveEnabled = true;
        Assert.NotNull(new ScanHistoryStore(HistoryFolder).Save(Tree(@"Q:\", [("A", 1)])));
    }

    [Fact]
    public void DamagedOrUnknownHistoryFilesAreSkippedOrReported()
    {
        var store = new ScanHistoryStore(HistoryFolder);
        var saved = store.Save(Tree(@"Q:\", [("A", 1), ("B", 2), ("C", 3)]))!;
        File.WriteAllText(Path.Combine(HistoryFolder, "scan-20260101-000000-deadbeef.json.gz"), "not compressed");
        WriteCompressed("scan-20260102-000000-0badf00d.json.gz",
            """{"format":"DiskVibe scan history","version":2,"scan":{"id":"scan-20260102-000000-0badf00d","recordedFolders":1}}""", """{"path":"Q:\\","parent":-1}""");
        Assert.Equal(saved.Id, Assert.Single(store.List()).Id);

        string file = Path.Combine(HistoryFolder, saved.Id + ".json.gz");
        string[] lines;
        using (var reader = new StreamReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress)))
            lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);
        WriteCompressed(Path.GetFileName(file), lines[..3]);
        Assert.Throws<InvalidDataException>(() => store.Load(saved));

        File.WriteAllText(Path.Combine(HistoryFolder, "settings.json"), "{ damaged");
        // A damaged setting may hide an earlier opt-out, so saving stays off until the user chooses again.
        Assert.False(new ScanHistoryStore(HistoryFolder).SaveEnabled);
    }

    [Fact]
    public void ComparisonShowsGrowthAdditionsAndRemovalsWithoutDoubleCounting()
    {
        var before = Tree(@"Q:\", [("", 5), (@"Users\alice\Downloads", 100), (@"Users\alice\Cache", 50), ("Projects", 10), (@"Projects\old", 200), ("Windows", 300)],
            captured: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var after = Tree(@"Q:\", [("", 15), (@"Users\alice\Downloads", 400), (@"Users\alice\Cache", 50), (@"Users\alice\Videos", 250), ("Projects", 10), ("Windows", 300)],
            volume: Drive with { FreeBytes = 399_000 }, captured: new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var store = new ScanHistoryStore(HistoryFolder);
        var comparison = ScanComparison.Create(after, store.Load(store.Save(before)!));

        Assert.Empty(comparison.Warnings);
        Assert.Null(comparison.RecordingNote);
        Assert.Equal(360, comparison.MeasuredChange);
        Assert.Equal(1_000, comparison.UsedChange);
        Assert.Equal(0, comparison.FileCountChange);
        var users = Folder(after, "Users");
        Assert.Equal((FolderChangeKind.Grown, 150L, 700L), Describe(comparison.ChangeOf(users)));
        var videos = comparison.ChangeOf(Folder(after, @"Users\alice\Videos"));
        Assert.Equal((FolderChangeKind.Added, (long?)null, 250L), (videos.Kind, videos.Before, videos.After));
        Assert.Equal(("none", "+250 B", "new"), (videos.BeforeText(), videos.ChangeText(), videos.StatusText));
        Assert.Equal(FolderChangeKind.Unchanged, comparison.ChangeOf(Folder(after, @"Users\alice\Cache")).Kind);
        var projects = Folder(after, "Projects");
        Assert.Equal((FolderChangeKind.Shrunk, 210L, 10L), Describe(comparison.ChangeOf(projects)));
        var removed = Assert.Single(comparison.MissingChildren(projects));
        Assert.Equal((@"Q:\Projects\old", FolderChangeKind.Removed, 200L, -200L), (removed.Path, removed.Kind, removed.Before!.Value, removed.Delta));
        Assert.Equal("\u2212200 B", removed.ChangeText());

        // Sibling changes, removed subfolders and files directly inside add up to the folder's own change: nothing is counted twice.
        foreach (var folder in new[] { after.Root, users, Folder(after, @"Users\alice"), projects })
        {
            long children = after.Folders.Where(f => f.Parent == folder).Sum(f => comparison.ChangeOf(f).Delta)
                + comparison.MissingChildren(folder).Sum(c => c.Delta) + comparison.DirectChange(folder)!.Value;
            Assert.Equal(comparison.ChangeOf(folder).Delta, children);
        }
        Assert.Equal(10, comparison.DirectChange(after.Root));
        Assert.Null(comparison.DirectChange(Folder(after, @"Users\alice\Videos")));
        Assert.Equal([@"Q:\Users", @"Q:\Users\alice", @"Q:\Users\alice\Downloads", @"Q:\Users\alice\Videos", @"Q:\Projects", @"Q:\Projects\old"],
            comparison.LargestChanges.Select(c => c.Path));
    }

    [Fact]
    public void ComparisonFlagsIncompatibleIncompleteAndUnrecordedData()
    {
        var before = Tree(@"Q:\", [(@"Big\keep", 1_000), (@"Big\small", 30), (@"Big\gone", 20), ("Exact", 500), (@"Exact\sub", 400)],
            method: Standard, errors: 2, incomplete: [@"Big\gone"], captured: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var store = new ScanHistoryStore(HistoryFolder, maxFolders: 5);
        var saved = store.Save(before)!;
        Assert.Equal(400, saved.RecordedThreshold);
        var after = Tree(@"Q:\", [(@"Big\keep", 1_000), (@"Big\small", 2_000), (@"Big\gone", 20), ("Exact", 500), (@"Exact\sub", 400), (@"Exact\fresh", 64)],
            method: "NTFS raw MFT (unique file IDs)", errors: 1, incomplete: ["Exact"],
            volume: Drive with { Label = "Other disk" }, captured: new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
        var comparison = ScanComparison.Create(after, store.Load(saved));

        Assert.Collection(comparison.Warnings,
            w => Assert.Contains("label, file system or capacity changed", w),
            w => Assert.Contains("counted space differently (Standard enumeration (2 workers) before, NTFS raw MFT (unique file IDs) now)", w),
            w => Assert.Contains("saved scan was incomplete (2 unreadable areas or records)", w),
            w => Assert.Contains("This scan is incomplete (1 unreadable area or record)", w));
        Assert.Contains("largest of 7 folders, down to 400 B", comparison.RecordingNote);

        // Big kept "keep" but not its two smaller subfolders, so their earlier sizes are only bounded.
        var small = comparison.ChangeOf(Folder(after, @"Big\small"));
        Assert.Equal((FolderChangeKind.NotRecordedBefore, (long?)50, 2_000L), (small.Kind, small.BeforeBound, small.After));
        Assert.Equal(("≤ 50 B", "+1.9 KiB to +2 KiB", 1_950L),
            (small.BeforeText(CultureInfo.InvariantCulture), small.ChangeText(CultureInfo.InvariantCulture), small.Significance));
        // The unrecorded "gone" was partly unreadable, so the bound may be too low: the row is marked partial.
        Assert.True(small.Incomplete);
        // Exact kept all of its subfolders, so a folder that is not in the saved scan is new.
        var fresh = comparison.ChangeOf(Folder(after, @"Exact\fresh"));
        Assert.Equal((FolderChangeKind.Added, 64L), (fresh.Kind, fresh.Delta));
        Assert.True(comparison.ChangeOf(Folder(after, "Exact")).Incomplete);
        Assert.Empty(comparison.MissingChildren(Folder(after, "Big")));

        var newer = ScanComparison.Create(after with { CapturedAt = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero) }, store.Load(saved));
        Assert.Contains(newer.Warnings, w => w.Contains("newer than this scan"));
        Assert.Throws<ArgumentException>(() => ScanComparison.Create(Tree(@"R:\", [("A", 1)], volume: Drive with { Root = @"R:\" }), store.Load(saved)));
    }

    [Fact]
    public void FoldersThatCouldNotBeListedMakeChangesUnknownInsteadOfNewOrRemoved()
    {
        // Foo could not be listed by the saved scan; Bar cannot be listed now. Baz was readable both times.
        var before = Tree(@"Q:\", [("Foo", 0), (@"Bar\Old", 500), (@"Baz\kept", 10)], errors: 1, unreadable: ["Foo"],
            captured: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var after = Tree(@"Q:\", [(@"Foo\Big", 1_000), ("Bar", 0), (@"Baz\kept", 10), (@"Baz\fresh", 20)], errors: 1, unreadable: ["Bar"],
            captured: new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var store = new ScanHistoryStore(HistoryFolder);
        var saved = store.Load(store.Save(before)!);
        Assert.True(saved.Folders.Single(f => f.Path == @"Q:\Foo").ListingIncomplete);
        Assert.False(saved.Folders[0].ListingIncomplete);
        var comparison = ScanComparison.Create(after, saved);

        var big = comparison.ChangeOf(Folder(after, @"Foo\Big"));
        Assert.Equal((FolderChangeKind.NotRecordedBefore, (long?)null, true), (big.Kind, big.BeforeBound, big.Incomplete));
        Assert.Equal(("unknown", "unknown", "earlier size unknown", 0L), (big.BeforeText(), big.ChangeText(), big.StatusText, big.Significance));
        var old = Assert.Single(comparison.MissingChildren(Folder(after, "Bar")));
        Assert.Equal((FolderChangeKind.NotFound, true, 0L), (old.Kind, old.Incomplete, old.Delta));
        Assert.Equal(("500 B", "unknown", "unknown"), (old.BeforeText(), old.AfterText(), old.ChangeText()));
        var fresh = comparison.ChangeOf(Folder(after, @"Baz\fresh"));
        Assert.Equal((FolderChangeKind.Added, false), (fresh.Kind, fresh.Incomplete));
        // The unreadable folders keep their counted change, marked partial; unknown changes are never ranked.
        Assert.Equal((FolderChangeKind.Grown, true), (comparison.ChangeOf(Folder(after, "Foo")).Kind, comparison.ChangeOf(Folder(after, "Foo")).Incomplete));
        Assert.True(comparison.ChangeOf(Folder(after, "Bar")).Incomplete);
        Assert.Equal([@"Q:\Foo", @"Q:\Bar", @"Q:\Baz", @"Q:\Baz\fresh"], comparison.LargestChanges.Select(c => c.Path));
    }

    [Fact]
    public void ComparisonPayloadIsBoundedMaskedAndSortedByChange()
    {
        var folders = Enumerable.Range(0, 120).Select(i => ($@"Users\alice\f{i:000}", 1_024L)).ToArray();
        var before = Tree(@"Q:\", folders, captured: new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var after = Tree(@"Q:\", folders.Select((f, i) => (f.Item1, f.Item2 + 1_024L * (i + 1))).ToArray(),
            captured: new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var store = new ScanHistoryStore(HistoryFolder);
        var comparison = ScanComparison.Create(after, store.Load(store.Save(before)!));

        var culture = CultureInfo.CurrentCulture;
        AnalysisPayload payload;
        try
        {
            CultureInfo.CurrentCulture = new("de-DE");
            payload = ComparisonPayloadBuilder.Build(comparison, maskProfiles: true);
        }
        finally { CultureInfo.CurrentCulture = culture; }
        Assert.StartsWith(ComparisonPayloadBuilder.Instructions, payload.Prompt);
        Assert.Contains(payload.SnapshotJson, payload.Prompt);
        Assert.DoesNotContain("alice", payload.Prompt);
        Assert.True(payload.Masked);
        Assert.Equal(100, payload.FolderCount);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var entries = json.RootElement.GetProperty("folders").EnumerateArray().ToArray();
        Assert.Equal(100, entries.Length);
        // Users and Users\<user-1> grew the most; they contain every other entry.
        Assert.Equal(@"Q:\Users", entries[0].GetProperty("path").GetString());
        Assert.Equal(@"Q:\Users\<user-1>", entries[1].GetProperty("path").GetString());
        Assert.Equal(@"Q:\Users", entries[1].GetProperty("includedIn").GetString());
        Assert.Equal(@"Q:\Users\<user-1>\f119", entries[2].GetProperty("path").GetString());
        Assert.Equal(@"Q:\Users\<user-1>", entries[2].GetProperty("includedIn").GetString());
        Assert.Equal(("1 KiB", "121 KiB", "+120 KiB", "grown"), (entries[2].GetProperty("before").GetString(), entries[2].GetProperty("after").GetString(),
            entries[2].GetProperty("change").GetString(), entries[2].GetProperty("status").GetString()));
        Assert.Equal(@"Q:\Users\<user-1>\f022", entries[^1].GetProperty("path").GetString());
        Assert.Equal("+7.1 MiB", json.RootElement.GetProperty("change").GetProperty("measuredSize").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("warnings").GetArrayLength());
        Assert.Equal("all", json.RootElement.GetProperty("earlierScan").GetProperty("recordedFolders").GetString());
        Assert.Contains("alice", ComparisonPayloadBuilder.Build(comparison, maskProfiles: false).Prompt);
        string response = payload.RestoreProfiles(@"Growth in Q:\Users\<user-1>\f119.");
        Assert.Equal(@"Growth in Q:\Users\alice\f119.", response);
        var followUp = AnalysisPayloadBuilder.FollowUp(payload, response, @"Why did Q:\Users\alice grow?");
        Assert.DoesNotContain("alice", followUp.Prompt);
        Assert.Equal(payload.SnapshotJson, followUp.SnapshotJson);
        Assert.Equal("alice", followUp.RestoreProfiles("<user-1>"));
    }

    private static (FolderChangeKind, long, long) Describe(FolderChange change) => (change.Kind, change.Before ?? -1, change.After);

    private static FolderEntry Folder(ScanSnapshot snapshot, string relative) =>
        snapshot.Folders.Single(f => f.Path == Path.Combine(snapshot.Scope, relative));

    /// <summary>Builds a scan result from relative folder paths and the bytes of files directly inside them.</summary>
    /// <param name="unreadable">Folders whose own listing failed, as when Standard enumeration is denied access.</param>
    private static ScanSnapshot Tree(string scope, (string Path, long Direct)[] folders, string method = Standard, long errors = 0,
        string[]? incomplete = null, VolumeInfo? volume = null, DateTimeOffset? captured = null, string[]? unreadable = null)
    {
        var root = new FolderEntry(scope, null);
        var all = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase) { [""] = root };
        FolderEntry Get(string relative)
        {
            if (all.TryGetValue(relative, out var existing)) return existing;
            var parent = Get(Path.GetDirectoryName(relative) ?? "");
            return all[relative] = new FolderEntry(Path.Combine(parent.Path, Path.GetFileName(relative)), parent);
        }
        foreach (var (path, direct) in folders)
        {
            var folder = Get(path);
            folder.DirectBytes = direct;
            folder.DirectFileCount = direct > 0 ? 1 : 0;
        }
        foreach (var path in incomplete ?? []) Get(path).Incomplete = true;
        foreach (var path in unreadable ?? []) Get(path).Incomplete = Get(path).ListingIncomplete = true;
        foreach (var folder in all.Values.OrderByDescending(f => f.Depth))
        {
            folder.RecursiveBytes += folder.DirectBytes;
            folder.FileCount += folder.DirectFileCount;
            if (folder.Parent is { } parent)
            {
                parent.RecursiveBytes += folder.RecursiveBytes;
                parent.FileCount += folder.FileCount;
                parent.Incomplete |= folder.Incomplete;
            }
        }
        return new(volume ?? Drive, scope, method, captured ?? DateTimeOffset.Now, TimeSpan.FromSeconds(1), all.Values.ToArray(), 0, errors, []);
    }

    private void WriteCompressed(string name, params string[] lines)
    {
        using var writer = new StreamWriter(new GZipStream(File.Create(Path.Combine(HistoryFolder, name)), CompressionLevel.Fastest));
        foreach (var line in lines) writer.Write(line + "\n");
    }
}
