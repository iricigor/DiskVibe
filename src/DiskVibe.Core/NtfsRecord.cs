using System.Buffers.Binary;
using System.Text;

namespace DiskVibe.Core;

internal sealed record NtfsName(ulong Parent, string Name, byte Namespace);
internal sealed record NtfsRun(long Vcn, long Clusters, long Lcn);
internal sealed record NtfsAttribute(uint Type, string Name, long LowestVcn, long DataSize,
    byte[]? ResidentValue, IReadOnlyList<NtfsRun> Runs);
internal sealed record NtfsRecord(ulong Reference, ulong BaseReference, bool IsDirectory, bool IsReparse,
    IReadOnlyList<NtfsName> Names, IReadOnlyList<NtfsAttribute> Attributes)
{
    internal const ulong NumberMask = 0x0000FFFFFFFFFFFF;
    internal static ulong Number(ulong reference) => reference & NumberMask;

    internal static NtfsRecord? Parse(Span<byte> data, long number, int sectorBytes, bool readMappings = false)
    {
        if (data.Length < 48) throw new InvalidDataException("Truncated MFT record.");
        if (data.IndexOfAnyExcept((byte)0) < 0) return null;
        if (!data[..4].SequenceEqual("FILE"u8)) throw new InvalidDataException("Invalid MFT record signature.");
        if ((U16(data, 22) & 1) == 0) return null;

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
        var attributes = new List<NtfsAttribute>();
        var names = new List<NtfsName>();
        bool reparse = false, terminated = false;
        while (offset <= used - 4)
        {
            uint type = U32(data, offset);
            if (type == uint.MaxValue) { terminated = true; break; }
            if (offset > used - 16) throw new InvalidDataException("Truncated MFT attribute header.");
            int length = checked((int)U32(data, offset + 4));
            if (length < 24 || length % 8 != 0 || length > used - offset)
                throw new InvalidDataException("Invalid MFT attribute length.");
            var attr = data.Slice(offset, length);
            bool nonresident = attr[8] != 0;
            if (attr[8] > 1 || (nonresident && length < 64))
                throw new InvalidDataException("Invalid nonresident MFT attribute.");
            int nameLength = attr[9] * 2, nameOffset = U16(attr, 10);
            if (nameLength > 0 && (nameOffset < (nonresident ? 64 : 24) || nameOffset > length - nameLength))
                throw new InvalidDataException("Invalid attribute name.");
            string attributeName = nameLength == 0 ? "" : Encoding.Unicode.GetString(attr.Slice(nameOffset, nameLength));
            byte[]? value = null;
            long lowestVcn = 0, size;
            IReadOnlyList<NtfsRun> runs = [];
            if (nonresident)
            {
                lowestVcn = I64(attr, 16);
                long highestVcn = I64(attr, 24);
                size = I64(attr, 48);
                int runOffset = U16(attr, 32);
                if (lowestVcn < 0 || size < 0 || runOffset < 64 || runOffset >= length)
                    throw new InvalidDataException("Invalid nonresident stream bounds.");
                // Only streams needed for sizing or $MFT bootstrap need their mapping pairs decoded.
                if (readMappings && attributeName.Length == 0 && type is 0x80 or 0x20)
                {
                    runs = ParseRuns(attr[runOffset..], lowestVcn);
                    if (runs.Count == 0 || checked(runs[^1].Vcn + runs[^1].Clusters - 1) != highestVcn)
                        throw new InvalidDataException("Mapping pairs do not cover the declared VCN range.");
                }
            }
            else
            {
                int valueLength = checked((int)U32(attr, 16)), valueOffset = U16(attr, 20);
                if (valueOffset < 24 || valueLength > length - valueOffset)
                    throw new InvalidDataException("Invalid resident attribute value.");
                var resident = attr.Slice(valueOffset, valueLength);
                if (readMappings && type == 0x20) value = resident.ToArray();
                size = valueLength;
                if (type == 0x30)
                {
                    if (valueLength < 66 || resident[64] == 0 || resident[65] > 3 || 66 + resident[64] * 2 > valueLength)
                        throw new InvalidDataException("Invalid FILE_NAME attribute.");
                    string name = Encoding.Unicode.GetString(resident.Slice(66, resident[64] * 2));
                    if (name is not "." && (name.IndexOfAny(['\\', '/', '\0', ':']) >= 0 || name is ".."))
                        throw new InvalidDataException("Unsafe FILE_NAME component.");
                    names.Add(new(U64(resident, 0), name, resident[65]));
                    reparse |= (U32(resident, 56) & 0x400) != 0;
                }
                if (type == 0x10)
                {
                    if (valueLength < 36) throw new InvalidDataException("Truncated STANDARD_INFORMATION.");
                    reparse |= (U32(resident, 32) & 0x400) != 0;
                }
            }
            reparse |= type == 0xC0;
            // Do not retain user stream contents or irrelevant filesystem attributes.
            if ((type == 0x80 && attributeName.Length == 0 && lowestVcn == 0)
                || (readMappings && type is 0x80 or 0x20))
                attributes.Add(new(type, attributeName, lowestVcn, size, type == 0x20 ? value : null, runs));
            offset += length;
        }
        if (!terminated) throw new InvalidDataException("Missing MFT attribute terminator.");
        return new((ulong)number | ((ulong)U16(data, 16) << 48), U64(data, 32),
            (U16(data, 22) & 2) != 0, reparse, names, attributes);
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
