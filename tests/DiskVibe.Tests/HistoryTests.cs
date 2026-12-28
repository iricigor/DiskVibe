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
        Assert.NotNull(comparison.MethodNote);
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
    public void SummaryNamesTheMostSpecificFoldersThatGrewWithoutOverlap()
    {
        var summary = Summarize(
            [("", 5 * GiB), (@"Users\me\AppData\Local\Docker\wsl\main", 10 * GiB), (@"Users\me\Downloads", GiB), (@"Projects\App", GiB), (@"Windows\Temp", 8 * GiB)],
            [("", 6 * GiB), (@"Users\me\AppData\Local\Docker\wsl\main", 22 * GiB), (@"Users\me\Downloads", 4 * GiB), (@"Projects\App", GiB),
             (@"Projects\Big\one", 2 * GiB), (@"Projects\Big\two", 2 * GiB), (@"Windows\Temp", 6 * GiB)]);

        Assert.Equal(ComparisonOutcome.Grew, summary.Outcome);
        // "main" says little on its own, so its parents are part of the name.
        Assert.Equal(@"Docker\wsl\main grew the most: +12 GiB since 12/12/2020.", summary.HeadlineText);
        // Neither half of Big explains most of its growth, so Big is named; Users contains two named folders, so it is not.
        Assert.Equal(@"Other increases: Big (new) +4 GiB, Downloads +3 GiB. Largest decrease: Windows\Temp " + "\u22122 GiB.", summary.SecondaryText);
        Assert.Equal([@"Q:\Users\me\AppData\Local\Docker\wsl\main", @"Q:\Projects\Big", @"Q:\Users\me\Downloads"], summary.Named.Select(c => c.Path));
        Assert.Equal(@"Q:\Users\me\AppData\Local\Docker\wsl\main", Assert.Single(summary.Headline, part => part.FolderPath is not null).FolderPath);
        Assert.Equal([@"Q:\Projects\Big", @"Q:\Users\me\Downloads", @"Q:\Windows\Temp"],
            summary.Secondary.Where(part => part.FolderPath is not null).Select(part => part.FolderPath));
    }

    [Fact]
    public void SummaryNeverClaimsAFolderGrewMostWhenAnotherGrewMore()
    {
        // Docker explains most of Users, but Windows grew more than Docker did.
        var summary = Summarize([(@"Users\Docker", GiB), (@"Users\Videos", GiB), ("Windows", GiB)],
            [(@"Users\Docker", 7 * GiB), (@"Users\Videos", 5 * GiB), ("Windows", 10 * GiB)]);
        Assert.Equal("Users grew the most: +10 GiB since 12/12/2020.", summary.HeadlineText);
        Assert.Equal("Other increases: Windows +9 GiB.", summary.SecondaryText);
    }

    [Fact]
    public void SummaryIncludesNewFoldersAndFilesDirectlyInTheRoot()
    {
        var added = Summarize([("Games", GiB)], [("Games", GiB), ("Recordings", 3 * GiB)]);
        Assert.Equal("Recordings, a new folder, is the largest increase: +3 GiB since 12/12/2020.", added.HeadlineText);
        Assert.Equal("No other confirmed change of 100 MiB or more.", added.SecondaryText);

        // Page and hibernation files belong to no folder that could be shown in the map.
        var files = Summarize([("", GiB), ("Games", GiB)], [("", 9 * GiB), ("Games", 2 * GiB)]);
        Assert.Equal(@"Files directly in Q:\ grew the most: +8 GiB since 12/12/2020.", files.HeadlineText);
        Assert.All(files.Headline, part => Assert.Null(part.FolderPath));
        Assert.Equal(@"Q:\Games", Assert.Single(files.Secondary, part => part.FolderPath is not null).FolderPath);
    }

    [Fact]
    public void SummaryLeadsWithTheDecreaseWhenTheDriveMostlyShrank()
    {
        var shrank = Summarize([("Games", 40 * GiB), (@"VMs\old", 20 * GiB), ("Docs", GiB)], [("Games", 10 * GiB), ("VMs", 0), ("Docs", 2 * GiB)]);
        Assert.Equal(ComparisonOutcome.Shrank, shrank.Outcome);
        Assert.Equal("Games shrank the most: \u221230 GiB since 12/12/2020.", shrank.HeadlineText);
        Assert.Equal("Other decreases: old (removed) \u221220 GiB. Largest increase: Docs +1 GiB.", shrank.SecondaryText);
        // A removed folder has no place in the current map.
        Assert.Equal([@"Q:\Docs"], shrank.Secondary.Where(part => part.FolderPath is not null).Select(part => part.FolderPath));

        var removed = Summarize([("Games", GiB), (@"VMs\old", 20 * GiB)], [("Games", GiB), ("VMs", 0)]);
        Assert.Equal("old, now removed, is the largest decrease: \u221220 GiB since 12/12/2020.", removed.HeadlineText);
        Assert.Equal("No confirmed increase of 100 MiB or more.", removed.SecondaryText);

        // The user asks what grew, so data that only moved still leads with where it is now.
        var moved = Summarize([(@"Old\movies", 20 * GiB), ("Keep", GiB)], [("Old", 0), (@"New\movies", 20 * GiB), ("Keep", GiB)]);
        Assert.Equal(ComparisonOutcome.Grew, moved.Outcome);
    }

    [Fact]
    public void SummarySaysWhenNothingMeaningfulChanged()
    {
        var quiet = Summarize([("Games", 40 * GiB)], [("Games", 40 * GiB + 99 * MiB)]);
        Assert.Equal(ComparisonOutcome.LittleChanged, quiet.Outcome);
        Assert.Equal(("No folder changed much since 12/12/2020.", "No folder has a confirmed change of 100 MiB or more."), (quiet.HeadlineText, quiet.SecondaryText));
        Assert.Empty(quiet.Named);

        // The limit follows the size of the drive, rounded so it reads well.
        Assert.Equal(500 * MiB, ComparisonSummary.Threshold(1024 * GiB));
        Assert.Equal(ComparisonOutcome.LittleChanged, Summarize([("Games", 1024 * GiB)], [("Games", 1024 * GiB + 499 * MiB)]).Outcome);
        Assert.Equal(ComparisonOutcome.Grew, Summarize([("Games", 1024 * GiB)], [("Games", 1024 * GiB + 500 * MiB)]).Outcome);

        // Restore points and other unmeasured data use space that no folder shows.
        var hidden = Summarize([("Games", GiB)], [("Games", GiB)], before: Large, after: Large with { FreeBytes = Large.FreeBytes - 20 * GiB });
        Assert.Equal("No folder changed much since 12/12/2020, but used space is up 20 GiB.", hidden.HeadlineText);
    }

    [Fact]
    public void SummaryIsNotCertainWhenTheScansAreNot()
    {
        (string, long)[] before = [("Games", GiB), ("Private", GiB)], after = [("Games", 5 * GiB), ("Private", GiB)];
        // Games was read completely, but an unreadable folder may hide a larger change.
        Assert.Equal("Games grew the most in areas both scans could read: +4 GiB since 12/12/2020.",
            Summarize(before, after, errors: 1, incomplete: ["Private"]).HeadlineText);
        Assert.Equal("Games may have grown the most: +4 GiB since 12/12/2020.", Summarize(before, after, errors: 1, incomplete: ["Games"]).HeadlineText);
        Assert.Equal("Games may have grown the most: +4 GiB since 12/12/2020.", Summarize(before, after, method: "NTFS raw MFT").HeadlineText);
        Assert.Equal("This may be a different drive. If not, Games grew the most: +4 GiB since 12/12/2020.",
            Summarize(before, after, after: Drive with { Label = "Other" }).HeadlineText);
        Assert.Equal("This may be a different drive. If not, no folder changed much since 12/12/2020.",
            Summarize(before, before, after: Drive with { Label = "Other" }).HeadlineText);
        Assert.Equal("No folder appears to have changed much since 12/12/2020 in areas both scans could read.",
            Summarize(before, before, errors: 1, incomplete: ["Private"], method: "NTFS raw MFT").HeadlineText);
        // Going back in time is a difference, not growth.
        Assert.Equal("Games differs the most: +4 GiB compared with the newer scan from 12/12/2020.",
            Summarize(before, after, days: -1).HeadlineText);

        // The second line is no more certain than the first.
        (string, long)[] two = [("Games", 5 * GiB), ("Private", 2 * GiB)];
        Assert.Equal("Other possible increases: Private +1 GiB.", Summarize(before, two, method: "NTFS raw MFT").SecondaryText);
        Assert.Equal("Other differences: Private +1 GiB.", Summarize(before, two, days: -1).SecondaryText);
        Assert.Equal("Largest difference the other way: Private (removed) \u22121 GiB.", Summarize(before, [("Games", 5 * GiB)], days: -1).SecondaryText);
    }

    [Fact]
    public void SummaryNeverPresentsAnUpperBoundOrAnUnknownChangeAsGrowth()
    {
        // The saved scan kept two folders, so New held at most 1 GiB then.
        (string, long)[] before = [("Big", 10 * GiB), ("Mid", 2 * GiB), ("Small", GiB)];
        var bounded = Summarize(before, [("Big", 10 * GiB), ("Mid", 2 * GiB), ("Small", 6 * GiB)], maxFolders: 3);
        Assert.Equal("Small grew the most: at least +5 GiB since 12/12/2020.", bounded.HeadlineText);
        var undecided = Summarize(before, [("Big", 10 * GiB), ("Mid", 2 * GiB), ("Small", GiB)], maxFolders: 3);
        Assert.Equal((ComparisonOutcome.Undetermined, "Can't tell what changed since 12/12/2020."), (undecided.Outcome, undecided.HeadlineText));

        // Foo could not be listed before, so Big may or may not have been there.
        var store = new ScanHistoryStore(HistoryFolder);
        var unlisted = store.Load(store.Save(Tree(@"Q:\", [("Foo", 5 * GiB), ("Kept", GiB)], errors: 1, unreadable: ["Foo"], captured: Captured))!);
        var unknown = ComparisonSummary.Create(ScanComparison.Create(
            Tree(@"Q:\", [(@"Foo\Big", 5 * GiB), ("Kept", GiB)], captured: Captured.AddDays(7)), unlisted), CultureInfo.InvariantCulture);
        Assert.Equal(ComparisonOutcome.Undetermined, unknown.Outcome);
        Assert.Equal("Large folders could not be fully compared. Their rows show an unknown change or a range.", unknown.SecondaryText);
    }

    [Theory]
    [InlineData(@"C:\Users\me\Downloads", "Downloads")]
    [InlineData(@"C:\Users\me\AppData\Local\Temp", @"AppData\Local\Temp")]
    [InlineData(@"C:\Temp", "Temp")]
    [InlineData(@"C:\App\1.2.3", @"App\1.2.3")]
    [InlineData(@"C:\", @"C:\")]
    public void SummaryNamesFoldersByTheirShortestMeaningfulPath(string path, string expected) =>
        Assert.Equal(expected, ComparisonSummary.ShortName(path));

    [Fact]
    public void SummaryDatesAScanFromTodayByItsTime()
    {
        var store = new ScanHistoryStore(HistoryFolder);
        var saved = store.Load(store.Save(Tree(@"Q:\", [("A", 1)], captured: DateTime.Today))!);
        var summary = ComparisonSummary.Create(ScanComparison.Create(Tree(@"Q:\", [("A", 1)], captured: DateTime.Today.AddHours(1)), saved), CultureInfo.InvariantCulture);
        Assert.Equal("No folder changed much since 00:00 today.", summary.HeadlineText);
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

    [Fact]
    public void ComparisonCarriesCurrentCleanupAdviceButDoesNotGuessForMissingFolders()
    {
        var before = Tree(@"Q:\", [(@"Users\alice\Downloads", 100), (@"Users\alice\OneDrive", 200)]);
        var after = Tree(@"Q:\", [(@"Users\alice\Downloads", 500)]);
        var store = new ScanHistoryStore(HistoryFolder);
        var comparison = ScanComparison.Create(after, store.Load(store.Save(before)!));
        var payload = ComparisonPayloadBuilder.Build(comparison, true);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        var entries = json.RootElement.GetProperty("folders").EnumerateArray().ToArray();
        var downloads = entries.Single(f => f.GetProperty("path").GetString()!.EndsWith(@"\Downloads"));
        Assert.Equal("Downloads", downloads.GetProperty("cleanup").GetProperty("category").GetString());
        Assert.Contains("backups", downloads.GetProperty("cleanup").GetProperty("checkFirst").GetString());
        var removed = entries.Single(f => f.GetProperty("path").GetString()!.EndsWith(@"\OneDrive"));
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("cleanup").ValueKind);
        Assert.DoesNotContain("alice", payload.Prompt);
    }

    [Fact]
    public void ComparisonPromptAsksForATakeawayThenStepsThenFollowUps()
    {
        string prompt = ComparisonPayloadBuilder.Instructions;
        int[] order = [prompt.IndexOf("1. The takeaway", StringComparison.Ordinal), prompt.IndexOf("\"## Next steps\"", StringComparison.Ordinal),
            prompt.IndexOf("\"## Follow-up questions\": exactly 3", StringComparison.Ordinal)];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.Contains(AnalysisPayloadBuilder.TakeawayRule, prompt);
        Assert.Contains(AnalysisPayloadBuilder.StepFormat, prompt);
        Assert.Contains(AnalysisPayloadBuilder.UncertaintyRule, prompt);
        Assert.Contains("never why", prompt);
        Assert.Contains("never add a folder's change to the change of the folder it is includedIn", prompt);
        Assert.Contains("never state its upper end as the growth", prompt);
        Assert.DoesNotContain("Biggest changes", prompt);
        Assert.DoesNotContain("Worth investigating", prompt);
    }

    private const long MiB = 1L << 20, GiB = 1L << 30;
    private static readonly VolumeInfo Large = new(@"Q:\", "Data", "NTFS", 2_000 * GiB, 500 * GiB);
    private static readonly DateTimeOffset Captured = new(new DateTime(2020, 12, 12, 12, 0, 0));

    /// <summary>Saves a scan from 12 December 2020 and summarizes how a later one differs. Sizes are the bytes directly in each folder.</summary>
    private ComparisonSummary Summarize((string, long)[] folders, (string, long)[] now, long errors = 0, string[]? incomplete = null,
        string method = Standard, VolumeInfo? before = null, VolumeInfo? after = null, int days = 7, int? maxFolders = null)
    {
        var store = maxFolders is { } limit ? new ScanHistoryStore(HistoryFolder, maxFolders: limit) : new ScanHistoryStore(HistoryFolder);
        var saved = store.Load(store.Save(Tree(@"Q:\", folders, volume: before, captured: Captured))!);
        var current = Tree(@"Q:\", now, method, errors, incomplete, after, Captured.AddDays(days));
        return ComparisonSummary.Create(ScanComparison.Create(current, saved), CultureInfo.InvariantCulture);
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
