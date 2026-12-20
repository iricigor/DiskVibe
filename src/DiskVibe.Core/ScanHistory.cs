using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DiskVibe.Core;

/// <summary>A saved scan's summary. It is the first line of the scan's history file, so history can be listed without reading folders.</summary>
public sealed record SavedScanInfo
{
    public string Id { get; init; } = "";
    public DateTimeOffset CapturedAt { get; init; }
    public string Scope { get; init; } = "";
    public string VolumeRoot { get; init; } = "";
    public string VolumeLabel { get; init; } = "";
    public string FileSystem { get; init; } = "";
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public string Method { get; init; } = "";
    public string Accounting { get; init; } = "";
    public TimeSpan Elapsed { get; init; }
    public long MeasuredBytes { get; init; }
    public long FileCount { get; init; }
    public long FolderCount { get; init; }
    public long ReparseSkipped { get; init; }
    public long ErrorCount { get; init; }
    public long HardLinkAliasesSkipped { get; init; }
    public bool RootIncomplete { get; init; }
    public int RecordedFolders { get; init; }
    /// <summary>When only the largest folders were kept, the smallest recorded size. Unrecorded folders were at most this size.</summary>
    public long RecordedThreshold { get; init; }

    /// <summary>Size of the history file on disk. Not stored in the file.</summary>
    [JsonIgnore] public long FileBytes { get; init; }
    [JsonIgnore] public long UsedBytes => TotalBytes - FreeBytes;
    [JsonIgnore] public bool IsIncomplete => ErrorCount > 0 || RootIncomplete;
    [JsonIgnore] public bool AllFoldersRecorded => RecordedFolders >= FolderCount;
}

/// <summary>One recorded folder. <see cref="Parent"/> is the index of an earlier entry; the root is entry 0, with parent -1.</summary>
public sealed record SavedFolder(string Path, int Parent, long RecursiveBytes, long DirectBytes, long FileCount, bool Incomplete = false)
{
    /// <summary>An entry of this folder itself could not be read, so subfolders may be missing from the saved scan.</summary>
    public bool ListingIncomplete { get; init; }
    /// <summary>Total recursive size of the immediate subfolders that were too small to be recorded.</summary>
    public long UnrecordedBytes { get; init; }
    /// <summary>Number of immediate subfolders that were too small to be recorded.</summary>
    public int UnrecordedFolders { get; init; }
    /// <summary>Part of an unrecorded subfolder could not be read, so <see cref="UnrecordedBytes"/> may be too low.</summary>
    public bool UnrecordedIncomplete { get; init; }
}

public sealed class SavedScan
{
    public SavedScan(SavedScanInfo info, IReadOnlyList<SavedFolder> folders)
    {
        if (folders.Count == 0 || folders[0].Parent != -1) throw new InvalidDataException("The saved scan has no root folder.");
        for (int i = 1; i < folders.Count; i++)
            if (folders[i].Parent < 0 || folders[i].Parent >= i) throw new InvalidDataException("The saved scan's folder tree is damaged.");
        Info = info;
        Folders = folders;
    }

    public SavedScanInfo Info { get; }
    /// <summary>Recorded folders, parents before children. Entry 0 is the scan root.</summary>
    public IReadOnlyList<SavedFolder> Folders { get; }
}

/// <summary>
/// Keeps completed scans on this PC: one gzip-compressed JSON Lines file per scan with a summary line followed by the largest
/// folders. Nothing is uploaded, and no file names or contents are stored.
/// </summary>
public sealed partial class ScanHistoryStore
{
    public const int DefaultMaxFolders = 20_000;
    public const int DefaultMaxScansPerScope = 25;
    private const string FormatName = "DiskVibe scan history", Extension = ".json.gz", SettingsFileName = "settings.json";
    private const int FormatVersion = 1, MaxLineLength = 70_000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        // Paths stay readable in the decompressed file; it is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly object _gate = new();
    private bool? _saveEnabled;

    public ScanHistoryStore(string location, int maxFolders = DefaultMaxFolders, int maxScansPerScope = DefaultMaxScansPerScope)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFolders, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxScansPerScope, 1);
        Location = Path.GetFullPath(location);
        MaxFolders = maxFolders;
        MaxScansPerScope = maxScansPerScope;
    }

    public static string DefaultLocation =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskVibe", "History");

    public string Location { get; }
    public int MaxFolders { get; }
    public int MaxScansPerScope { get; }

    /// <summary>Whether completed scans are saved. The choice is kept in this folder's settings file, so it survives restarts.</summary>
    public bool SaveEnabled
    {
        get { lock (_gate) return _saveEnabled ??= ReadSaveEnabled(); }
        set
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Location);
                WriteAtomically(SettingsPath, stream => JsonSerializer.Serialize(stream, new Settings(value), new JsonSerializerOptions(JsonOptions)
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.Never
                }));
                _saveEnabled = value;
            }
        }
    }

    private string SettingsPath => Path.Combine(Location, SettingsFileName);

    /// <summary>Saved scans, newest first. Unreadable or unknown files are skipped.</summary>
    public IReadOnlyList<SavedScanInfo> List()
    {
        lock (_gate) return ListCore();
    }

    /// <summary>Saves a completed scan and removes the oldest scans of the same scope beyond the retention limit.</summary>
    /// <returns>The saved entry, or null when saving is turned off.</returns>
    public SavedScanInfo? Save(ScanSnapshot snapshot)
    {
        if (!SaveEnabled) return null;
        var folders = Record(snapshot, MaxFolders, out long threshold);
        var volume = snapshot.Volume;
        var info = new SavedScanInfo
        {
            Id = $"scan-{snapshot.CapturedAt.UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}",
            CapturedAt = snapshot.CapturedAt, Scope = snapshot.Scope,
            VolumeRoot = volume.Root, VolumeLabel = volume.Label, FileSystem = volume.FileSystem,
            TotalBytes = volume.TotalBytes, FreeBytes = volume.FreeBytes,
            Method = snapshot.Method, Accounting = snapshot.Accounting, Elapsed = snapshot.Elapsed,
            MeasuredBytes = snapshot.Root.RecursiveBytes, FileCount = snapshot.Root.FileCount, FolderCount = snapshot.Folders.Count,
            ReparseSkipped = snapshot.ReparseSkipped, ErrorCount = snapshot.ErrorCount,
            HardLinkAliasesSkipped = snapshot.HardLinkAliasesSkipped, RootIncomplete = snapshot.Root.Incomplete,
            RecordedFolders = folders.Length, RecordedThreshold = threshold
        };
        Directory.CreateDirectory(Location);
        string path = FileFor(info.Id);
        // Compress outside the lock so listing and deleting never wait for it; the finished file appears in one rename.
        string temp = WriteTemporary(path, stream =>
        {
            using var gzip = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true);
            using var writer = new StreamWriter(gzip, new UTF8Encoding(false)) { NewLine = "\n" };
            writer.WriteLine(JsonSerializer.Serialize(new Header(FormatName, FormatVersion, info), JsonOptions));
            foreach (var folder in folders) writer.WriteLine(JsonSerializer.Serialize(folder, JsonOptions));
        });
        try
        {
            lock (_gate)
            {
                // Saving may have been turned off, or history deleted, while the file was being written.
                if (!SaveEnabled || !File.Exists(temp)) return null;
                File.Move(temp, path);
                foreach (var old in ListCore().Where(s => SameScope(s.Scope, info.Scope)).Skip(MaxScansPerScope))
                    TryDelete(FileFor(old.Id));
                return info with { FileBytes = new FileInfo(path).Length };
            }
        }
        finally { TryDelete(temp); }
    }

    /// <summary>Reads a saved scan's folders.</summary>
    /// <exception cref="InvalidDataException">The file is damaged or not a DiskVibe history file.</exception>
    public SavedScan Load(SavedScanInfo scan, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var reader = OpenReader(FileFor(Validate(scan.Id)));
                var info = ReadHeader(reader, scan.Id) ?? throw new InvalidDataException("This is not a DiskVibe scan history file.");
                var folders = new List<SavedFolder>(Math.Min(info.RecordedFolders, 1_000_000));
                while (ReadLine(reader) is { } line)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (line.Length == 0) continue;
                    if (folders.Count >= info.RecordedFolders) throw new InvalidDataException("The saved scan has more folders than its summary lists.");
                    folders.Add(JsonSerializer.Deserialize<SavedFolder>(line, JsonOptions) ?? throw new InvalidDataException("The saved scan contains an empty folder entry."));
                }
                if (folders.Count != info.RecordedFolders) throw new InvalidDataException("The saved scan is incomplete.");
                return new SavedScan(info, folders);
            }
            catch (JsonException ex) { throw new InvalidDataException("The saved scan could not be read.", ex); }
        }
    }

    /// <summary>Deletes one saved scan. Returns false if it was already gone.</summary>
    public bool Delete(SavedScanInfo scan)
    {
        lock (_gate)
        {
            string path = FileFor(Validate(scan.Id));
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>Deletes every saved scan, plus leftovers of interrupted saves. The save setting is kept.</summary>
    /// <returns>The number of saved scans deleted. Scans that could not be deleted remain listed.</returns>
    public int DeleteAll()
    {
        lock (_gate)
        {
            if (!Directory.Exists(Location)) return 0;
            int deleted = 0;
            foreach (var file in Directory.EnumerateFiles(Location).ToArray())
            {
                string name = Path.GetFileName(file);
                bool scan = name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && IdPattern().IsMatch(name[..^Extension.Length]);
                if (scan || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    // A file still being written by a save in progress is in use; it is skipped rather than failing the rest.
                    if (TryDelete(file) && scan) deleted++;
                }
            }
            return deleted;
        }
    }

    /// <summary>
    /// Selects the folders to keep: every folder when the scan has at most <paramref name="maxFolders"/>, otherwise the largest ones.
    /// A parent is never smaller than its child, so the largest folders (ties broken towards shallower paths) include their ancestors.
    /// </summary>
    internal static SavedFolder[] Record(ScanSnapshot snapshot, int maxFolders, out long threshold)
    {
        var all = snapshot.Folders;
        threshold = 0;
        ICollection<FolderEntry> chosen = all.ToArray();
        if (all.Count > maxFolders)
        {
            var largest = all.OrderByDescending(f => f.RecursiveBytes).ThenBy(f => f.Depth)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Take(maxFolders).ToArray();
            threshold = largest[^1].RecursiveBytes;
            var set = new HashSet<FolderEntry>(largest, ReferenceEqualityComparer.Instance);
            // Keep the tree navigable even if a snapshot ever reports a child larger than its parent.
            foreach (var folder in largest)
                for (var parent = folder.Parent; parent is not null && set.Add(parent); parent = parent.Parent) { }
            chosen = set;
        }
        var ordered = chosen.OrderBy(f => f.Depth).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var index = new Dictionary<FolderEntry, int>(ordered.Length, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < ordered.Length; i++) index.Add(ordered[i], i);
        var unrecordedBytes = new long[ordered.Length];
        var unrecordedFolders = new int[ordered.Length];
        var unrecordedIncomplete = new bool[ordered.Length];
        if (ordered.Length < all.Count)
            foreach (var folder in all)
                if (folder.Parent is { } parent && !index.ContainsKey(folder) && index.TryGetValue(parent, out int owner))
                {
                    unrecordedBytes[owner] += folder.RecursiveBytes;
                    unrecordedFolders[owner]++;
                    unrecordedIncomplete[owner] |= folder.Incomplete;
                }
        return ordered.Select((f, i) => new SavedFolder(f.Path, f.Parent is null ? -1 : index[f.Parent], f.RecursiveBytes, f.DirectBytes, f.FileCount, f.Incomplete)
        {
            ListingIncomplete = f.ListingIncomplete,
            UnrecordedBytes = unrecordedBytes[i],
            UnrecordedFolders = unrecordedFolders[i],
            UnrecordedIncomplete = unrecordedIncomplete[i]
        }).ToArray();
    }

    /// <summary>Whether two scan scopes name the same drive or folder, ignoring case and a trailing separator.</summary>
    public static bool SameScope(string left, string right) => string.Equals(
        left.TrimEnd('\\', '/'), right.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private List<SavedScanInfo> ListCore()
    {
        var scans = new List<SavedScanInfo>();
        if (!Directory.Exists(Location)) return scans;
        foreach (var file in Directory.EnumerateFiles(Location, "scan-*" + Extension))
        {
            string name = Path.GetFileName(file);
            if (!name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || !IdPattern().IsMatch(name[..^Extension.Length])) continue;
            try
            {
                using var reader = OpenReader(file);
                if (ReadHeader(reader, name[..^Extension.Length]) is { } info) scans.Add(info with { FileBytes = new FileInfo(file).Length });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        }
        return scans.OrderByDescending(s => s.CapturedAt).ThenByDescending(s => s.Id, StringComparer.Ordinal).ToList();
    }

    private static SavedScanInfo? ReadHeader(StreamReader reader, string id)
    {
        if (ReadLine(reader) is not { } line) return null;
        var header = JsonSerializer.Deserialize<Header>(line, JsonOptions);
        // Newer formats are left alone rather than misread; mismatched ids would make deletion target another file.
        if (header is not { Format: FormatName, Version: FormatVersion, Scan: { } scan } || scan.Id != id || scan.RecordedFolders < 1) return null;
        return scan;
    }

    private static StreamReader OpenReader(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return new StreamReader(new GZipStream(file, CompressionMode.Decompress), new UTF8Encoding(false));
    }

    /// <summary>Reads one line, refusing unreasonably long ones so a damaged file cannot exhaust memory.</summary>
    private static string? ReadLine(StreamReader reader)
    {
        var line = new StringBuilder();
        for (int next = reader.Read(); next >= 0; next = reader.Read())
        {
            if (next == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length >= MaxLineLength) throw new InvalidDataException("A saved scan entry is too long.");
            line.Append((char)next);
        }
        return line.Length == 0 ? null : line.ToString();
    }

    private bool ReadSaveEnabled()
    {
        if (!File.Exists(SettingsPath)) return true;
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath), JsonOptions)?.SaveCompletedScans ?? false; }
        // The file only exists after a choice was made, so an unreadable one must not silently re-enable saving.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private string FileFor(string id) => Path.Combine(Location, id + Extension);

    private static string Validate(string id) =>
        IdPattern().IsMatch(id) ? id : throw new ArgumentException("Invalid saved scan identifier.", nameof(id));

    private static void WriteAtomically(string path, Action<Stream> write)
    {
        string temp = WriteTemporary(path, write);
        try { File.Move(temp, path, overwrite: true); }
        finally { TryDelete(temp); }
    }

    /// <summary>Writes a complete file next to <paramref name="path"/> and returns its name; the caller renames it into place.</summary>
    private static string WriteTemporary(string path, Action<Stream> write)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            write(stream);
            return temp;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex("^scan-[0-9]{8}-[0-9]{6}-[0-9a-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    private sealed record Header(string Format, int Version, SavedScanInfo Scan);
    private sealed record Settings(bool SaveCompletedScans);
}
