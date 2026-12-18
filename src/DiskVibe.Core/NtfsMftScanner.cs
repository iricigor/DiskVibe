using System.Diagnostics;

namespace DiskVibe.Core;

public sealed class NtfsMftScanner
{
    public static bool IsSupportedScope(VolumeInfo volume, string scope) =>
        volume.IsLocal && string.Equals(volume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)
        && volume.Root.Length == 3 && char.IsAsciiLetter(volume.Root[0]) && volume.Root[1..] == @":\"
        && string.Equals(scope, volume.Root, StringComparison.OrdinalIgnoreCase);

    public Task<ScanSnapshot> ScanAsync(VolumeInfo volume, string scope, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsSupportedScope(volume, scope))
            throw new IOException("Fast MFT scanning requires the root of a local NTFS drive. Choose Standard scan for this scope.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("MFT scanning requires Windows.");
        return Task.Run(async () =>
        {
            using var source = new NtfsVolume(volume.Root);
            return await ScanAsync(volume, source, progress, ct).ConfigureAwait(false);
        }, ct);
    }

    internal async Task<ScanSnapshot> ScanAsync(VolumeInfo volume, INtfsVolume source, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        try { return await ScanCoreAsync(volume, source, progress, ct).ConfigureAwait(false); }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("NTFS metadata contained an overflowing size or mapping. Retry or use Standard scan.", ex);
        }
    }

    private static async Task<ScanSnapshot> ScanCoreAsync(VolumeInfo volume, INtfsVolume source, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var geometry = source.Geometry;
        geometry.Validate();
        var stream = await OpenMftAsync(source, ct).ConfigureAwait(false);
        var records = new Dictionary<ulong, NtfsRecord>();
        var extensions = new List<NtfsRecord>();
        var issues = new List<ScanIssue>();
        long errors = 0, reparses = 0, folders = 0, files = 0, bytes = 0, lastReport = -120;
        void Error(string path, string reason)
        {
            errors++;
            if (issues.Count < 200) issues.Add(new(path, reason));
        }
        string phase = "Reading NTFS MFT records";
        void Report(bool force = false)
        {
            if (!force && timer.ElapsedMilliseconds - lastReport < 120) return;
            lastReport = timer.ElapsedMilliseconds;
            progress?.Report(new(folders, files, bytes, reparses, errors, timer.Elapsed) { Phase = phase });
            ct.ThrowIfCancellationRequested();
        }

        byte[] buffer = new byte[4 * 1024 * 1024];
        for (long offset = 0; offset < geometry.MftBytes;)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, geometry.MftBytes - offset);
            await stream.ReadAsync(offset, buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            for (int position = 0; position < count; position += geometry.RecordBytes)
            {
                ct.ThrowIfCancellationRequested();
                long number = (offset + position) / geometry.RecordBytes;
                try
                {
                    var record = NtfsRecord.Parse(buffer.AsSpan(position, geometry.RecordBytes), number, geometry.SectorBytes);
                    if (record is null) continue;
                    if (record.BaseReference != 0) { extensions.Add(record); continue; }
                    records.Add(record.Reference, record);
                    if (record.IsReparse) reparses++;
                    if (record.IsDirectory) folders++; else files++;
                }
                catch (Exception ex) when (ex is InvalidDataException or OverflowException)
                {
                    Error(volume.Root, $"Unreadable MFT record {number}: {ex.Message}");
                }
                Report();
            }
            offset += count;
            Report();
        }
        phase = "Resolving folder paths and unique files";
        Report(true);
        ct.ThrowIfCancellationRequested();

        var dataSizes = new Dictionary<ulong, long>();
        var invalidSizes = new HashSet<ulong>();
        void ReadSize(NtfsRecord record, ulong owner)
        {
            foreach (var attribute in record.Attributes)
            {
                if (attribute.Type != 0x80 || attribute.Name.Length != 0 || attribute.LowestVcn != 0) continue;
                if (!dataSizes.TryAdd(owner, attribute.DataSize))
                {
                    invalidSizes.Add(owner);
                    Error(volume.Root, "Conflicting unnamed data streams were skipped; the volume may have changed during scanning.");
                }
            }
        }
        foreach (var record in records.Values) { ct.ThrowIfCancellationRequested(); ReadSize(record, record.Reference); }
        foreach (var extension in extensions)
        {
            ct.ThrowIfCancellationRequested();
            if (records.TryGetValue(extension.BaseReference, out var owner))
            {
                ReadSize(extension, owner.Reference);
                // NTFS moves $FILE_NAME attributes into extension records when the base record fills up (e.g. many hard links).
                if ((extension.IsReparse && !owner.IsReparse) || extension.Names.Count > 0)
                    records[owner.Reference] = owner with
                    {
                        IsReparse = owner.IsReparse || extension.IsReparse,
                        Names = [.. owner.Names, .. extension.Names]
                    };
            }
            // Stale extension records have no live base identity and cannot contribute any bytes.
        }
        reparses = records.Values.LongCount(r => r.IsReparse);
        var rootRecord = records.Values.SingleOrDefault(r => NtfsRecord.Number(r.Reference) == 5 && r.IsDirectory && !r.IsReparse)
            ?? throw new InvalidDataException("The NTFS root record could not be read. Use Standard scan.");
        var root = new FolderEntry(volume.Root, null);
        var resolved = new Dictionary<ulong, FolderEntry?> { [rootRecord.Reference] = root };
        var excluded = new HashSet<ulong>();
        var directoryRecords = records.Values.Where(r => r.IsDirectory).ToArray();
        foreach (var record in records.Values)
        {
            if (record.IsReparse || (NtfsRecord.Number(record.Reference) < 16 && record.Reference != rootRecord.Reference))
            {
                excluded.Add(record.Reference);
                if (record.IsDirectory) resolved[record.Reference] = null;
            }
        }

        NtfsName? DirectoryName(NtfsRecord record) => record.Names.Where(n => n.Namespace != 2 && n.Name != ".")
            .OrderBy(n => n.Namespace is 1 or 3 ? 0 : 1).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

        FolderEntry? Resolve(ulong reference)
        {
            if (resolved.TryGetValue(reference, out var known)) return known;
            var chain = new List<(NtfsRecord Record, NtfsName Name)>();
            var visiting = new HashSet<ulong>();
            ulong current = reference;
            FolderEntry? parent = null;
            bool intentional = false;
            string? failure = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (resolved.TryGetValue(current, out parent)) { intentional = excluded.Contains(current); break; }
                if (!visiting.Add(current)) { failure = "A cyclic directory-parent chain was skipped."; break; }
                if (!records.TryGetValue(current, out var record) || !record.IsDirectory)
                { failure = "A missing or stale directory-parent reference was skipped."; break; }
                var name = DirectoryName(record);
                if (name is null) { failure = "A directory without a valid long name was skipped."; break; }
                chain.Add((record, name));
                if (chain.Count > 1024) { failure = "A directory chain exceeding the supported depth of 1024 was skipped."; break; }
                current = name.Parent;
            }
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var (record, name) = chain[i];
                if (parent is not null)
                {
                    if (parent.Depth >= 1024)
                    { parent = null; failure = "A directory chain exceeding the supported depth of 1024 was skipped."; }
                    else if (parent.Path.Length + name.Name.Length + 1 > 32760)
                    { parent = null; failure = "An overlong directory path was skipped."; }
                    else parent = new FolderEntry(Path.Combine(parent.Path, name.Name), parent);
                }
                resolved[record.Reference] = parent;
                if (intentional) excluded.Add(record.Reference);
            }
            if (failure is not null) Error(volume.Root, failure);
            return resolved.GetValueOrDefault(reference);
        }

        foreach (var record in directoryRecords) { Resolve(record.Reference); Report(); }
        long hardLinks = 0;
        files = 0;
        bytes = 0;
        foreach (var record in records.Values)
        {
            ct.ThrowIfCancellationRequested();
            Report();
            if (record.IsDirectory || excluded.Contains(record.Reference)) continue;
            var names = record.Names.Where(n => n.Namespace != 2 && n.Name != ".").ToArray();
            FolderEntry? selectedParent = null;
            string? selectedName = null;
            string? selectedPath = null;
            foreach (var name in names)
            {
                var parent = Resolve(name.Parent);
                if (parent is null) continue;
                if (selectedParent is null)
                {
                    selectedParent = parent;
                    selectedName = name.Name;
                    continue;
                }
                selectedPath ??= Path.Combine(selectedParent.Path, selectedName!);
                string path = Path.Combine(parent.Path, name.Name);
                if (StringComparer.OrdinalIgnoreCase.Compare(path, selectedPath) < 0)
                { selectedPath = path; selectedParent = parent; selectedName = name.Name; }
            }
            hardLinks += Math.Max(0, names.Length - 1);
            if (selectedParent is null)
            {
                if (names.Length == 0 || names.Any(n => !excluded.Contains(n.Parent)))
                    Error(volume.Root, "A file with no reachable, current parent directory was skipped.");
                continue;
            }
            if (invalidSizes.Contains(record.Reference) || !dataSizes.TryGetValue(record.Reference, out long size))
            {
                selectedParent.Incomplete = true;
                Error(selectedParent.Path, "A file's unnamed data size was unavailable or inconsistent; its bytes were omitted.");
                continue;
            }
            selectedParent.DirectBytes = checked(selectedParent.DirectBytes + size);
            selectedParent.DirectFileCount++;
            files++;
            bytes = checked(bytes + size);
        }
        var result = resolved.Values.OfType<FolderEntry>().Distinct().OrderByDescending(f => f.Depth).ToArray();
        foreach (var folder in result)
        {
            ct.ThrowIfCancellationRequested();
            folder.RecursiveBytes = checked(folder.RecursiveBytes + folder.DirectBytes);
            folder.FileCount += folder.DirectFileCount;
            if (folder.Parent is { } parent)
            {
                parent.RecursiveBytes = checked(parent.RecursiveBytes + folder.RecursiveBytes);
                parent.FileCount += folder.FileCount;
                parent.Incomplete |= folder.Incomplete;
            }
        }
        root.Incomplete |= errors > 0;
        timer.Stop();
        progress?.Report(new(result.Length, files, bytes, reparses, errors, timer.Elapsed) { Phase = "MFT scan complete" });
        ct.ThrowIfCancellationRequested();
        return new(volume, volume.Root, "NTFS raw MFT (unique file IDs)", DateTimeOffset.Now,
            timer.Elapsed, result, reparses, errors, issues)
        {
            HardLinkAliasesSkipped = hardLinks,
            Accounting = "Logical unnamed-stream bytes; each file ID counted once at its lexicographically first reachable long path. " +
                "Hard-link aliases, alternate data streams, NTFS metadata records 0-15 (except root), reparse records and their directory descendants are excluded. " +
                "Raw MFT access can include protected folders. Live volume, not a point-in-time snapshot."
        };
    }

    private static async Task<MftStream> OpenMftAsync(INtfsVolume source, CancellationToken ct)
    {
        var geometry = source.Geometry;
        byte[] buffer = new byte[geometry.RecordBytes];
        await source.ReadExactlyAsync(checked(geometry.MftLcn * geometry.ClusterBytes), buffer, ct).ConfigureAwait(false);
        var root = NtfsRecord.Parse(buffer, 0, geometry.SectorBytes, readMappings: true)
            ?? throw new InvalidDataException("The $MFT base record is not in use.");
        if (root.BaseReference != 0) throw new InvalidDataException("Invalid $MFT base reference.");
        var runs = root.Attributes.Where(a => a.Type == 0x80 && a.Name.Length == 0).SelectMany(a => a.Runs).ToList();
        if (!root.Attributes.Any(a => a.Type == 0x80 && a.Name.Length == 0 && a.LowestVcn == 0 && a.DataSize >= geometry.MftBytes))
            throw new InvalidDataException("The $MFT stream size is inconsistent with volume geometry. Retry or use Standard scan.");
        var stream = new MftStream(source, runs);
        var listAttributes = root.Attributes.Where(a => a.Type == 0x20 && a.Name.Length == 0).ToArray();
        if (listAttributes.Length > 1) throw new InvalidDataException("Unsupported segmented $MFT attribute list. Use Standard scan.");
        if (listAttributes.Length == 1)
        {
            var list = listAttributes[0];
            byte[] data;
            if (list.ResidentValue is { } resident) data = resident;
            else
            {
                if (list.LowestVcn != 0 || list.DataSize > 16 * 1024 * 1024)
                    throw new InvalidDataException("Unsupported $MFT attribute list size. Use Standard scan.");
                data = new byte[checked((int)list.DataSize)];
                await new MftStream(source, list.Runs).ReadAsync(0, data, ct).ConfigureAwait(false);
            }
            var required = new HashSet<ulong>();
            for (int offset = 0; offset < data.Length;)
            {
                ct.ThrowIfCancellationRequested();
                if (data.Length - offset < 26) throw new InvalidDataException("Truncated $MFT attribute list.");
                var entry = data.AsMemory(offset);
                uint type = NtfsRecord.U32(entry.Span, 0);
                if (type is 0 or uint.MaxValue) break;
                int length = NtfsRecord.U16(entry.Span, 4);
                if (length < 26 || length > data.Length - offset) throw new InvalidDataException("Invalid $MFT attribute-list entry.");
                if (type == 0x80 && entry.Span[6] == 0)
                {
                    ulong reference = NtfsRecord.U64(entry.Span, 16);
                    if (reference != root.Reference) required.Add(reference);
                }
                offset += length;
            }
            while (required.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                bool advanced = false;
                foreach (ulong reference in required.ToArray())
                {
                    long offset = checked((long)NtfsRecord.Number(reference) * geometry.RecordBytes);
                    if (!stream.Covers(offset, geometry.RecordBytes)) continue;
                    await stream.ReadAsync(offset, buffer, ct).ConfigureAwait(false);
                    var extension = NtfsRecord.Parse(buffer, (long)NtfsRecord.Number(reference), geometry.SectorBytes, readMappings: true);
                    if (extension is null || extension.Reference != reference || extension.BaseReference != root.Reference)
                        throw new InvalidDataException("A stale $MFT extension record was detected. Retry or use Standard scan.");
                    runs.AddRange(extension.Attributes.Where(a => a.Type == 0x80 && a.Name.Length == 0).SelectMany(a => a.Runs));
                    stream = new MftStream(source, runs);
                    required.Remove(reference);
                    advanced = true;
                }
                if (!advanced) throw new InvalidDataException("Cannot resolve fragmented $MFT extension records. Use Standard scan.");
            }
        }
        if (!stream.Covers(0, geometry.MftBytes)) throw new InvalidDataException("The $MFT mapping does not cover its initialized length. Use Standard scan.");
        return stream;
    }

    private sealed class MftStream
    {
        private readonly INtfsVolume _source;
        private readonly NtfsRun[] _runs;
        internal MftStream(INtfsVolume source, IEnumerable<NtfsRun> runs)
        {
            _source = source;
            _runs = runs.OrderBy(r => r.Vcn).ToArray();
            long end = 0;
            foreach (var run in _runs)
            {
                if (run.Vcn < end || run.Clusters <= 0 || run.Lcn < 0
                    || checked((run.Lcn + run.Clusters) * source.Geometry.ClusterBytes) > source.Geometry.VolumeBytes)
                    throw new InvalidDataException("Invalid, sparse, overlapping or out-of-volume MFT extents.");
                end = checked(run.Vcn + run.Clusters);
            }
        }
        internal bool Covers(long offset, long count)
        {
            long end = checked(offset + count);
            foreach (var run in _runs)
            {
                long start = checked(run.Vcn * _source.Geometry.ClusterBytes);
                long runEnd = checked((run.Vcn + run.Clusters) * _source.Geometry.ClusterBytes);
                if (runEnd <= offset) continue;
                if (start > offset) return false;
                offset = Math.Min(end, runEnd);
                if (offset == end) return true;
            }
            return false;
        }
        internal async ValueTask ReadAsync(long offset, Memory<byte> data, CancellationToken ct)
        {
            foreach (var run in _runs)
            {
                ct.ThrowIfCancellationRequested();
                long start = checked(run.Vcn * _source.Geometry.ClusterBytes);
                long end = checked((run.Vcn + run.Clusters) * _source.Geometry.ClusterBytes);
                if (end <= offset) continue;
                if (start > offset) break;
                int count = (int)Math.Min(data.Length, end - offset);
                await _source.ReadExactlyAsync(checked(run.Lcn * _source.Geometry.ClusterBytes + offset - start), data[..count], ct).ConfigureAwait(false);
                offset += count;
                data = data[count..];
                if (data.IsEmpty) return;
            }
            throw new InvalidDataException("Unmapped MFT stream range.");
        }
    }
}
