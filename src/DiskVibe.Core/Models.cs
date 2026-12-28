namespace DiskVibe.Core;

public sealed record VolumeInfo(string Root, string Label, string FileSystem, long TotalBytes, long FreeBytes)
{
    public const double LowSpacePercent = 15;
    public bool IsLocal { get; init; } = true;
    public bool IsSystem { get; init; }
    public string Kind { get; init; } = "Local disk";
    public DriveMedia Media { get; init; }
    public bool IsDevDrive { get; init; }
    public long UsedBytes => TotalBytes - FreeBytes;
    public double UsedPercent => TotalBytes == 0 ? 0 : 100d * UsedBytes / TotalBytes;
    public double FreePercent => TotalBytes == 0 ? 0 : 100d * FreeBytes / TotalBytes;
    public bool IsLowSpace => TotalBytes > 0 && FreePercent < LowSpacePercent;
    // Floor so a drive flagged as low never displays the threshold value itself.
    public string FreePercentText => $"{Math.Floor(FreePercent):0}% free";
    public string DisplayName => $"{(string.IsNullOrWhiteSpace(Label) ? "Local disk" : Label)} ({Root.TrimEnd('\\')})";
    /// <summary>The drive's free space in plain words. It says nothing about the condition of the disk itself.</summary>
    public string StateText => TotalBytes <= 0 ? "Size unknown" : IsLowSpace ? "Low free space" : "Enough free space";
    public string CapacityText => $"{ByteSize.Format(FreeBytes)} free of {ByteSize.Format(TotalBytes)}";
    public bool SupportsMft => NtfsMftScanner.IsSupportedScope(this, Root);
    public string MediaLabel => Media switch
    {
        DriveMedia.Nvme => "NVMe SSD",
        DriveMedia.Ssd => "SSD",
        DriveMedia.Hdd => "Hard disk",
        DriveMedia.Usb => "USB drive",
        DriveMedia.SdCard => "SD card",
        DriveMedia.Virtual => "Virtual disk",
        DriveMedia.Network => "Network drive",
        DriveMedia.Optical => "Optical drive",
        DriveMedia.Ram => "RAM disk",
        _ => Kind
    };
    /// <summary>
    /// Icon artwork for the storage medium. Undetected storage gets the neutral drive icon rather than HDD or SSD artwork.
    /// The Windows and Dev Drive marks are separate badges, so they never hide the medium.
    /// </summary>
    public string IconKind => Media switch
    {
        DriveMedia.Hdd => "Hdd",
        DriveMedia.Nvme => "Nvme",
        DriveMedia.Ssd or DriveMedia.Ram => "Ssd",
        DriveMedia.Usb => "Usb",
        DriveMedia.SdCard => "Sd",
        DriveMedia.Virtual => "Virtual",
        DriveMedia.Network => "Network",
        DriveMedia.Optical => "Optical",
        _ => "Drive"
    };
    /// <summary>Names what the drive icon shows, for its tooltip.</summary>
    public string IconDescription => (Media == DriveMedia.Unknown ? $"{Kind}, storage type not detected" : MediaLabel)
        + (IsSystem ? ", Windows drive" : "") + (IsDevDrive ? ", Dev Drive" : "");
    public string Details => $"File system: {FileSystem}  •  {MediaLabel}" + (IsDevDrive ? "  •  Dev Drive" : "") + (IsSystem ? "  •  Windows" : "");
}

public sealed class FolderEntry(string path, FolderEntry? parent)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : Path;
    public FolderEntry? Parent { get; } = parent;
    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;
    public long DirectBytes { get; internal set; }
    public long RecursiveBytes { get; internal set; }
    public long DirectFileCount { get; internal set; }
    public long FileCount { get; internal set; }
    public bool Incomplete { get; internal set; }
    /// <summary>
    /// An entry of this folder itself could not be read while listing it, so subfolders or files may be missing from it.
    /// Unlike <see cref="Incomplete"/>, it is not inherited from subfolders.
    /// </summary>
    public bool ListingIncomplete { get; internal set; }
    internal bool GitCandidate { get; set; }
    public GitRepositoryInfo? Git { get; internal set; }

    /// <summary>One directly contained file, at least 32 MiB, and either 256 MiB or 5% of the whole scan.</summary>
    public bool IsSingleHugeFileFolder(long scannedBytes) => scannedBytes > 0 && !Incomplete
        && FileCount == 1 && DirectFileCount == 1 && RecursiveBytes == DirectBytes
        && DirectBytes >= 32L * 1024 * 1024
        && (DirectBytes >= 256L * 1024 * 1024 || DirectBytes >= scannedBytes * 0.05m);
}

public enum GitRemoteStatus { Configured, None, Unchecked }

public sealed record GitRepositoryInfo(GitRemoteStatus RemoteStatus, string? CommonDirectory,
    long? StorageBytes, bool StorageIncomplete, bool SharedStorage, string? Error)
{
    public string Label => RemoteStatus switch
    {
        GitRemoteStatus.Configured => "git",
        GitRemoteStatus.None => "git · local",
        _ => "git · unchecked"
    };
    public string Description => (RemoteStatus switch
    {
        GitRemoteStatus.Configured => "Git repository with a configured remote. This is not proof of backup.",
        GitRemoteStatus.None => "Git repository with no configured remotes. Local history may be irreplaceable.",
        _ => "Git candidate could not be verified."
    }) + (StorageBytes is { } bytes ? $"\nGit storage: {ByteSize.Format(bytes)} (logical lengths{(StorageIncomplete ? ", incomplete" : "")})."
        : "\nGit storage was not measured in this scan.")
        + (SharedStorage ? "\nShared Git storage; do not add it across repositories." : "")
        + (Error is null ? "" : "\n" + Error);
}

public sealed record ScanIssue(string Path, string Reason);
public sealed record ScanProgress(long Folders, long Files, long Bytes, long ReparseSkipped, long Errors, TimeSpan Elapsed)
{
    public string Phase { get; init; } = "Enumerating directories";
}
public sealed record ScanSnapshot(
    VolumeInfo Volume, string Scope, string Method, DateTimeOffset CapturedAt,
    TimeSpan Elapsed, IReadOnlyList<FolderEntry> Folders,
    long ReparseSkipped, long ErrorCount, IReadOnlyList<ScanIssue> Issues)
{
    public FolderEntry Root { get; } = Folders.Single(f => f.Parent is null);
    public long HardLinkAliasesSkipped { get; init; }
    public string Accounting { get; init; } =
        "Logical file lengths; hard links may repeat. Reparse paths are excluded. Not allocated disk usage or a consistent filesystem snapshot.";
}

public static class ByteSize
{
    public static string Format(long bytes) => Format(bytes, null);

    public static string Format(long bytes, IFormatProvider? provider)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return string.Format(provider, "{0:0.#} {1}", value, units[index]);
    }
}
