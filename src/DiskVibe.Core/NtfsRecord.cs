using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using static DiskVibe.Core.NtfsRecord;

namespace DiskVibe.Core;

internal sealed record NtfsRun(long Vcn, long Clusters, long Lcn);
internal sealed record NtfsAttribute(uint Type, string Name, long LowestVcn, long DataSize,
    byte[]? ResidentValue, IReadOnlyList<NtfsRun> Runs);

/// <summary>A materialized MFT record for the $MFT bootstrap. The bulk scan reads records with <see cref="NtfsRecordReader"/>.</summary>
internal sealed record NtfsRecord(ulong Reference, ulong BaseReference, bool IsDirectory, bool IsReparse,
    IReadOnlyList<NtfsAttribute> Attributes)
{
    internal const ulong NumberMask = 0x0000FFFFFFFFFFFF;
    internal static ulong Number(ulong reference) => reference & NumberMask;

    internal static NtfsRecord? Parse(Span<byte> data, long number, int sectorBytes, bool readMappings = false)
    {
        var reader = new NtfsRecordReader(data, number, sectorBytes);
        if (!reader.InUse) return null;
        Span<char> fileName = stackalloc char[NtfsRecordReader.FileNameChars];
        var attributes = new List<NtfsAttribute>();
        while (reader.MoveNext(fileName))
        {
            uint type = reader.Type;
            bool unnamed = reader.AttributeName.IsEmpty;
            IReadOnlyList<NtfsRun> runs = [];
            // Only streams needed for sizing or $MFT bootstrap need their mapping pairs decoded.
            if (reader.Nonresident && readMappings && unnamed && type is 0x80 or 0x20)
            {
                runs = ParseRuns(reader.Attribute[reader.RunOffset..], reader.LowestVcn);
                if (runs.Count == 0 || checked(runs[^1].Vcn + runs[^1].Clusters - 1) != reader.HighestVcn)
                    throw new InvalidDataException("Mapping pairs do not cover the declared VCN range.");
            }
            // Do not retain user stream contents or irrelevant filesystem attributes.
            if ((type == 0x80 && unnamed && reader.LowestVcn == 0) || (readMappings && type is 0x80 or 0x20))
                attributes.Add(new(type, unnamed ? "" : Encoding.Unicode.GetString(reader.AttributeName), reader.LowestVcn,
                    reader.Size, readMappings && type == 0x20 && !reader.Nonresident ? reader.Value.ToArray() : null, runs));
        }
        return new(reader.Reference, reader.BaseReference, reader.IsDirectory, reader.IsReparse, attributes);
    }

    internal static IReadOnlyList<NtfsRun> ParseRuns(ReadOnlySpan<byte> data, long startVcn)
    {
        var runs = new List<NtfsRun>();
        long vcn = startVcn, lcn = 0;
        int offset = 0;
        while (offset < data.Length)
        {
            byte header = data[offset++];
            if (header == 0) return runs;
            int lengthBytes = header & 15, offsetBytes = header >> 4;
            if (lengthBytes is < 1 or > 8 || offsetBytes > 8 || offset > data.Length - lengthBytes - offsetBytes)
                throw new InvalidDataException("Invalid NTFS mapping pair.");
            ulong count = 0;
            for (int i = 0; i < lengthBytes; i++) count |= (ulong)data[offset++] << (8 * i);
            if (count == 0 || count > long.MaxValue) throw new InvalidDataException("Invalid mapping-pair cluster count.");
            long delta = 0;
            if (offsetBytes != 0)
            {
                ulong raw = 0;
                for (int i = 0; i < offsetBytes; i++) raw |= (ulong)data[offset++] << (8 * i);
                if (offsetBytes < 8 && (raw & (1UL << (offsetBytes * 8 - 1))) != 0)
                    raw |= ulong.MaxValue << (offsetBytes * 8);
                delta = unchecked((long)raw);
                lcn = checked(lcn + delta);
                if (lcn < 0) throw new InvalidDataException("Negative mapping-pair LCN.");
            }
            runs.Add(new(vcn, (long)count, offsetBytes == 0 ? -1 : lcn));
            vcn = checked(vcn + (long)count);
        }
        throw new InvalidDataException("Unterminated NTFS mapping pairs.");
    }

    internal static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    internal static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    internal static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    internal static long I64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt64LittleEndian(data[offset..]);
}

/// <summary>
/// Validates one MFT record in place (applying update-sequence fixups) and walks its attributes without allocating.
/// The bulk scan and the $MFT bootstrap share these checks, so both reject the same records with the same messages.
/// </summary>
internal ref struct NtfsRecordReader
{
    /// <summary>Buffer size that fits any decoded FILE_NAME (at most 255 UTF-16 units).</summary>
    internal const int FileNameChars = 512;
    private static readonly SearchValues<char> UnsafeNameChars = SearchValues.Create("\\/\0:");
    private readonly Span<byte> _data;
    private readonly int _used;
    private int _offset;

    internal NtfsRecordReader(Span<byte> data, long number, int sectorBytes)
    {
        if (data.Length < 48) throw new InvalidDataException("Truncated MFT record.");
        if (data.IndexOfAnyExcept((byte)0) < 0) return;
        if (!data[..4].SequenceEqual("FILE"u8)) throw new InvalidDataException("Invalid MFT record signature.");
        if ((U16(data, 22) & 1) == 0) return;

        int usaOffset = U16(data, 4), usaCount = U16(data, 6);
        // NTFS multi-sector protection can use 512-byte strides even on a 4Kn volume.
        int stride = usaCount > 1 ? data.Length / (usaCount - 1) : 0;
        if (sectorBytes < 512 || usaCount < 2 || data.Length % (usaCount - 1) != 0
            || (stride != 512 && stride != sectorBytes)
            || usaOffset < 8 || usaOffset + usaCount * 2 > data.Length || usaOffset + usaCount * 2 > U16(data, 20))
            throw new InvalidDataException("Invalid MFT update-sequence array.");
        ushort sequence = U16(data, usaOffset);
        for (int i = 1; i < usaCount; i++)
        {
            int trailer = i * stride - 2;
            if (U16(data, trailer) != sequence)
                throw new InvalidDataException("Torn MFT record (sector update-sequence mismatch); the volume may have changed during scanning.");
            data.Slice(usaOffset + i * 2, 2).CopyTo(data.Slice(trailer, 2));
        }
        if (usaOffset >= 48 && U32(data, 44) != unchecked((uint)number))
            throw new InvalidDataException("MFT record identity does not match its stream position.");

        int used = checked((int)U32(data, 24)), offset = U16(data, 20);
        if (used > data.Length || used < 48 || offset < 48 || offset % 8 != 0 || offset >= used)
            throw new InvalidDataException("Invalid MFT attribute bounds.");
        _data = data;
        _used = used;
        _offset = offset;
        InUse = true;
        Reference = (ulong)number | ((ulong)U16(data, 16) << 48);
        BaseReference = U64(data, 32);
        IsDirectory = (U16(data, 22) & 2) != 0;
    }

    /// <summary>False for an all-zero or not-in-use record, which has no attributes to read.</summary>
    internal bool InUse { get; }
    internal ulong Reference { get; }
    internal ulong BaseReference { get; }
    internal bool IsDirectory { get; }
    /// <summary>Reparse evidence seen so far: a FILE_NAME or STANDARD_INFORMATION flag, or a REPARSE_POINT attribute.</summary>
    internal bool IsReparse { get; private set; }

    // The attribute most recently accepted by MoveNext.
    internal uint Type { get; private set; }
    internal Span<byte> Attribute { get; private set; }
    internal bool Nonresident { get; private set; }
    internal ReadOnlySpan<byte> AttributeName { get; private set; }
    internal long LowestVcn { get; private set; }
    internal long HighestVcn { get; private set; }
    internal int RunOffset { get; private set; }
    /// <summary>Declared data size when nonresident; value length when resident.</summary>
    internal long Size { get; private set; }
    internal ReadOnlySpan<byte> Value { get; private set; }
    /// <summary>True for a resident FILE_NAME, whose name MoveNext decoded into its buffer.</summary>
    internal bool IsFileName { get; private set; }
    internal ulong FileNameParent { get; private set; }
    internal byte FileNameNamespace { get; private set; }
    internal int FileNameLength { get; private set; }

    /// <summary>Validates the next attribute and returns false at the end marker.</summary>
    internal bool MoveNext(scoped Span<char> fileName)
    {
        int offset = _offset;
        if (offset > _used - 4) throw new InvalidDataException("Missing MFT attribute terminator.");
        uint type = U32(_data, offset);
        if (type == uint.MaxValue) return false;
        if (offset > _used - 16) throw new InvalidDataException("Truncated MFT attribute header.");
        int length = checked((int)U32(_data, offset + 4));
        if (length < 24 || length % 8 != 0 || length > _used - offset)
            throw new InvalidDataException("Invalid MFT attribute length.");
        var attr = _data.Slice(offset, length);
        bool nonresident = attr[8] != 0;
        if (attr[8] > 1 || (nonresident && length < 64))
            throw new InvalidDataException("Invalid nonresident MFT attribute.");
        int nameLength = attr[9] * 2, nameOffset = U16(attr, 10);
        if (nameLength > 0 && (nameOffset < (nonresident ? 64 : 24) || nameOffset > length - nameLength))
            throw new InvalidDataException("Invalid attribute name.");
        Type = type;
        Attribute = attr;
        Nonresident = nonresident;
        AttributeName = nameLength == 0 ? default : attr.Slice(nameOffset, nameLength);
        LowestVcn = HighestVcn = 0;
        RunOffset = 0;
        Value = default;
        IsFileName = false;
        if (nonresident)
        {
            long lowestVcn = I64(attr, 16), highestVcn = I64(attr, 24), size = I64(attr, 48);
            int runOffset = U16(attr, 32);
            if (lowestVcn < 0 || size < 0 || runOffset < 64 || runOffset >= length)
                throw new InvalidDataException("Invalid nonresident stream bounds.");
            LowestVcn = lowestVcn;
            HighestVcn = highestVcn;
            RunOffset = runOffset;
            Size = size;
        }
        else
        {
            int valueLength = checked((int)U32(attr, 16)), valueOffset = U16(attr, 20);
            if (valueOffset < 24 || valueLength > length - valueOffset)
                throw new InvalidDataException("Invalid resident attribute value.");
            var resident = attr.Slice(valueOffset, valueLength);
            Value = resident;
            Size = valueLength;
            if (type == 0x30)
            {
                if (valueLength < 66 || resident[64] == 0 || resident[65] > 3 || 66 + resident[64] * 2 > valueLength)
                    throw new InvalidDataException("Invalid FILE_NAME attribute.");
                // Decode exactly as before (lone surrogates become U+FFFD) so paths and name order stay unchanged.
                var name = fileName[..Encoding.Unicode.GetChars(resident.Slice(66, resident[64] * 2), fileName)];
                if (name is not "." && (name.IndexOfAny(UnsafeNameChars) >= 0 || name is ".."))
                    throw new InvalidDataException("Unsafe FILE_NAME component.");
                IsFileName = true;
                FileNameParent = U64(resident, 0);
                FileNameNamespace = resident[65];
                FileNameLength = name.Length;
                IsReparse |= (U32(resident, 56) & 0x400) != 0;
            }
            if (type == 0x10)
            {
                if (valueLength < 36) throw new InvalidDataException("Truncated STANDARD_INFORMATION.");
                IsReparse |= (U32(resident, 32) & 0x400) != 0;
            }
        }
        IsReparse |= type == 0xC0;
        _offset = offset + length;
        return true;
    }
}
