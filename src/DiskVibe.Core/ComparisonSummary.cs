using System.Globalization;

namespace DiskVibe.Core;

public enum ComparisonOutcome { Grew, Shrank, LittleChanged, Undetermined }

/// <summary>Part of a summary sentence. <paramref name="FolderPath"/> is set when the text names a folder that exists in the current scan.</summary>
public sealed record SummaryPart(string Text, string? FolderPath = null);

/// <summary>
/// Answers "What grew since last time?" in a sentence or two. It names the most specific folders behind the largest changes, never two
/// folders where one is inside the other, and states only what the scans can confirm: never a cause, and never more certainty than the data allows.
/// </summary>
public sealed class ComparisonSummary
{
    /// <summary>Folders named for the leading direction, including the one in the headline.</summary>
    public const int MaxNamed = 3;
    private const long MiB = 1024 * 1024;
    private const long RoundTo = 50 * MiB;
    private readonly ScanComparison _comparison;
    private readonly IFormatProvider _provider;
    private readonly FolderChange _rootFiles;

    private ComparisonSummary(ScanComparison comparison, IFormatProvider provider)
    {
        _comparison = comparison;
        _provider = provider;
        _rootFiles = comparison.RootFilesChange;
        MeaningfulBytes = Threshold(Math.Max(comparison.Baseline.MeasuredBytes, comparison.Current.Root.RecursiveBytes));
        var grown = Pick(growth: true, MaxNamed);
        var shrunk = Pick(growth: false, MaxNamed);
        bool mostlyShrank = shrunk.Count > 0 && (grown.Count == 0
            || (shrunk[0].Significance > grown[0].Significance && comparison.MeasuredChange <= -MeaningfulBytes));
        Outcome = mostlyShrank ? ComparisonOutcome.Shrank
            : grown.Count > 0 ? ComparisonOutcome.Grew
            : comparison.LargestUncertainBytes >= MeaningfulBytes ? ComparisonOutcome.Undetermined
            : ComparisonOutcome.LittleChanged;
        var (leading, opposite) = mostlyShrank ? (shrunk, grown) : (grown, shrunk);
        Named = leading;
        Headline = leading.Count > 0 ? LeadWith(leading[0]) : [new(WithoutLeader())];
        Secondary = leading.Count > 0 ? OtherChanges(leading, opposite) : [new(Reason())];
    }

    public ComparisonOutcome Outcome { get; }
    /// <summary>The smallest confirmed change worth naming: 0.05% of what was measured, but at least 100 MiB.</summary>
    public long MeaningfulBytes { get; }
    /// <summary>The named changes in the leading direction, largest first. None contains another.</summary>
    public IReadOnlyList<FolderChange> Named { get; }
    public IReadOnlyList<SummaryPart> Headline { get; }
    public IReadOnlyList<SummaryPart> Secondary { get; }
    public string HeadlineText => string.Concat(Headline.Select(part => part.Text));
    public string SecondaryText => string.Concat(Secondary.Select(part => part.Text));

    public static ComparisonSummary Create(ScanComparison comparison, IFormatProvider? provider = null) =>
        new(comparison, provider ?? CultureInfo.CurrentCulture);

    /// <summary>Rounded to 50 MiB, because the summary quotes it.</summary>
    internal static long Threshold(long measuredBytes) =>
        Math.Max(100 * MiB, (measuredBytes / 2000 + RoundTo / 2) / RoundTo * RoundTo);

    /// <summary>
    /// Takes the largest changes in turn, but names the folder inside each that explains most of it, as long as nothing else changed more
    /// than that folder did. Anything inside or around a folder already named is skipped, because their changes overlap.
    /// </summary>
    private List<FolderChange> Pick(bool growth, int count)
    {
        var candidates = _comparison.LargestChanges.Append(_rootFiles)
            .Where(change => change.Significance >= MeaningfulBytes && change.Delta > 0 == growth)
            .OrderByDescending(change => change.Significance).ToList();
        var picked = new List<FolderChange>();
        while (picked.Count < count && candidates.Count > 0)
        {
            var start = candidates[0];
            var specific = start;
            while (candidates.FirstOrDefault(inner => Contains(specific, inner)) is { } inner
                && inner.Significance * 2 > start.Significance
                && !candidates.Any(rival => rival.Significance > inner.Significance && !Overlap(rival, inner)))
                specific = inner;
            picked.Add(specific);
            candidates.RemoveAll(change => Overlap(change, specific));
        }
        return picked;
    }

    private bool Contains(FolderChange outer, FolderChange inner) => !ReferenceEquals(outer, _rootFiles) && !ReferenceEquals(inner, _rootFiles)
        && AnalysisPayloadBuilder.IsDescendant(outer.Path, inner.Path);

    private bool Overlap(FolderChange a, FolderChange b) => ReferenceEquals(a, b) || Contains(a, b) || Contains(b, a);

    private bool BaselineIsNewer => _comparison.Baseline.CapturedAt > _comparison.Current.CapturedAt;
    private bool ScansAreIncomplete => _comparison.Baseline.IsIncomplete || _comparison.Current.ErrorCount > 0 || _comparison.Current.Root.Incomplete;
    private string DifferentDrive => _comparison.SameVolume ? "" : "This may be a different drive. If not, ";

    private List<SummaryPart> LeadWith(FolderChange change)
    {
        bool grew = change.Delta > 0;
        bool uncertain = change.Incomplete || !_comparison.SameMethod;
        string verb = (BaselineIsNewer, change.Kind) switch
        {
            (true, _) => uncertain ? " may differ the most" : " differs the most",
            (_, FolderChangeKind.Added) => $", a new folder, {(uncertain ? "may be" : "is")} the largest increase",
            (_, FolderChangeKind.Removed) => $", now removed, {(uncertain ? "may be" : "is")} the largest decrease",
            _ when grew => uncertain ? " may have grown the most" : " grew the most",
            _ => uncertain ? " may have shrunk the most" : " shrank the most"
        };
        // An unreadable area may hide a larger change, even when this folder was read completely.
        string limit = !uncertain && ScansAreIncomplete ? " in areas both scans could read" : "";
        return [.. DifferentDrive is { Length: > 0 } prefix ? [new SummaryPart(prefix)] : Array.Empty<SummaryPart>(),
            Name(change), new($"{verb}{limit}: {Amount(change)} {Since()}.")];
    }

    private string WithoutLeader()
    {
        string drive = DifferentDrive;
        if (Outcome == ComparisonOutcome.Undetermined)
            return drive.Length == 0 ? $"Can't tell what changed {Since()}." : $"{drive}the scans still can't tell what changed {Since()}.";
        string verb = _comparison.SameMethod ? "changed much" : "appears to have changed much";
        string limit = ScansAreIncomplete ? " in areas both scans could read" : "";
        // System restore points, for example, use space that no measured folder holds.
        string used = _comparison.SameVolume && Math.Abs(_comparison.UsedChange) >= MeaningfulBytes
            ? $", but used space is {(_comparison.UsedChange > 0 ? "up" : "down")} {Size(Math.Abs(_comparison.UsedChange))}" : "";
        return $"{(drive.Length == 0 ? "No" : drive + "no")} folder {verb} {Since()}{limit}{used}.";
    }

    private string Reason() => Outcome == ComparisonOutcome.Undetermined
        ? "Large folders could not be fully compared. Their rows show an unknown change or a range."
        : $"No folder has a confirmed change of {Size(MeaningfulBytes)} or more.";

    private List<SummaryPart> OtherChanges(List<FolderChange> leading, List<FolderChange> opposite)
    {
        var parts = new List<SummaryPart>();
        bool shrank = Outcome == ComparisonOutcome.Shrank;
        string possible = _comparison.SameMethod ? "" : "possible ";
        // Compared with a newer scan, a larger folder has not grown, so only the signs tell the direction.
        string others = BaselineIsNewer ? $"Other {possible}differences: " : $"Other {possible}{(shrank ? "decreases" : "increases")}: ";
        string reverse = BaselineIsNewer ? $"Largest {possible}difference the other way: " : $"Largest {possible}{(shrank ? "increase" : "decrease")}: ";
        for (int i = 1; i < leading.Count; i++)
        {
            parts.Add(new(i > 1 ? ", " : others));
            AddNamed(leading[i]);
        }
        if (leading.Count > 1) parts.Add(new(opposite.Count > 0 || (shrank && !BaselineIsNewer) ? ". " : "."));
        if (opposite.Count > 0)
        {
            parts.Add(new(reverse));
            AddNamed(opposite[0]);
            parts.Add(new("."));
        }
        else if (shrank && !BaselineIsNewer) parts.Add(new($"No confirmed increase of {Size(MeaningfulBytes)} or more."));
        else if (leading.Count == 1) parts.Add(new($"No other confirmed change of {Size(MeaningfulBytes)} or more."));
        return parts;

        void AddNamed(FolderChange change)
        {
            parts.Add(Name(change));
            string note = change.Kind switch { FolderChangeKind.Added => "new", FolderChangeKind.Removed => "removed", _ => "" };
            if (change.Incomplete) note = note.Length == 0 ? "partial" : note + ", partial";
            parts.Add(new($"{(note.Length == 0 ? "" : $" ({note})")} {Amount(change)}"));
        }
    }

    private SummaryPart Name(FolderChange change) => ReferenceEquals(change, _rootFiles)
        ? new($"Files directly in {change.Path}")
        : new(ShortName(change.Path), change.Kind == FolderChangeKind.Removed ? null : change.Path);

    /// <summary>The change as the scans can confirm it: a lower bound when the earlier size is only known to be below a limit.</summary>
    private string Amount(FolderChange change)
    {
        if (!change.IsApproximate) return SizeChange.Format(change.Delta, _provider);
        string low = SizeChange.Format(change.Significance, _provider), high = SizeChange.Format(change.Delta, _provider);
        return low == high ? $"about {high}" : change.Incomplete ? $"{low} to {high}" : $"at least {low}";
    }

    private string Since()
    {
        var captured = _comparison.Baseline.CapturedAt.LocalDateTime;
        var today = DateTime.Today;
        string when = captured.Date == today ? captured.ToString("t", _provider) + " today"
            : captured.ToString(captured.Year == today.Year ? "M" : "d", _provider);
        return BaselineIsNewer ? $"compared with the newer scan from {when}" : $"since {when}";
    }

    private string Size(long bytes) => ByteSize.Format(bytes, _provider);

    private static readonly HashSet<string> VagueNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "appdata", "backup", "backups", "bin", "blobs", "build", "cache", "caches", "content", "current", "data", "debug", "default",
        "disk", "disks", "dist", "files", "images", "layers", "lib", "local", "locallow", "log", "logs", "main", "node_modules", "obj", "objects",
        "out", "output", "packages", "profile", "profiles", "release", "releases", "roaming", "storage", "store", "target", "temp", "tmp",
        "user data", "versions", "vm", "vms", "wsl"
    };

    /// <summary>The folder's own name, with up to two parents when the name alone says little: "Docker\wsl\main" rather than "main".</summary>
    internal static string ShortName(string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        var names = path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0) return path;
        int first = names.Length - 1;
        while (first > 0 && names.Length - first < 3 && IsVague(names[first])) first--;
        return string.Join('\\', names[first..]);

        static bool IsVague(string name) => VagueNames.Contains(name) || !name.Any(char.IsLetter) || Guid.TryParse(name, out _);
    }
}
