namespace DiskVibe.Core;

/// <summary>Explains the scan method and estimates coverage, not time remaining or physical bytes read.</summary>
public static class ScanFeedback
{
    public static string MethodExplanation(VolumeInfo volume, bool fast, bool elevated, bool preferFast)
    {
        if (fast) return "Fast scan: reading NTFS metadata directly.";
        string reason = !volume.IsLocal ? "This is not a local NTFS drive."
            : !volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ? $"This drive uses {volume.FileSystem}, not NTFS."
            : !elevated ? "Fast NTFS scanning needs administrator access."
            : !preferFast ? "Fast NTFS scanning is turned off in Scan options."
            : "The fast NTFS path is not available for this drive.";
        return $"Standard scan (slower): visiting folders individually. {reason}";
    }

    public static double? EstimatedPercent(VolumeInfo volume, ScanProgress progress, bool fast)
        => !fast && progress.Phase == "Enumerating directories" && volume.UsedBytes > 0 && volume.TotalBytes > 0
            && volume.FreeBytes >= 0 && progress.Bytes >= 0
            ? Math.Clamp(100d * progress.Bytes / volume.UsedBytes, 0, 99) : null;

    public const string EstimateExplanation =
        "Approximate coverage: logical file sizes found divided by the drive's used space (capacity minus free space). "
        + "Compression, sparse files, repeated hard links, inaccessible areas and filesystem metadata can make these differ. "
        + "This is not time remaining or bytes physically read; it stays below 100% until the scan finishes.";
}
