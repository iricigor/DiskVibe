using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskVibe.Core;

internal sealed record NtfsGeometry(int SectorBytes, int ClusterBytes, int RecordBytes, long MftBytes, long MftLcn, long VolumeBytes)
{
    internal void Validate()
    {
        static bool PowerOfTwo(int value) => value > 0 && (value & (value - 1)) == 0;
        if (!PowerOfTwo(SectorBytes) || SectorBytes is < 512 or > 65536
            || !PowerOfTwo(ClusterBytes) || ClusterBytes < SectorBytes || ClusterBytes > 2 * 1024 * 1024
            || !PowerOfTwo(RecordBytes) || RecordBytes < 512 || RecordBytes > 65536
            || MftBytes < RecordBytes * 6L || MftBytes % RecordBytes != 0
            || VolumeBytes <= 0 || MftBytes > VolumeBytes || MftLcn < 0
            || MftLcn > (VolumeBytes - RecordBytes) / ClusterBytes)
            throw new InvalidDataException("Unsupported or invalid NTFS volume geometry. Use Standard scan.");
    }
}

internal interface INtfsVolume : IDisposable
{
    NtfsGeometry Geometry { get; }
    ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct);
}

internal sealed class NtfsVolume : INtfsVolume
{
    private readonly SafeFileHandle _handle;
    public NtfsGeometry Geometry { get; }

    internal NtfsVolume(string root)
    {
        string device = @"\\.\" + root[..2];
        using var control = CreateFile(device, 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (control.IsInvalid) ThrowOpenError();
        byte[] output = new byte[96];
        if (!DeviceIoControl(control, 0x00090064, IntPtr.Zero, 0, output, output.Length, out int returned, IntPtr.Zero))
            throw new IOException("Cannot read NTFS geometry. Use Standard scan.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (returned < 96) throw new InvalidDataException("Truncated NTFS volume data.");
        try
        {
            Geometry = new(checked((int)NtfsRecord.U32(output, 40)), checked((int)NtfsRecord.U32(output, 44)),
                checked((int)NtfsRecord.U32(output, 48)), NtfsRecord.I64(output, 56), NtfsRecord.I64(output, 64),
                checked(NtfsRecord.I64(output, 8) * NtfsRecord.U32(output, 40)));
        }
        catch (OverflowException ex) { throw new InvalidDataException("Overflowing NTFS volume geometry.", ex); }
        Geometry.Validate();
        try
        {
            _handle = File.OpenHandle(device, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException("Cannot read the raw NTFS volume. Run as administrator or choose Standard scan.", ex);
        }
        catch (IOException ex) { throw new IOException("Cannot read the raw NTFS volume. Choose Standard scan.", ex); }
    }

    private static void ThrowOpenError()
    {
        int error = Marshal.GetLastWin32Error();
        string message = "Cannot open the volume for read-only MFT scanning. Run DiskVibe as administrator or choose Standard scan.";
        if (error == 5) throw new UnauthorizedAccessException(message, new Win32Exception(error));
        throw new IOException(message, new Win32Exception(error));
    }

    public async ValueTask ReadExactlyAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (offset < 0 || offset > Geometry.VolumeBytes - buffer.Length)
            throw new InvalidDataException("MFT mapping points outside the volume.");
        int sector = Geometry.SectorBytes;
        if (offset % sector != 0 || buffer.Length % sector != 0)
        {
            long alignedOffset = offset / sector * sector;
            int prefix = (int)(offset - alignedOffset);
            int length = checked((prefix + buffer.Length + sector - 1) / sector * sector);
            byte[] aligned = new byte[length];
            await ReadExactlyAsync(alignedOffset, aligned, ct).ConfigureAwait(false);
            aligned.AsMemory(prefix, buffer.Length).CopyTo(buffer);
            return;
        }
        while (!buffer.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int read = await RandomAccess.ReadAsync(_handle, buffer, offset, ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The volume ended during an MFT read.");
            offset += read;
            buffer = buffer[read..];
        }
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
