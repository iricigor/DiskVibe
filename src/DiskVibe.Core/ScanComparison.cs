using System.Globalization;

namespace DiskVibe.Core;

public enum FolderChangeKind { Unchanged, Grown, Shrunk, Added, Removed, NotRecordedBefore, NotFound }

/// <summary>How one folder's recursive size changed between a saved scan and the current scan.</summary>
public sealed record FolderChange(string Path, FolderChangeKind Kind, long? Before, long After)
{
    /// <summary>
    /// For <see cref="FolderChangeKind.NotRecordedBefore"/>: the earlier size was at most this. Null when not even that is known,
    /// because the saved scan could not fully list the folder that held it.
    /// </summary>
    public long? BeforeBound { get; init; }
    /// <summary>Part of this folder, or of the folder that decides how it is classified, could not be read in one of the scans.</summary>
    public bool Incomplete { get; init; }
    /// <summary>
    /// Change in recursive size. For a folder not recorded before, the earlier size counts as zero, so this is an upper bound;
    /// a folder that was not found because its current parent could not be fully listed counts as unchanged.
    /// </summary>
    public long Delta => Kind == FolderChangeKind.NotFound ? 0 : After - (Before ?? 0);
    /// <summary>The size of the change the data guarantees; used to rank changes. Unknown changes rank zero.</summary>
    public long Significance => Kind switch
    {
        FolderChangeKind.NotFound => 0,
        FolderChangeKind.NotRecordedBefore => BeforeBound is { } bound ? Math.Max(0, After - bound) : 0,
        _ => Math.Abs(Delta)
    };
    /// <summary>The earlier size is only known to be between zero and <see cref="BeforeBound"/>.</summary>
    public bool IsApproximate => Kind == FolderChangeKind.NotRecordedBefore && BeforeBound > 0;
    /// <summary>The scans cannot tell how this folder changed, because a folder that lists it could not be fully read.</summary>
    public bool IsUnknown => Kind == FolderChangeKind.NotFound || (Kind == FolderChangeKind.NotRecordedBefore && BeforeBound is null);
    /// <summary>How large an approximate or unknown change could be; zero when the change is confirmed.</summary>
    public long UncertainBytes => IsUnknown || IsApproximate ? Math.Max(After, Before ?? 0) : 0;

    public string BeforeText(IFormatProvider? provider = null) => Kind switch
    {
        FolderChangeKind.Added => "none",
        FolderChangeKind.NotRecordedBefore when BeforeBound is null => "unknown",
        FolderChangeKind.NotRecordedBefore when BeforeBound > 0 => "≤ " + ByteSize.Format(BeforeBound.Value, provider),
        _ => ByteSize.Format(Before ?? 0, provider)
    };

    public string AfterText(IFormatProvider? provider = null) => Kind switch
    {
        FolderChangeKind.Removed => "none",
        FolderChangeKind.NotFound => "unknown",
        _ => ByteSize.Format(After, provider)
    };

    public string ChangeText(IFormatProvider? provider = null)
    {
        if (Kind == FolderChangeKind.Unchanged) return "no change";
        if (IsUnknown) return "unknown";
        if (!IsApproximate) return SizeChange.Format(Delta, provider);
        string low = SizeChange.Format(After - BeforeBound!.Value, provider), high = SizeChange.Format(After, provider);
        return low == high ? "≈ " + high : $"{low} to {high}";
    }

    public string StatusText => Kind switch
    {
        FolderChangeKind.Grown => "grown",
        FolderChangeKind.Shrunk => "shrunk",
        FolderChangeKind.Added => "new",
        FolderChangeKind.Removed => "removed",
        FolderChangeKind.NotRecordedBefore when BeforeBound is null => "earlier size unknown",
        FolderChangeKind.NotRecordedBefore => "not recorded before",
        FolderChangeKind.NotFound => "not found, folder not fully readable",
        _ => "unchanged"
    };
}

public static class SizeChange
{
    /// <summary>A signed size change such as "+1.2 GiB" or "−300 MiB" (with a true minus sign).</summary>
    public static string Format(long delta, IFormatProvider? provider = null) => delta switch
    {
        > 0 => "+" + ByteSize.Format(delta, provider),
        < 0 => "\u2212" + ByteSize.Format(delta == long.MinValue ? long.MaxValue : -delta, provider),
        _ => ByteSize.Format(0, provider)
    };

    public static string FormatCount(long delta, IFormatProvider? provider = null) => delta switch
    {
        > 0 => "+" + delta.ToString("N0", provider),
        < 0 => "\u2212" + (delta == long.MinValue ? long.MaxValue : -delta).ToString("N0", provider),
        _ => "0"
    };
}

/// <summary>
/// Compares the current scan, whose whole folder tree is in memory, with a saved scan of the same scope. Current sizes are exact.
/// Earlier sizes are exact for recorded folders, known to be absent when the nearest recorded ancestor kept all of its subfolders,
/// otherwise at most the saved scan's recording threshold, and unknown when the saved scan could not fully list that ancestor.
/// A recorded folder the current scan did not find counts as removed only when its nearest current ancestor was fully listed.
/// </summary>
public sealed class ScanComparison
{
    public const int DefaultLargestChanges = 100;
    public const int NewFolderCandidateLimit = 100;
    private readonly SavedScan _baseline;
    private readonly Dictionary<FolderEntry, int> _matched = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FolderEntry, int> _anchors = new(ReferenceEqualityComparer.Instance);
    private readonly FolderEntry?[] _currentOf;
    private readonly List<int>?[] _childrenOf;
    private readonly int[] _nearestCurrent;

    private ScanComparison(ScanSnapshot current, SavedScan baseline)
    {
        Current = current;
        _baseline = baseline;
        _currentOf = new FolderEntry?[baseline.Folders.Count];
        _childrenOf = new List<int>?[baseline.Folders.Count];
        _nearestCurrent = new int[baseline.Folders.Count];
        for (int i = 1; i < baseline.Folders.Count; i++) (_childrenOf[baseline.Folders[i].Parent] ??= []).Add(i);
        Warnings = FindWarnings();
        var info = baseline.Info;
        if (!info.AllFoldersRecorded)
            RecordingNote = string.Create(CultureInfo.InvariantCulture,
                $"The saved scan kept its {info.RecordedFolders:N0} largest of {info.FolderCount:N0} folders, down to {ByteSize.Format(info.RecordedThreshold, CultureInfo.InvariantCulture)}. Smaller folders show their earlier size as an upper bound (≤).");
    }

    public ScanSnapshot Current { get; }
    public SavedScanInfo Baseline => _baseline.Info;
    public long MeasuredChange => Current.Root.RecursiveBytes - Baseline.MeasuredBytes;
    public long FileCountChange => Current.Root.FileCount - Baseline.FileCount;
    public long UsedChange => Current.Volume.UsedBytes - Baseline.UsedBytes;
    public bool SameMethod => string.Equals(Current.Method, Baseline.Method, StringComparison.Ordinal);
    /// <summary>False when the drive's root, label, file system or capacity differ: possibly another disk at the same drive letter.</summary>
    public bool SameVolume => string.Equals(Current.Volume.Root, Baseline.VolumeRoot, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Current.Volume.Label, Baseline.VolumeLabel, StringComparison.Ordinal)
        && string.Equals(Current.Volume.FileSystem, Baseline.FileSystem, StringComparison.OrdinalIgnoreCase)
        && Current.Volume.TotalBytes == Baseline.TotalBytes;
    /// <summary>Reasons the changes may be misleading: incomparable accounting or volumes, or incomplete scans.</summary>
    public IReadOnlyList<string> Warnings { get; }
    /// <summary>Explains bounded earlier sizes when the saved scan kept only its largest folders.</summary>
    public string? RecordingNote { get; }
    /// <summary>Why the different-method warning applies. It explains that warning; it does not replace it.</summary>
    public string? MethodNote => SameMethod ? null : "The two scan methods treat hard links, protected folders and NTFS metadata differently, so a folder's size can differ even when its files did not change.";
    /// <summary>Explains the bounded search for changes in folders absent from the saved scan.</summary>
    public string? SelectionNote { get; private set; }
    /// <summary>The largest changes among recorded folders and the largest current unrecorded folders, excluding the root.</summary>
    public IReadOnlyList<FolderChange> LargestChanges { get; private set; } = [];
    /// <summary>
    /// The most any folder may have changed without the scans being able to confirm it: the size of a folder whose change is
    /// unknown, or the upper bound of an approximate change. Zero when every checked change is exact.
    /// </summary>
    public long LargestUncertainBytes { get; private set; }
    /// <summary>
    /// The change in files directly inside the scanned root, such as page and hibernation files. No folder row holds them, so
    /// <see cref="LargestChanges"/> does not include them. The path is the root's, but the sizes exclude its folders.
    /// </summary>
    public FolderChange RootFilesChange
    {
        get
        {
            long before = _baseline.Folders[0].DirectBytes, after = Current.Root.DirectBytes;
            var kind = after > before ? FolderChangeKind.Grown : after < before ? FolderChangeKind.Shrunk : FolderChangeKind.Unchanged;
            return new(Current.Root.Path, kind, before, after)
            {
                Incomplete = Current.Root.ListingIncomplete || _baseline.Folders[0].ListingIncomplete
            };
        }
    }

    /// <exception cref="ArgumentException">The saved scan covers another scope.</exception>
    public static ScanComparison Create(ScanSnapshot current, SavedScan baseline, int largestChanges = DefaultLargestChanges,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ScanHistoryStore.SameScope(current.Scope, baseline.Info.Scope))
            throw new ArgumentException("The saved scan covers a different drive or folder than this scan.", nameof(baseline));
        var comparison = new ScanComparison(current, baseline);
        var byPath = new Dictionary<string, int>(baseline.Folders.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < baseline.Folders.Count; i++) byPath.TryAdd(baseline.Folders[i].Path, i);
        comparison.Match(current.Root, 0);
        var order = Comparer<FolderEntry>.Create((a, b) => a.RecursiveBytes != b.RecursiveBytes
            ? a.RecursiveBytes.CompareTo(b.RecursiveBytes) : StringComparer.OrdinalIgnoreCase.Compare(b.Path, a.Path));
        var candidates = new PriorityQueue<FolderEntry, FolderEntry>(order);
        int unrecorded = 0;
        int visited = 0;
        foreach (var folder in current.Folders)
        {
            if ((++visited & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (folder.Parent is not null && byPath.TryGetValue(MatchKey(folder.Path), out int index) && comparison._currentOf[index] is null)
                comparison.Match(folder, index);
            else if (largestChanges > 0 && folder.Parent is not null && folder.RecursiveBytes > 0)
            {
                unrecorded++;
                if (candidates.Count < NewFolderCandidateLimit) candidates.Enqueue(folder, folder);
                else if (order.Compare(folder, candidates.Peek()) > 0) candidates.EnqueueDequeue(folder, folder);
            }
        }
        // Saved parents precede their children; resolve missing subtrees once instead of walking each ancestor chain.
        for (int i = 1; i < baseline.Folders.Count; i++)
        {
            if ((i & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
            comparison._nearestCurrent[i] = comparison._currentOf[i] is not null ? i
                : comparison._nearestCurrent[baseline.Folders[i].Parent];
        }
        if (unrecorded > NewFolderCandidateLimit)
            comparison.SelectionNote = $"Quick comparison checks all saved folders and the {NewFolderCandidateLimit} largest current folders not recorded before. Smaller unrecorded folders are omitted from the biggest-changes summary; browse them to see their individual changes.";
        comparison.LargestChanges = comparison.FindLargest(largestChanges,
            candidates.UnorderedItems.Select(item => item.Element), cancellationToken);
        return comparison;
    }

    public FolderChange ChangeOf(FolderEntry folder)
    {
        if (_matched.TryGetValue(folder, out int index))
        {
            var before = _baseline.Folders[index];
            long delta = folder.RecursiveBytes - before.RecursiveBytes;
            var kind = delta > 0 ? FolderChangeKind.Grown : delta < 0 ? FolderChangeKind.Shrunk : FolderChangeKind.Unchanged;
            return new(folder.Path, kind, before.RecursiveBytes, folder.RecursiveBytes) { Incomplete = folder.Incomplete || before.Incomplete };
        }
        if (folder.Parent is { } parent && FindAnchor(parent) is int anchor)
        {
            var recorded = _baseline.Folders[anchor];
            // The saved scan could not fully list the nearest recorded ancestor, so it cannot tell whether this folder existed.
            if (recorded.ListingIncomplete)
                return new(folder.Path, FolderChangeKind.NotRecordedBefore, null, folder.RecursiveBytes) { Incomplete = true };
            // The ancestor kept every subfolder, so neither this folder nor its unrecorded parents existed then.
            if (recorded.UnrecordedFolders == 0)
                return new(folder.Path, FolderChangeKind.Added, null, folder.RecursiveBytes) { Incomplete = folder.Incomplete };
            return new(folder.Path, FolderChangeKind.NotRecordedBefore, null, folder.RecursiveBytes)
            {
                BeforeBound = Math.Min(Baseline.RecordedThreshold, recorded.UnrecordedBytes),
                // A partly unreadable unrecorded subfolder may have held more than was counted.
                Incomplete = folder.Incomplete || recorded.UnrecordedIncomplete
            };
        }
        // Unreachable for comparisons made by Create, which always match the roots.
        return new(folder.Path, FolderChangeKind.NotRecordedBefore, null, folder.RecursiveBytes) { Incomplete = true };
    }

    private int? FindAnchor(FolderEntry folder)
    {
        var ancestor = folder;
        int anchor;
        while (!_matched.TryGetValue(ancestor, out anchor) && !_anchors.TryGetValue(ancestor, out anchor))
        {
            if (ancestor.Parent is not { } parent) return null;
            ancestor = parent;
        }
        // Cache unrecorded ancestors once, rather than walking the same deep chain for every descendant.
        for (var current = folder; !ReferenceEquals(current, ancestor); current = current.Parent!)
            _anchors.TryAdd(current, anchor);
        return anchor;
    }

    /// <summary>Change in bytes of files directly inside the folder, or null when the folder was not recorded before.</summary>
    public long? DirectChange(FolderEntry folder) =>
        _matched.TryGetValue(folder, out int index) ? folder.DirectBytes - _baseline.Folders[index].DirectBytes : null;

    /// <summary>Recorded subfolders of the folder that the current scan did not find, largest first.</summary>
    public IReadOnlyList<FolderChange> MissingChildren(FolderEntry folder)
    {
        if (!_matched.TryGetValue(folder, out int index) || _childrenOf[index] is not { } children) return [];
        return children.Where(child => _currentOf[child] is null).Select(Missing)
            .OrderByDescending(change => change.Before).ThenBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void Match(FolderEntry folder, int index)
    {
        _currentOf[index] = folder;
        _matched.Add(folder, index);
    }

    /// <summary>A recorded folder the current scan did not find: removed, unless the folder that would list it could not be fully read now.</summary>
    private FolderChange Missing(int index)
    {
        var folder = _baseline.Folders[index];
        int shared = _nearestCurrent[folder.Parent];
        bool unreadable = _currentOf[shared]!.ListingIncomplete;
        return new(folder.Path, unreadable ? FolderChangeKind.NotFound : FolderChangeKind.Removed, folder.RecursiveBytes, 0)
        {
            Incomplete = folder.Incomplete || unreadable
        };
    }

    private List<FolderChange> FindLargest(int count, IEnumerable<FolderEntry> candidates, CancellationToken ct)
    {
        if (count <= 0) return [];
        // Ties prefer shorter-sorting paths, so the selection is deterministic.
        var order = Comparer<FolderChange>.Create((a, b) => a.Significance != b.Significance
            ? a.Significance.CompareTo(b.Significance) : StringComparer.OrdinalIgnoreCase.Compare(b.Path, a.Path));
        var smallestFirst = new PriorityQueue<FolderChange, FolderChange>(order);
        void Offer(FolderChange change)
        {
            LargestUncertainBytes = Math.Max(LargestUncertainBytes, change.UncertainBytes);
            if (change.Significance <= 0) return;
            if (smallestFirst.Count < count) smallestFirst.Enqueue(change, change);
            else if (order.Compare(change, smallestFirst.Peek()) > 0) smallestFirst.EnqueueDequeue(change, change);
        }
        for (int i = 1; i < _baseline.Folders.Count; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            Offer(_currentOf[i] is { } folder ? ChangeOf(folder) : Missing(i));
        }
        foreach (var folder in candidates)
        {
            ct.ThrowIfCancellationRequested();
            Offer(ChangeOf(folder));
        }
        var largest = new List<FolderChange>(smallestFirst.Count);
        while (smallestFirst.Count > 0) largest.Add(smallestFirst.Dequeue());
        largest.Reverse();
        return largest;
    }

    private List<string> FindWarnings()
    {
        var warnings = new List<string>();
        var baseline = Baseline;
        if (!SameVolume)
            warnings.Add($"The drive's label, file system or capacity changed since the saved scan. If another disk now uses {Current.Volume.Root.TrimEnd('\\')}, these changes are not meaningful.");
        if (!SameMethod)
            warnings.Add($"The scans counted space differently ({baseline.Method} before, {Current.Method} now), so some changes may not be real.");
        if (baseline.IsIncomplete)
            warnings.Add($"The saved scan was incomplete ({Unreadable(baseline.ErrorCount)}). Changes in folders marked partial may come from unreadable areas.");
        if (Current.ErrorCount > 0 || Current.Root.Incomplete)
            warnings.Add($"This scan is incomplete ({Unreadable(Current.ErrorCount)}). Changes in folders marked partial may come from unreadable areas.");
        if (baseline.CapturedAt > Current.CapturedAt)
            warnings.Add("The saved scan is newer than this scan. Changes are shown from the saved scan to this one.");
        return warnings;
    }

    private static string Unreadable(long errors) => errors switch
    {
        <= 0 => "some areas could not be read",
        1 => "1 unreadable area or record",
        _ => string.Create(CultureInfo.InvariantCulture, $"{errors:N0} unreadable areas or records")
    };

    /// <summary>History files store unpaired UTF-16 surrogates (possible in NTFS names) as U+FFFD, so current paths are matched the same way.</summary>
    private static string MatchKey(string path)
    {
        if (path.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') < 0) return path;
        var chars = path.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1])) i++;
            else if (char.IsSurrogate(chars[i])) chars[i] = '\uFFFD';
        }
        return new string(chars);
    }
}
