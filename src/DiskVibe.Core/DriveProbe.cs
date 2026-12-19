using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskVibe.Core;

public enum DriveMedia { Unknown, Hdd, Ssd, Nvme, Usb, SdCard, Virtual, Network, Optical, Ram }

/// <summary>Reads storage traits for drive icons and labels. Uses zero-access volume handles, so no elevation is needed.</summary>
public static class DriveProbe
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint FsctlQueryPersistentVolumeState = 0x00090238;
    private const uint DevVolumeFlag = 0x00002000;
    // Hypervisors present guest disks on ordinary SCSI, SATA or NVMe buses, so only their identity reveals them: Hyper-V and
    // Azure "Msft Virtual Disk", "VMware Virtual disk", "VBOX HARDDISK", "QEMU HARDDISK", "Red Hat VirtIO" and Xen "PVDISK".
    private static readonly string[] VirtualDiskMarkers = ["Virtual", "VBOX", "QEMU", "VirtIO", "PVDISK"];

    public static (DriveMedia Media, bool IsDevDrive) Probe(string root, DriveType type)
    {
        switch (type)
        {
            case DriveType.Network: return (DriveMedia.Network, false);
            case DriveType.CDRom: return (DriveMedia.Optical, false);
            case DriveType.Ram: return (DriveMedia.Ram, false);
        }
        var fallback = type == DriveType.Removable ? DriveMedia.Usb : DriveMedia.Unknown;
        if (!OperatingSystem.IsWindows() || root.Length < 2 || root[1] != ':' || !char.IsAsciiLetter(root[0])) return (fallback, false);
        // Zero desired access: queries device metadata without reading the volume or requiring administrator rights.
        using var handle = CreateFile(@"\\.\" + root[..2], 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return (fallback, false);
        var media = QueryMedia(handle);
        return (media == DriveMedia.Unknown ? fallback : media, QueryDevDrive(handle));
    }

    private static DriveMedia QueryMedia(SafeFileHandle handle)
    {
        // STORAGE_PROPERTY_QUERY: PropertyId 0 = StorageDeviceProperty, QueryType 0 = PropertyStandardQuery.
        byte[] query = new byte[12], output = new byte[1024];
        if (DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out int returned, IntPtr.Zero)
            && Classify(output.AsSpan(0, returned)) is var device and not DriveMedia.Unknown)
            return device;
        BitConverter.GetBytes(7).CopyTo(query, 0); // StorageDeviceSeekPenaltyProperty
        if (DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out returned, IntPtr.Zero) && returned >= 9)
            return output[8] != 0 ? DriveMedia.Hdd : DriveMedia.Ssd;
        return DriveMedia.Unknown;
    }

    /// <summary>
    /// Classifies a STORAGE_DEVICE_DESCRIPTOR by its vendor/product identity, then its bus. Unknown means the device
    /// alone does not decide, so the seek penalty separates hard disks from SSDs.
    /// </summary>
    internal static DriveMedia Classify(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < 32) return DriveMedia.Unknown;
        string identity = $"{ReadString(descriptor, 12)} {ReadString(descriptor, 16)}"; // VendorIdOffset, ProductIdOffset
        if (VirtualDiskMarkers.Any(marker => identity.Contains(marker, StringComparison.OrdinalIgnoreCase))) return DriveMedia.Virtual;
        return BinaryPrimitives.ReadUInt32LittleEndian(descriptor[28..]) switch // BusType
        {
            0x11 => DriveMedia.Nvme,
            0x07 => DriveMedia.Usb,
            0x0C or 0x0D => DriveMedia.SdCard,
            0x0E or 0x0F => DriveMedia.Virtual,
            _ => DriveMedia.Unknown
        };
    }

    private static string ReadString(ReadOnlySpan<byte> descriptor, int offsetField)
    {
        int offset = BinaryPrimitives.ReadInt32LittleEndian(descriptor[offsetField..]);
        if (offset <= 0 || offset >= descriptor.Length) return "";
        var text = descriptor[offset..];
        int end = text.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? text : text[..end]).Trim();
    }

    private static bool QueryDevDrive(SafeFileHandle handle)
    {
        // FILE_FS_PERSISTENT_VOLUME_INFORMATION { VolumeFlags, FlagMask, Version = 1, Reserved }.
        byte[] input = new byte[16], output = new byte[16];
        BitConverter.GetBytes(DevVolumeFlag).CopyTo(input, 4);
        BitConverter.GetBytes(1).CopyTo(input, 8);
        return DeviceIoControl(handle, FsctlQueryPersistentVolumeState, input, input.Length, output, output.Length, out int returned, IntPtr.Zero)
            && returned >= 4 && (BitConverter.ToUInt32(output, 0) & DevVolumeFlag) != 0;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
