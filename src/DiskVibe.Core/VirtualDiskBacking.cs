using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskVibe.Core;

public sealed record VirtualDiskBacking(IReadOnlyList<int> DiskNumbers, string? Error);

/// <summary>Resolves local VHD host volumes to disk numbers without guessing from concurrent activity.</summary>
public static class VirtualDiskBackingProbe
{
    public static VirtualDiskBacking Probe(string root)
    {
        if (!OperatingSystem.IsWindows() || root.Length < 2 || root[1] != ':')
            return new([], "Backing disk lookup requires a local Windows volume.");
        using var volume = Open(@"\\.\" + root[..2]);
        if (volume.IsInvalid) return Failure(Marshal.GetLastWin32Error());
        int size = 4096;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, 2);
            uint status = GetStorageDependencyInformation(volume, 1, size, buffer, out int needed);
            if (status == 122 && needed > size && needed <= 1024 * 1024)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                size = needed;
                buffer = Marshal.AllocHGlobal(size);
                Marshal.WriteInt32(buffer, 2);
                status = GetStorageDependencyInformation(volume, 1, size, buffer, out needed);
            }
            if (status != 0) return Failure((int)status);
            int count = Marshal.ReadInt32(buffer, 4), entrySize = Marshal.SizeOf<Dependency>();
            if (count < 0 || count > (size - 8) / entrySize)
                return new([], "Windows returned invalid storage dependency information.");
            var disks = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<Dependency>(IntPtr.Add(buffer, 8 + i * entrySize));
                string? host = Marshal.PtrToStringUni(entry.HostVolumeName);
                if (string.IsNullOrEmpty(host)) continue;
                using var handle = Open(host.TrimEnd('\\'));
                if (handle.IsInvalid) return new(disks.Order().ToArray(), new Win32Exception(Marshal.GetLastWin32Error()).Message);
                // VOLUME_DISK_EXTENTS: count, alignment padding, then 24-byte DISK_EXTENT entries.
                byte[] extents = new byte[4096];
                if (!DeviceIoControl(handle, 0x00560000, IntPtr.Zero, 0, extents, extents.Length, out int returned, IntPtr.Zero))
                    return new(disks.Order().ToArray(), new Win32Exception(Marshal.GetLastWin32Error()).Message);
                int extentCount = BitConverter.ToInt32(extents, 0);
                if (returned < 8 || extentCount < 0 || extentCount > (returned - 8) / 24)
                    return new(disks.Order().ToArray(), "Windows returned invalid host-volume disk extents.");
                for (int j = 0; j < extentCount; j++) disks.Add(BitConverter.ToInt32(extents, 8 + j * 24));
            }
            return new(disks.Order().ToArray(), disks.Count == 0
                ? "Windows did not identify a local backing disk. A guest VM's host disk may not be visible on this PC." : null);
        }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
    }

    private static VirtualDiskBacking Failure(int status) => new([], new Win32Exception(status).Message);
    private static SafeFileHandle Open(string name) => CreateFile(name, 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private struct Dependency
    {
        public uint Flags, ProviderFlags, DeviceId;
        public Guid VendorId;
        public uint AncestorLevel;
        public IntPtr DeviceName, HostVolumeName, DependentVolumeName, RelativePath;
    }

    [DllImport("virtdisk.dll")]
    private static extern uint GetStorageDependencyInformation(SafeFileHandle handle, uint flags, int size, IntPtr info, out int used);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
