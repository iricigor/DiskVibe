namespace DiskVibe.Core;

/// <summary>Finds the scanned folder that a path in an AI answer refers to. The path is untrusted text: only folders of this scan are returned.</summary>
public static class FolderLookup
{
    /// <summary>Returns the folder below the scan root with exactly this path, or null when the scan has no such folder.</summary>
    /// <param name="root">The scan root. The root itself is never returned.</param>
    /// <param name="children">The scan's folders by parent.</param>
    /// <param name="path">The path as shown to the user, with profile names already restored.</param>
    public static FolderEntry? Find(FolderEntry root, IReadOnlyDictionary<FolderEntry, FolderEntry[]> children, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string start = root.Path.TrimEnd('\\');
        string wanted = path.Trim().Trim('"').Replace('/', '\\');
        if (!wanted.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return null;
        string below = wanted[start.Length..];
        if (!below.StartsWith('\\')) return null;
        below = below[1..];
        if (below.EndsWith('\\')) below = below[..^1];
        if (below.Length == 0) return null;
        var folder = root;
        foreach (string name in below.Split('\\'))
        {
            if (!children.TryGetValue(folder, out var candidates) || Match(candidates, name) is not { } match) return null;
            folder = match;
        }
        return folder;
    }

    /// <summary>Prefers the exact name, because a case-sensitive directory can hold names that differ only by case.</summary>
    private static FolderEntry? Match(FolderEntry[] candidates, string name)
    {
        FolderEntry? found = null;
        bool ambiguous = false;
        foreach (var candidate in candidates)
        {
            if (candidate.Name.Equals(name, StringComparison.Ordinal)) return candidate;
            if (!candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            ambiguous = found is not null;
            found = candidate;
        }
        return ambiguous ? null : found;
    }
}
