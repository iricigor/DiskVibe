using System.Buffers.Binary;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class MftTests
{
    [Fact]
    public async Task MftKeepsGitFileCandidatesWithoutRetainingOtherFileNames()
    {
        using var disk = new TestVolume();
        disk.Write(16, Record(16, true, [Name(5, "project")]));
        disk.Write(20, Record(20, false, [Name(16, ".git"), Resident(0x80, "gitdir: somewhere"u8.ToArray())]));
        var scan = await Scan(disk);
        Assert.True(Assert.Single(scan.Folders, f => f.Name == "project").GitCandidate);
        Assert.False(scan.Root.GitCandidate);
        Assert.Equal(17, scan.Root.RecursiveBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawMftBuildsDisjointTotalsFromFragmentedExtentsAndUniqueIdentities(bool fragmented)
    {
        using var disk = new TestVolume(fragmented);
        disk.Write(16, Record(16, true, [Name(5, "Users")]));
        disk.Write(17, Record(17, true, [Name(16, "alice")]));
        disk.Write(18, Record(18, true, [Name(5, "Other")]));
        disk.Write(20, Record(20, false, [Name(17, "shared.bin"), Name(18, "alias.bin"), Name(17, "SHARED~1.BIN", 2), Resident(0x80, new byte[11])]));
        disk.Write(21, Record(21, false, [Name(17, "sparse.bin"), Nonresident(0x80, "", 0, 3, 5_000_000_000, [0x11, 4, 100, 0])]));
        disk.Write(22, Record(22, false, [Name(5, "resident.bin"), Resident(0x80, "small private contents"u8.ToArray()), Resident(0x80, new byte[400], "alternate")]));
        disk.Write(23, Record(23, false, [Name(17, "empty.bin"), Resident(0x80, [])]));
        disk.Write(24, Record(24, false, [Name(17, "deleted.bin"), Resident(0x80, new byte[500])], inUse: false));
        disk.Write(25, Record(25, true, [Name(5, "link"), StandardInfo(reparse: true)]));
        disk.Write(26, Record(26, true, [Name(25, "behind-link")]));
        disk.Write(27, Record(27, false, [Name(26, "excluded.bin"), Resident(0x80, new byte[300])]));
        disk.Write(28, Record(28, false, [Name(17, "cloud.bin"), StandardInfo(reparse: true), Resident(0x80, new byte[300])]));
        disk.Write(11, Record(11, true, [Name(5, "$Extend")]));
        disk.Write(29, Record(29, false, [Name(11, "metadata.bin"), Resident(0x80, new byte[800])]));
        var updates = new List<ScanProgress>();

        var scan = await new NtfsMftScanner().ScanAsync(Volume, disk, new InlineProgress(updates.Add), CancellationToken.None);
        Assert.Equal(5_000_000_033, scan.Root.RecursiveBytes);
        Assert.Equal(22, scan.Root.DirectBytes);
        Assert.Equal(4, scan.Root.FileCount);
        Assert.Equal(1, scan.HardLinkAliasesSkipped);
        Assert.Equal(2, scan.ReparseSkipped);
        Assert.Equal(0, scan.ErrorCount);
        Assert.False(scan.Root.Incomplete);
        Assert.Equal(4, scan.Folders.Count);
        var other = Assert.Single(scan.Folders, f => f.Name == "Other");
        Assert.Equal(11, other.DirectBytes);
        var alice = Assert.Single(scan.Folders, f => f.Name == "alice");
        Assert.Equal(5_000_000_000, alice.DirectBytes);
        Assert.Equal(5_000_000_000, Assert.Single(scan.Folders, f => f.Name == "Users").RecursiveBytes);
        Assert.DoesNotContain(scan.Folders, f => f.Name is "link" or "behind-link" or "$Extend");
        Assert.Contains("raw MFT", scan.Method);
        Assert.Equal(scan.Root.RecursiveBytes, updates[^1].Bytes);
        Assert.Contains(updates, u => u.Phase.Contains("Resolving"));
        // Bulk reads plus bootstrap, not one syscall per file.
        Assert.InRange(disk.ReadCount, 2, fragmented ? 4 : 2);

        var payload = AnalysisPayloadBuilder.Build(scan, true);
        using var json = JsonDocument.Parse(payload.SnapshotJson);
        Assert.Equal(1, json.RootElement.GetProperty("drive").GetProperty("hardLinkAliasesSkipped").GetInt64());
        Assert.Contains("each file ID counted once", json.RootElement.GetProperty("accounting").GetString());
        Assert.DoesNotContain("small private contents", payload.Prompt);
        Assert.DoesNotContain("alice", payload.Prompt);
    }

    [Fact]
    public async Task ExtensionDataSizeIsUsedOnlyForTheExactCurrentBaseIdentity()
    {
        using var disk = new TestVolume();
        disk.Write(16, Record(16, true, [Name(5, "files")]));
        disk.Write(20, Record(20, false, [Name(16, "extended.bin")]));
        disk.Write(30, Record(30, false, [Resident(0x80, new byte[13])], baseReference: Ref(20)));
        disk.Write(31, Record(31, false, [Resident(0x80, new byte[400])], baseReference: Ref(20, 2)));
        var scan = await Scan(disk);
        Assert.Equal(13, scan.Root.RecursiveBytes);
        Assert.Equal(1, scan.Root.FileCount);
        Assert.Equal(0, scan.ErrorCount);
    }

    [Fact]
    public async Task FileNamesStoredInExtensionRecordsKeepBytesAndHardLinkAccounting()
    {
        using var disk = new TestVolume();
        disk.Write(16, Record(16, true, [Name(5, "zzz")]));
        disk.Write(17, Record(17, true, [Name(5, "aaa")]));
        disk.Write(18, Record(18, true, [Name(5, "moved")]));
        disk.Write(20, Record(20, false, [Name(16, "f.bin"), Resident(0x80, new byte[13])]));
        disk.Write(30, Record(30, false, [Name(17, "f.bin")], baseReference: Ref(20)));
        disk.Write(21, Record(21, false, [Resident(0x80, new byte[7])]));
        disk.Write(31, Record(31, false, [Name(18, "only-name-in-extension.bin")], baseReference: Ref(21)));
        var scan = await Scan(disk);
        Assert.Equal(0, scan.ErrorCount);
        Assert.Equal(20, scan.Root.RecursiveBytes);
        Assert.Equal(13, Assert.Single(scan.Folders, f => f.Name == "aaa").RecursiveBytes);
        Assert.Equal(0, Assert.Single(scan.Folders, f => f.Name == "zzz").RecursiveBytes);
        Assert.Equal(7, Assert.Single(scan.Folders, f => f.Name == "moved").RecursiveBytes);
        Assert.Equal(1, scan.HardLinkAliasesSkipped);
    }

    [Fact]
    public async Task ExtensionNamesFollowBaseNamesEvenWhenTheExtensionPrecedesItsBase()
    {
        using var disk = new TestVolume();
        disk.Write(16, Record(16, true, [Name(5, "A")]));
        disk.Write(17, Record(17, true, [Name(5, "a")]));
        disk.Write(30, Record(30, false, [Name(17, "F.BIN")], baseReference: Ref(40)));
        disk.Write(40, Record(40, false, [Name(16, "f.bin"), Resident(0x80, new byte[13])]));
        var scan = await Scan(disk);
        // Both paths are equal ignoring case, so the tie goes to the base record's own name.
        Assert.Equal(13, Assert.Single(scan.Folders, f => f.Name == "A").RecursiveBytes);
        Assert.Equal(0, Assert.Single(scan.Folders, f => f.Name == "a").RecursiveBytes);
        Assert.Equal(1, scan.HardLinkAliasesSkipped);
        Assert.Equal(0, scan.ErrorCount);
    }

    [Fact]
    public async Task ParallelParsingKeepsIssueOrderAndTheIssueCapDeterministic()
    {
        using var disk = new TestVolume(recordCount: 8192);
        var corrupt = new List<int>();
        for (int i = 16; i < 8192; i++)
        {
            var record = Record(i, false, [Name(5, $"file-{i}.bin"), Resident(0x80, new byte[1])]);
            if (i % 19 == 0)
            {
                record[0] = (byte)'B';
                corrupt.Add(i);
            }
            disk.Write(i, record);
        }
        var scan = await Scan(disk);
        Assert.Equal(corrupt.Count, scan.ErrorCount);
        Assert.Equal(corrupt.Take(200).Select(n => $"Unreadable MFT record {n}: Invalid MFT record signature."), scan.Issues.Select(i => i.Reason));
        Assert.Equal(8192 - 16 - corrupt.Count, scan.Root.FileCount);
    }

    [Fact]
    public async Task CyclesOrphansStaleParentsAndTornRecordsCannotInflateTotalsOrLoop()
    {
        using var disk = new TestVolume();
        disk.Write(16, Record(16, true, [Name(17, "cycle-a")]));
        disk.Write(17, Record(17, true, [Name(16, "cycle-b")]));
        disk.Write(18, Record(18, true, [Name(50, "orphan")]));
        disk.Write(19, Record(19, true, [Name(5, "current")]));
        disk.Write(20, Record(20, false, [Name(19, "stale.bin", sequence: 2), Resident(0x80, new byte[100])]));
        disk.Write(21, Record(21, false, [Name(16, "cycle.bin"), Resident(0x80, new byte[100])]));
        disk.Write(22, Record(22, false, [Name(19, "good.bin"), Resident(0x80, new byte[7])]));
        var torn = Record(23, false, [Name(19, "torn.bin"), Resident(0x80, new byte[100])]);
        torn[510] ^= 0xFF;
        disk.Write(23, torn);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var scan = await new NtfsMftScanner().ScanAsync(Volume, disk, null, timeout.Token);
        Assert.Equal(7, scan.Root.RecursiveBytes);
        Assert.Equal(1, scan.Root.FileCount);
        Assert.True(scan.Root.Incomplete);
        Assert.True(scan.ErrorCount >= 4);
        Assert.Contains(scan.Issues, issue => issue.Reason.Contains("cyclic"));
        Assert.Contains(scan.Issues, issue => issue.Reason.Contains("update-sequence"));
        Assert.Equal(2, scan.Folders.Count);
    }

    [Fact]
    public async Task UnavailableSizesAreExplicitlyIncompleteRatherThanGuessedFromFileNames()
    {
        using var disk = new TestVolume();
        disk.Write(16, Record(16, true, [Name(5, "files")]));
        disk.Write(20, Record(20, false, [Name(16, "missing-size.bin")]));
        disk.Write(21, Record(21, false, [Name(16, "conflicting.bin"), Resident(0x80, new byte[11])]));
        disk.Write(30, Record(30, false, [Resident(0x80, new byte[12])], baseReference: Ref(21)));
        var scan = await Scan(disk);
        Assert.Equal(0, scan.Root.RecursiveBytes);
        Assert.True(scan.Root.Incomplete);
        Assert.True(Assert.Single(scan.Folders, f => f.Name == "files").Incomplete);
        Assert.Contains(scan.Issues, i => i.Reason.Contains("Conflicting"));
        Assert.Contains(scan.Issues, i => i.Reason.Contains("unavailable"));
    }

    [Fact]
    public async Task CancellationInterruptsRealReadWorkAndDoesNotReturnPartialSnapshot()
    {
        using var disk = new TestVolume();
        using var cts = new CancellationTokenSource();
        disk.OnRead = count => { if (count == 2) cts.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new NtfsMftScanner().ScanAsync(Volume, disk, null, cts.Token));
        Assert.Equal(2, disk.ReadCount);
    }

    [Fact]
    public async Task UnresolvableMftMappingsFailExplicitlyWithoutDirectoryFallback()
    {
        using var disk = new TestVolume();
        disk.Write(0, Record(0, false, [Nonresident(0x80, "", 0, 1, disk.Geometry.MftBytes, [0x11, 2, 2, 0])]));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Scan(disk));
        Assert.Contains("does not cover", error.Message);
        Assert.Equal(1, disk.ReadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptOrStaleMftBootstrapNeverReturnsSuccess(bool stale)
    {
        using var disk = new TestVolume(fragmented: true);
        if (stale) disk.Write(7, Record(7, false, [Nonresident(0x80, "", 2, 15, 0, [0x11, 14, 20, 0])], baseReference: Ref(0, 2)));
        else disk.Bytes[disk.PhysicalOffset(0) + 510] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => Scan(disk));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public async Task NonresidentBootstrapAttributeListAnd512ByteFixupsWorkOnSectorGeometries(int sectorBytes)
    {
        using var disk = new TestVolume(fragmented: true, nonresidentList: true, sectorBytes: sectorBytes);
        disk.Write(16, Record(16, true, [Name(5, "folder")]));
        disk.Write(20, Record(20, false, [Name(16, "file.bin"), Resident(0x80, new byte[19])]));
        var scan = await Scan(disk);
        Assert.Equal(19, scan.Root.RecursiveBytes);
        Assert.Equal(0, scan.ErrorCount);
        Assert.Equal(5, disk.ReadCount);
    }

    [Fact]
    public async Task MftReadFailuresSurfaceAsErrorsInsteadOfPartialSuccess()
    {
        using var disk = new TestVolume();
        disk.OnRead = count => { if (count == 2) throw new IOException("Device disconnected"); };
        var exception = await Assert.ThrowsAsync<IOException>(() => Scan(disk));
        Assert.Contains("disconnected", exception.Message);
    }

    [Fact]
    public async Task OutOfVolumeMappingAndOverflowingBootstrapFailClosed()
    {
        using var disk = new TestVolume();
        disk.Write(0, Record(0, false, [Nonresident(0x80, "", 0, 15, disk.Geometry.MftBytes, [0x22, 16, 0, 0xF0, 0x7F, 0])]));
        var outside = await Assert.ThrowsAsync<InvalidDataException>(() => Scan(disk));
        Assert.Contains("out-of-volume", outside.Message);
        disk.Write(0, Record(0, false, [Nonresident(0x80, "", 0, 15, disk.Geometry.MftBytes,
            [0x81, 16, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F, 0])]));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => Scan(disk));
        Assert.Contains("overflow", exception.Message);
    }

    [Fact]
    public void MalformedAttributesAndHeaderOffsetsAreRejectedWithoutUnboundedLoops()
    {
        var invalidLength = Record(20, false, [Name(5, "bad.bin"), Resident(0x80, new byte[3])]);
        W32(invalidLength, 56 + 4, 0);
        Assert.Throws<InvalidDataException>(() => NtfsRecord.Parse(invalidLength, 20, 512));
        var invalidFixup = Record(20, false, [Name(5, "bad.bin")]);
        W16(invalidFixup, 4, 60000);
        W16(invalidFixup, 20, 65000);
        Assert.Throws<InvalidDataException>(() => NtfsRecord.Parse(invalidFixup, 20, 512));
        var wrongIdentity = Record(21, false, [Name(5, "wrong.bin")]);
        Assert.Throws<InvalidDataException>(() => NtfsRecord.Parse(wrongIdentity, 20, 512));
    }

    [Theory]
    [InlineData(@"C:\", @"C:\", "NTFS", true)]
    [InlineData(@"C:\", @"c:\", "ntfs", true)]
    [InlineData(@"C:\", @"C:\Users", "NTFS", false)]
    [InlineData(@"C:\", @"C:", "NTFS", false)]
    [InlineData(@"R:\", @"R:\", "ReFS", false)]
    [InlineData(@"\\server\share\", @"\\server\share\", "NTFS", false)]
    public void FastScopeRequiresWholeDriveNtfs(string root, string scope, string fs, bool supported)
    {
        Assert.Equal(supported, NtfsMftScanner.IsSupportedScope(new(root, "", fs, 1000, 500), scope));
    }

    [Fact]
    public async Task SelectingFastForAFolderDoesNotSilentlyRunDirectoryEnumeration()
    {
        var exception = await Assert.ThrowsAsync<IOException>(() =>
            new DiskScanner().ScanAsync(Volume, @"C:\Users", true, null, CancellationToken.None));
        Assert.Contains("Standard scan", exception.Message);
    }

    [Fact]
    public void MappedNetworkNtfsDrivesAreNotEligibleForRawScanning()
    {
        Assert.False(NtfsMftScanner.IsSupportedScope(Volume with { IsLocal = false }, Volume.Root));
    }

    [Fact]
    public async Task ThousandsOfRecordsAreReadInBoundedBatchesAndCancelledDuringReconstruction()
    {
        using var disk = new TestVolume(recordCount: 8192);
        for (int i = 16; i < 8192; i++)
            disk.Write(i, Record(i, false, [Name(5, $"file-{i}.bin"), Resident(0x80, new byte[7])]));
        var scan = await Scan(disk);
        Assert.Equal((8192 - 16) * 7, scan.Root.RecursiveBytes);
        Assert.Equal(8192 - 16, scan.Root.FileCount);
        Assert.Equal(3, disk.ReadCount);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new NtfsMftScanner().ScanAsync(Volume, disk, new InlineProgress(p =>
            {
                if (p.Phase.Contains("Resolving")) cts.Cancel();
            }), cts.Token));
    }

    [Fact]
    public async Task NonElevatedNativeVolumeAccessHasAnActionableFailure()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
        var root = Path.GetPathRoot(Environment.SystemDirectory)!;
        var drive = new DriveInfo(root);
        if (!drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return;
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new NtfsMftScanner().ScanAsync(new(root, "", "NTFS", drive.TotalSize, drive.TotalFreeSpace), root, null, CancellationToken.None));
        Assert.Contains("administrator", error.Message);
        Assert.Contains("Standard", error.Message);
    }

    [Fact]
    public void MappingPairsSignExtendNegativeLcnDeltasAndRejectTruncation()
    {
        var runs = NtfsRecord.ParseRuns([0x11, 2, 20, 0x11, 3, 0xF6, 0], 0);
        Assert.Equal(new NtfsRun(0, 2, 20), runs[0]);
        Assert.Equal(new NtfsRun(2, 3, 10), runs[1]);
        Assert.Throws<InvalidDataException>(() => NtfsRecord.ParseRuns([0x11, 3], 0));
        Assert.Throws<InvalidDataException>(() => NtfsRecord.ParseRuns([0x11, 0, 1, 0], 0));
    }

    private static readonly VolumeInfo Volume = new(@"C:\", "Fixture", "NTFS", 2 * 1024 * 1024, 1024 * 1024);
    private static Task<ScanSnapshot> Scan(TestVolume disk) => new NtfsMftScanner().ScanAsync(Volume, disk, null, CancellationToken.None);
    private static ulong Ref(int number, ushort sequence = 1) => (uint)number | ((ulong)sequence << 48);

    private static byte[] Record(int number, bool directory, byte[][] attributes, bool inUse = true, ulong baseReference = 0)
    {
        byte[] record = new byte[1024];
        "FILE"u8.CopyTo(record);
        W16(record, 4, 48); W16(record, 6, 3); W16(record, 16, 1);
        W16(record, 20, 56); W16(record, 22, (ushort)((inUse ? 1 : 0) | (directory ? 2 : 0)));
        W32(record, 28, 1024); W64(record, 32, baseReference); W32(record, 44, (uint)number);
        int offset = 56;
        foreach (var attribute in attributes)
        {
            Assert.True(offset + attribute.Length + 4 <= record.Length);
            attribute.CopyTo(record, offset);
            offset += attribute.Length;
        }
        W32(record, offset, uint.MaxValue);
        W32(record, 24, (uint)(offset + 8));
        W16(record, 48, 0xA55A);
        for (int i = 1; i <= 2; i++)
        {
            record.AsSpan(i * 512 - 2, 2).CopyTo(record.AsSpan(48 + i * 2, 2));
            W16(record, i * 512 - 2, 0xA55A);
        }
        return record;
    }

    private static byte[] Name(int parent, string name, byte ns = 1, ushort sequence = 1)
    {
        byte[] value = new byte[66 + name.Length * 2];
        W64(value, 0, Ref(parent, sequence));
        value[64] = (byte)name.Length; value[65] = ns;
        Encoding.Unicode.GetBytes(name).CopyTo(value, 66);
        return Resident(0x30, value);
    }
    private static byte[] StandardInfo(bool reparse)
    {
        byte[] value = new byte[72];
        W32(value, 32, reparse ? 0x400u : 0);
        return Resident(0x10, value);
    }
    private static byte[] Resident(uint type, byte[] value, string name = "")
    {
        int valueOffset = Align(24 + name.Length * 2);
        byte[] attribute = new byte[Align(valueOffset + value.Length)];
        W32(attribute, 0, type); W32(attribute, 4, (uint)attribute.Length);
        attribute[9] = (byte)name.Length; W16(attribute, 10, 24);
        W32(attribute, 16, (uint)value.Length); W16(attribute, 20, (ushort)valueOffset);
        Encoding.Unicode.GetBytes(name).CopyTo(attribute, 24);
        value.CopyTo(attribute, valueOffset);
        return attribute;
    }
    private static byte[] Nonresident(uint type, string name, long low, long high, long size, byte[] runs)
    {
        int runOffset = Align(64 + name.Length * 2);
        byte[] attribute = new byte[Align(runOffset + runs.Length)];
        W32(attribute, 0, type); W32(attribute, 4, (uint)attribute.Length);
        attribute[8] = 1; attribute[9] = (byte)name.Length; W16(attribute, 10, 64);
        W64(attribute, 16, (ulong)low); W64(attribute, 24, (ulong)high);
        W16(attribute, 32, (ushort)runOffset); W64(attribute, 48, (ulong)size);
        Encoding.Unicode.GetBytes(name).CopyTo(attribute, 64);
        runs.CopyTo(attribute, runOffset);
        return attribute;
    }
    private static byte[] ListEntry(int record, long vcn)
    {
        byte[] value = new byte[32];
        W32(value, 0, 0x80); W16(value, 4, 32);
        W64(value, 8, (ulong)vcn); W64(value, 16, Ref(record));
        return value;
    }
    private static int Align(int value) => (value + 7) & ~7;
    private static void W16(byte[] data, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);
    private static void W32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
    private static void W64(byte[] data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), value);

    private sealed class InlineProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }

    private sealed class TestVolume : INtfsVolume
    {
        public NtfsGeometry Geometry { get; }
        public byte[] Bytes { get; }
        public int ReadCount { get; private set; }
        public Action<int>? OnRead { get; set; }
        private readonly bool _fragmented;
        internal TestVolume(bool fragmented = false, bool nonresidentList = false, int sectorBytes = 512, int recordCount = 64)
        {
            int mftBytes = recordCount * 1024;
            int clusters = mftBytes / 4096;
            Bytes = new byte[Math.Max(2 * 1024 * 1024, mftBytes * 2)];
            Geometry = new(sectorBytes, 4096, 1024, mftBytes, 2, Bytes.Length);
            _fragmented = fragmented;
            Write(5, Record(5, true, [Name(5, ".")]));
            if (!fragmented)
                Write(0, Record(0, false, [Nonresident(0x80, "", 0, clusters - 1, Geometry.MftBytes,
                    [0x12, (byte)clusters, (byte)(clusters >> 8), 2, 0])]));
            else
            {
                byte[] list = ListEntry(0, 0).Concat(ListEntry(7, 2)).ToArray();
                if (nonresidentList) list.CopyTo(Bytes, 80 * 4096);
                Write(0, Record(0, false, [
                    Nonresident(0x80, "", 0, 1, Geometry.MftBytes, [0x11, 2, 2, 0]),
                    nonresidentList ? Nonresident(0x20, "", 0, 0, list.Length, [0x11, 1, 80, 0]) : Resident(0x20, list)
                ]));
                Write(7, Record(7, false, [Nonresident(0x80, "", 2, 15, 0, [0x11, 14, 20, 0])], baseReference: Ref(0)));
            }
        }
        internal int PhysicalOffset(int record)
        {
            int offset = record * 1024;
            return _fragmented && offset >= 8192 ? 20 * 4096 + offset - 8192 : 2 * 4096 + offset;
        }
        internal void Write(int number, byte[] record) => record.CopyTo(Bytes, PhysicalOffset(number));
        public ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ReadCount++;
            OnRead?.Invoke(ReadCount);
            ct.ThrowIfCancellationRequested();
            Bytes.AsMemory(checked((int)offset), buffer.Length).CopyTo(buffer);
            return ValueTask.CompletedTask;
        }
        public void Dispose() { }
    }
}
