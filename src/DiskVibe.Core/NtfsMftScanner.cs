using System.Diagnostics;
using System.Runtime.ExceptionServices;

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
        var scan = new MftScan(volume, geometry, progress, timer, ct);
        await scan.ReadAsync(stream).ConfigureAwait(false);
        return scan.Complete();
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

    /// <summary>
    /// One raw MFT scan. Record state lives in arrays indexed by record number and names in shared character storage,
    /// instead of objects per record. Each 4 MiB batch is parsed on all cores while the next one is read, and batches
    /// merge in record order, so totals, name order and issue order match a sequential scan.
    /// </summary>
    private sealed class MftScan
    {
        private const int BatchBytes = 4 * 1024 * 1024, MinChunkRecords = 64, IssueLimit = 200, MaxDepth = 1024, MaxPathChars = 32760;
        private const byte Exists = 1, Directory = 2, Reparse = 4, HasSize = 8, InvalidSize = 16, Resolved = 32, Excluded = 64, Visiting = 128;
        private const string ConflictingStreams = "Conflicting unnamed data streams were skipped; the volume may have changed during scanning.";
        private const string DepthExceeded = "A directory chain exceeding the supported depth of 1024 was skipped.";
        private static readonly ParallelOptions Parallelism = new() { TaskScheduler = TaskScheduler.Default };

        private readonly VolumeInfo _volume;
        private readonly NtfsGeometry _geometry;
        private readonly IProgress<ScanProgress>? _progress;
        private readonly Stopwatch _timer;
        private readonly CancellationToken _ct;
        private readonly RecordInfo[] _records;
        private readonly NameTable _names = new();
        private readonly List<ExtensionRecord> _extensions = [];
        private readonly List<ScanIssue> _issues = [];
        // Creation order; the result keeps it within each depth.
        private readonly List<FolderEntry> _folders = [];
        private readonly Chunk[] _chunks = new Chunk[Environment.ProcessorCount * 4];
        private readonly (int Record, int Name)[] _chain = new (int, int)[MaxDepth + 1];
        private char[] _selectedPath = new char[512], _candidatePath = new char[512];
        private long _errors, _reparses, _folderCount, _files, _bytes, _baseConflicts, _lastReport = -120;
        private int _ticks;
        private string _phase = "Reading NTFS MFT records";

        internal MftScan(VolumeInfo volume, NtfsGeometry geometry, IProgress<ScanProgress>? progress, Stopwatch timer, CancellationToken ct)
        {
            _volume = volume;
            _geometry = geometry;
            _progress = progress;
            _timer = timer;
            _ct = ct;
            long records = geometry.MftBytes / geometry.RecordBytes;
            if (records > Array.MaxLength) throw new InvalidDataException("The $MFT is too large for fast scanning. Use Standard scan.");
            _records = new RecordInfo[records];
        }

        internal async Task ReadAsync(MftStream stream)
        {
            long mftBytes = _geometry.MftBytes, offset = 0;
            int count = (int)Math.Min(BatchBytes, mftBytes);
            byte[] current = new byte[count];
            byte[]? next = null;
            _ct.ThrowIfCancellationRequested();
            Task? pending = stream.ReadAsync(0, current.AsMemory(0, count), _ct).AsTask();
            try
            {
                while (pending is not null)
                {
                    await pending.ConfigureAwait(false);
                    pending = null;
                    long batchOffset = offset;
                    int batchCount = count;
                    offset += count;
                    if (offset < mftBytes)
                    {
                        // Read the next batch while this one is parsed; reads keep their order, count and size.
                        _ct.ThrowIfCancellationRequested();
                        count = (int)Math.Min(BatchBytes, mftBytes - offset);
                        next ??= new byte[BatchBytes];
                        pending = stream.ReadAsync(offset, next.AsMemory(0, count), _ct).AsTask();
                    }
                    ParseBatch(current, batchOffset, batchCount);
                    if (next is not null) (current, next) = (next, current);
                    Report();
                }
            }
            finally
            {
                // Never return while a read may still write into a buffer; the first failure is the one reported.
                if (pending is not null)
                {
                    try { await pending.ConfigureAwait(false); }
                    catch { }
                }
            }
        }

        private void ParseBatch(byte[] buffer, long offset, int count)
        {
            int records = count / _geometry.RecordBytes, firstNumber = (int)(offset / _geometry.RecordBytes);
            int perChunk = Math.Max(MinChunkRecords, (records + _chunks.Length - 1) / _chunks.Length);
            int chunks = (records + perChunk - 1) / perChunk;
            for (int c = 0; c < chunks; c++) (_chunks[c] ??= new()).Reset(c * perChunk, Math.Min(records, (c + 1) * perChunk));
            // Records are independent and fixups are applied in place within each one, so chunks parse in parallel.
            Parallel.For(0, chunks, Parallelism, c => ParseChunk(buffer, firstNumber, _chunks[c]));
            _ct.ThrowIfCancellationRequested();
            for (int c = 0; c < chunks; c++) _chunks[c].Failure?.Throw();
            for (int c = 0; c < chunks; c++) Merge(_chunks[c], firstNumber);
        }

        private void ParseChunk(byte[] buffer, int firstNumber, Chunk chunk)
        {
            Span<char> fileName = stackalloc char[NtfsRecordReader.FileNameChars];
            int recordBytes = _geometry.RecordBytes;
            try
            {
                for (int i = chunk.First; i < chunk.Last && !_ct.IsCancellationRequested; i++)
                {
                    int number = firstNumber + i, names = chunk.NameCount, chars = chunk.CharCount;
                    try { ParseRecord(buffer.AsSpan(i * recordBytes, recordBytes), number, chunk, fileName); }
                    catch (Exception ex) when (ex is InvalidDataException or OverflowException)
                    {
                        chunk.NameCount = names;
                        chunk.CharCount = chars;
                        chunk.Issues.Add($"Unreadable MFT record {number}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) { chunk.Failure = ExceptionDispatchInfo.Capture(ex); }
        }

        private void ParseRecord(Span<byte> data, int number, Chunk chunk, Span<char> fileName)
        {
            var reader = new NtfsRecordReader(data, number, _geometry.SectorBytes);
            if (!reader.InUse) return;
            int nameStart = chunk.NameCount, sizes = 0;
            long size = 0;
            while (reader.MoveNext(fileName))
            {
                if (reader.IsFileName)
                {
                    var name = fileName[..reader.FileNameLength];
                    // DOS 8.3 aliases and "." never name a path, so they are validated but not kept.
                    if (reader.FileNameNamespace != 2 && name is not ".") chunk.AddName(reader.FileNameParent, name, reader.FileNameNamespace);
                }
                else if (reader.Type == 0x80 && reader.AttributeName.IsEmpty && reader.LowestVcn == 0)
                {
                    if (sizes++ == 0) size = reader.Size;
                }
            }
            int nameCount = chunk.NameCount - nameStart;
            if (reader.BaseReference != 0)
            {
                chunk.Extensions.Add(new(reader.BaseReference, size, sizes, nameStart, nameCount, reader.IsReparse));
                return;
            }
            ref var record = ref _records[number];
            record.Sequence = (ushort)(reader.Reference >> 48);
            record.Flags = (byte)(Exists | (reader.IsDirectory ? Directory : 0) | (reader.IsReparse ? Reparse : 0)
                | (sizes > 0 ? HasSize : 0) | (sizes > 1 ? InvalidSize : 0));
            record.Size = size;
            record.NameStart = nameStart;
            record.NameCount = nameCount;
            chunk.BaseConflicts += Math.Max(0, sizes - 1);
            if (reader.IsReparse) chunk.Reparses++;
            if (reader.IsDirectory) chunk.Folders++; else chunk.Files++;
        }

        private void Merge(Chunk chunk, int firstNumber)
        {
            foreach (string issue in chunk.Issues) Error(_volume.Root, issue);
            int nameBase = _names.Count;
            for (int i = 0; i < chunk.NameCount; i++)
            {
                var name = chunk.Names[i];
                _names.Add(name.Parent, chunk.Chars.AsSpan(name.Chars, name.Length), name.Namespace);
            }
            for (int number = firstNumber + chunk.First; number < firstNumber + chunk.Last; number++)
                if ((_records[number].Flags & Exists) != 0) _records[number].NameStart += nameBase;
            foreach (var extension in chunk.Extensions) _extensions.Add(extension with { NameStart = extension.NameStart + nameBase });
            _folderCount += chunk.Folders;
            _files += chunk.Files;
            _reparses += chunk.Reparses;
            _baseConflicts += chunk.BaseConflicts;
        }

        internal ScanSnapshot Complete()
        {
            _phase = "Resolving folder paths and unique files";
            Report(true);
            _ct.ThrowIfCancellationRequested();
            // Base-record stream conflicts are reported before extension ones, as when sizes were read record by record.
            Error(_volume.Root, ConflictingStreams, _baseConflicts);
            foreach (var extension in _extensions)
            {
                _ct.ThrowIfCancellationRequested();
                Link(extension);
            }
            _reparses = 0;
            foreach (ref readonly var record in _records.AsSpan())
                if ((record.Flags & (Exists | Reparse)) == (Exists | Reparse)) _reparses++;
            ref var rootRecord = ref _records[5];
            if ((rootRecord.Flags & (Exists | Directory | Reparse)) != (Exists | Directory))
                throw new InvalidDataException("The NTFS root record could not be read. Use Standard scan.");
            var root = new FolderEntry(_volume.Root, null);
            _folders.Add(root);
            rootRecord.Flags |= Resolved;
            rootRecord.Folder = 0;
            for (int number = 0; number < _records.Length; number++)
            {
                ref var record = ref _records[number];
                if ((record.Flags & Exists) == 0 || ((record.Flags & Reparse) == 0 && (number >= 16 || number == 5))) continue;
                record.Flags |= Excluded;
                if ((record.Flags & Directory) != 0)
                {
                    record.Flags |= Resolved;
                    record.Folder = -1;
                }
            }
            for (int number = 0; number < _records.Length; number++)
            {
                if ((_records[number].Flags & (Exists | Directory)) != (Exists | Directory)) continue;
                Resolve((uint)number | ((ulong)_records[number].Sequence << 48));
                Tick();
            }
            long hardLinks = CountFiles();
            var result = ByDepthDescending(_folders);
            foreach (var folder in result)
            {
                _ct.ThrowIfCancellationRequested();
                folder.RecursiveBytes = checked(folder.RecursiveBytes + folder.DirectBytes);
                folder.FileCount += folder.DirectFileCount;
                if (folder.Parent is { } parent)
                {
                    parent.RecursiveBytes = checked(parent.RecursiveBytes + folder.RecursiveBytes);
                    parent.FileCount += folder.FileCount;
                    parent.Incomplete |= folder.Incomplete;
                }
            }
            root.Incomplete |= _errors > 0;
            _timer.Stop();
            _progress?.Report(new(result.Length, _files, _bytes, _reparses, _errors, _timer.Elapsed) { Phase = "MFT scan complete" });
            _ct.ThrowIfCancellationRequested();
            return new(_volume, _volume.Root, "NTFS raw MFT (unique file IDs)", DateTimeOffset.Now,
                _timer.Elapsed, result, _reparses, _errors, _issues)
            {
                HardLinkAliasesSkipped = hardLinks,
                Accounting = "Logical unnamed-stream bytes; each file ID counted once at its lexicographically first reachable long path. " +
                    "Hard-link aliases, alternate data streams, NTFS metadata records 0-15 (except root), reparse records and their directory descendants are excluded. " +
                    "Raw MFT access can include protected folders. Live volume, not a point-in-time snapshot."
            };
        }

        private void Link(in ExtensionRecord extension)
        {
            // Stale extension records have no live base identity and cannot contribute any bytes.
            int owner = Find(extension.BaseReference);
            if (owner < 0) return;
            ref var record = ref _records[owner];
            for (int i = 0; i < extension.SizeCount; i++)
            {
                if ((record.Flags & HasSize) == 0)
                {
                    record.Flags |= HasSize;
                    record.Size = extension.FirstSize;
                }
                else
                {
                    record.Flags |= InvalidSize;
                    Error(_volume.Root, ConflictingStreams);
                }
            }
            if (extension.Reparse) record.Flags |= Reparse;
            // NTFS moves $FILE_NAME attributes into extension records when the base record fills up (e.g. many hard links).
            if (extension.NameCount > 0) AppendNames(ref record, extension);
        }

        /// <summary>Keeps base names first, then extension names in MFT order, in one contiguous range.</summary>
        private void AppendNames(ref RecordInfo record, in ExtensionRecord extension)
        {
            int end = record.NameStart + record.NameCount;
            if (end != extension.NameStart && end != _names.Count)
            {
                int start = _names.Count;
                for (int i = record.NameStart; i < end; i++) _names.Append(_names.Entries[i]);
                record.NameStart = start;
                end = _names.Count;
            }
            if (end != extension.NameStart)
                for (int i = extension.NameStart; i < extension.NameStart + extension.NameCount; i++) _names.Append(_names.Entries[i]);
            record.NameCount += extension.NameCount;
        }

        private long CountFiles()
        {
            long hardLinks = 0;
            _files = 0;
            _bytes = 0;
            for (int number = 0; number < _records.Length; number++)
            {
                ref var record = ref _records[number];
                if ((record.Flags & Exists) == 0) continue;
                _ct.ThrowIfCancellationRequested();
                Tick();
                if ((record.Flags & (Directory | Excluded)) != 0) continue;
                int start = record.NameStart, end = start + record.NameCount, selectedName = -1, selectedLength = -1;
                FolderEntry? selected = null;
                for (int i = start; i < end; i++)
                {
                    var parent = Resolve(_names.Entries[i].Parent);
                    if (parent is null) continue;
                    if (_names.Chars(i).Equals(".git", StringComparison.OrdinalIgnoreCase)) parent.GitCandidate = true;
                    if (selected is null)
                    {
                        selected = parent;
                        selectedName = i;
                        continue;
                    }
                    if (selectedLength < 0) selectedLength = WritePath(selected.Path, _names.Chars(selectedName), ref _selectedPath);
                    int length = WritePath(parent.Path, _names.Chars(i), ref _candidatePath);
                    if (_candidatePath.AsSpan(0, length).CompareTo(_selectedPath.AsSpan(0, selectedLength), StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        (_selectedPath, _candidatePath) = (_candidatePath, _selectedPath);
                        (selected, selectedName, selectedLength) = (parent, i, length);
                    }
                }
                hardLinks += Math.Max(0, record.NameCount - 1);
                if (selected is null)
                {
                    if (record.NameCount == 0 || HasUnexcludedParent(start, end))
                        Error(_volume.Root, "A file with no reachable, current parent directory was skipped.");
                    continue;
                }
                if ((record.Flags & (HasSize | InvalidSize)) != HasSize)
                {
                    selected.Incomplete = true;
                    Error(selected.Path, "A file's unnamed data size was unavailable or inconsistent; its bytes were omitted.");
                    continue;
                }
                selected.DirectBytes = checked(selected.DirectBytes + record.Size);
                selected.DirectFileCount++;
                _files++;
                _bytes = checked(_bytes + record.Size);
            }
            return hardLinks;
        }

        private bool HasUnexcludedParent(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                int parent = Find(_names.Entries[i].Parent);
                if (parent < 0 || (_records[parent].Flags & Excluded) == 0) return true;
            }
            return false;
        }

        private FolderEntry? Resolve(ulong reference)
        {
            int target = Find(reference);
            if (target >= 0 && (_records[target].Flags & Resolved) != 0) return FolderOf(target);
            int depth = 0;
            ulong current = reference;
            FolderEntry? parent = null;
            bool intentional = false;
            string? failure = null;
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                int number = Find(current);
                int flags = number < 0 ? 0 : _records[number].Flags;
                if ((flags & Resolved) != 0)
                {
                    parent = FolderOf(number);
                    intentional = (flags & Excluded) != 0;
                    break;
                }
                if ((flags & Visiting) != 0) { failure = "A cyclic directory-parent chain was skipped."; break; }
                if ((flags & Directory) == 0) { failure = "A missing or stale directory-parent reference was skipped."; break; }
                int name = DirectoryName(number);
                if (name < 0) { failure = "A directory without a valid long name was skipped."; break; }
                _records[number].Flags |= Visiting;
                _chain[depth++] = (number, name);
                if (depth > MaxDepth) { failure = DepthExceeded; break; }
                current = _names.Entries[name].Parent;
            }
            for (int i = depth - 1; i >= 0; i--)
            {
                var (number, name) = _chain[i];
                if (parent is not null)
                {
                    if (parent.Depth >= MaxDepth) { parent = null; failure = DepthExceeded; }
                    else if (parent.Path.Length + _names.Entries[name].Length + 1 > MaxPathChars)
                    { parent = null; failure = "An overlong directory path was skipped."; }
                    else
                    {
                        parent = new FolderEntry(Combine(parent.Path, _names.Chars(name)), parent);
                        _folders.Add(parent);
                    }
                }
                ref var record = ref _records[number];
                record.Flags = (byte)((record.Flags & ~Visiting) | Resolved | (intentional ? Excluded : 0));
                record.Folder = parent is null ? -1 : _folders.Count - 1;
            }
            if (failure is not null) Error(_volume.Root, failure);
            return target >= 0 && (_records[target].Flags & Resolved) != 0 ? FolderOf(target) : null;
        }

        /// <summary>Win32 names before POSIX ones, then the ordinal-ignore-case first; equal names keep their order.</summary>
        private int DirectoryName(int number)
        {
            int start = _records[number].NameStart, end = start + _records[number].NameCount, best = -1, bestRank = 0;
            for (int i = start; i < end; i++)
            {
                int rank = _names.Entries[i].Namespace is 1 or 3 ? 0 : 1;
                if (best < 0 || rank < bestRank
                    || (rank == bestRank && _names.Chars(i).CompareTo(_names.Chars(best), StringComparison.OrdinalIgnoreCase) < 0))
                    (best, bestRank) = (i, rank);
            }
            return best;
        }

        /// <summary>The record number for a reference whose number and sequence both match a base record, or -1.</summary>
        private int Find(ulong reference)
        {
            ulong number = NtfsRecord.Number(reference);
            if (number >= (ulong)_records.Length) return -1;
            ref readonly var record = ref _records[(int)number];
            return (record.Flags & Exists) != 0 && record.Sequence == (ushort)(reference >> 48) ? (int)number : -1;
        }

        private FolderEntry? FolderOf(int number) => _records[number].Folder is >= 0 and var index ? _folders[index] : null;

        /// <summary>Stable counting sort, deepest first, so every folder rolls up before its parent.</summary>
        private static FolderEntry[] ByDepthDescending(List<FolderEntry> folders)
        {
            int maxDepth = 0;
            foreach (var folder in folders) maxDepth = Math.Max(maxDepth, folder.Depth);
            var next = new int[maxDepth + 2];
            foreach (var folder in folders) next[maxDepth - folder.Depth + 1]++;
            for (int i = 1; i < next.Length; i++) next[i] += next[i - 1];
            var result = new FolderEntry[folders.Count];
            foreach (var folder in folders) result[next[maxDepth - folder.Depth]++] = folder;
            return result;
        }

        // Same text as Path.Combine for these parts: validated names never contain separators or a drive colon.
        private static string Combine(string parent, ReadOnlySpan<char> name) =>
            NeedsSeparator(parent) ? string.Concat(parent, "\\", name) : string.Concat(parent, name);

        private static int WritePath(string parent, ReadOnlySpan<char> name, ref char[] buffer)
        {
            int separator = NeedsSeparator(parent) ? 1 : 0, length = parent.Length + separator + name.Length;
            if (buffer.Length < length) buffer = new char[Math.Max(length, buffer.Length * 2)];
            parent.CopyTo(buffer);
            if (separator == 1) buffer[parent.Length] = '\\';
            name.CopyTo(buffer.AsSpan(parent.Length + separator));
            return length;
        }

        private static bool NeedsSeparator(string parent) => parent.Length > 0 && parent[^1] is not ('\\' or '/');

        private void Error(string path, string reason, long count = 1)
        {
            _errors += count;
            for (long i = 0; i < count && _issues.Count < IssueLimit; i++) _issues.Add(new(path, reason));
        }

        private void Tick()
        {
            if ((++_ticks & 255) == 0) Report();
        }

        private void Report(bool force = false)
        {
            if (!force && _timer.ElapsedMilliseconds - _lastReport < 120) return;
            _lastReport = _timer.ElapsedMilliseconds;
            _progress?.Report(new(_folderCount, _files, _bytes, _reparses, _errors, _timer.Elapsed) { Phase = _phase });
            _ct.ThrowIfCancellationRequested();
        }

        private struct RecordInfo
        {
            internal long Size;
            internal int NameStart, NameCount, Folder;
            internal ushort Sequence;
            internal byte Flags;
        }

        private readonly record struct NameEntry(ulong Parent, int Chars, ushort Length, byte Namespace);

        private readonly record struct ExtensionRecord(ulong BaseReference, long FirstSize, int SizeCount, int NameStart, int NameCount, bool Reparse);

        /// <summary>Per-chunk parse output, reused across batches and merged in order.</summary>
        private sealed class Chunk
        {
            internal int First, Last, NameCount, CharCount;
            internal NameEntry[] Names = new NameEntry[256];
            internal char[] Chars = new char[4096];
            internal readonly List<ExtensionRecord> Extensions = [];
            internal readonly List<string> Issues = [];
            internal long Folders, Files, Reparses, BaseConflicts;
            internal ExceptionDispatchInfo? Failure;

            internal void Reset(int first, int last)
            {
                (First, Last, NameCount, CharCount) = (first, last, 0, 0);
                Extensions.Clear();
                Issues.Clear();
                Folders = Files = Reparses = BaseConflicts = 0;
                Failure = null;
            }

            internal void AddName(ulong parent, ReadOnlySpan<char> name, byte ns)
            {
                if (NameCount == Names.Length) Array.Resize(ref Names, NameCount * 2);
                if (Chars.Length - CharCount < name.Length) Array.Resize(ref Chars, Math.Max(Chars.Length * 2, CharCount + name.Length));
                name.CopyTo(Chars.AsSpan(CharCount));
                Names[NameCount++] = new(parent, CharCount, (ushort)name.Length, ns);
                CharCount += name.Length;
            }
        }

        /// <summary>Names in record order; characters live in fixed segments so growth never copies them.</summary>
        private sealed class NameTable
        {
            private const int SegmentShift = 20, SegmentChars = 1 << SegmentShift, MaxSegments = 1 << (31 - SegmentShift);
            private readonly List<char[]> _segments = [];
            private int _used = SegmentChars;
            internal NameEntry[] Entries = new NameEntry[4096];
            internal int Count;

            internal void Add(ulong parent, ReadOnlySpan<char> name, byte ns)
            {
                if (SegmentChars - _used < name.Length)
                {
                    if (_segments.Count == MaxSegments)
                        throw new InvalidDataException("The MFT holds more file-name text than fast scanning supports. Use Standard scan.");
                    _segments.Add(new char[SegmentChars]);
                    _used = 0;
                }
                name.CopyTo(_segments[^1].AsSpan(_used));
                Append(new(parent, (_segments.Count - 1) << SegmentShift | _used, (ushort)name.Length, ns));
                _used += name.Length;
            }

            internal void Append(NameEntry entry)
            {
                if (Count == Entries.Length) Array.Resize(ref Entries, Count * 2);
                Entries[Count++] = entry;
            }

            internal ReadOnlySpan<char> Chars(int index)
            {
                var entry = Entries[index];
                return _segments[entry.Chars >> SegmentShift].AsSpan(entry.Chars & (SegmentChars - 1), entry.Length);
            }
        }
    }
}
