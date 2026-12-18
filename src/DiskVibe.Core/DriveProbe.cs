using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskVibe.Core;

public enum DriveMedia { Unknown, Hdd, Ssd, Nvme, Usb, SdCard, Virtual, Network, Optical, Ram }

/// <summary>Reads storage traits for drive icons and labels. Uses zero-access volume handles, so no elevation is needed.</summary>
public static class DriveProbe
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint FsctlQueryPersistentVolumeState = 0x00090238;
    private const uint DevVolumeFlag = 0x00002000;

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
        if (DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out int returned, IntPtr.Zero) && returned >= 32)
        {
            switch (BitConverter.ToUInt32(output, 28)) // STORAGE_DEVICE_DESCRIPTOR.BusType
            {
                case 0x11: return DriveMedia.Nvme;
                case 0x07: return DriveMedia.Usb;
                case 0x0C or 0x0D: return DriveMedia.SdCard;
                case 0x0E or 0x0F: return DriveMedia.Virtual;
            }
        }
        BitConverter.GetBytes(7).CopyTo(query, 0); // StorageDeviceSeekPenaltyProperty
        if (DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out returned, IntPtr.Zero) && returned >= 9)
            return output[8] != 0 ? DriveMedia.Hdd : DriveMedia.Ssd;
        return DriveMedia.Unknown;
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
