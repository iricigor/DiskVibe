using System.Buffers.Binary;
using System.Text;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class DriveProbeTests
{
    [Theory]
    // Mounted VHD/VHDX, as on the host, and hypervisor guest disks, which report ordinary buses (even NVMe).
    [InlineData(0x0Fu, "Msft    ", "Virtual Disk    ", DriveMedia.Virtual)]
    [InlineData(0x01u, "Msft    ", "Virtual Disk    ", DriveMedia.Virtual)]
    [InlineData(0x11u, null, "VMware Virtual NVMe Disk", DriveMedia.Virtual)]
    [InlineData(0x0Bu, null, "VBOX HARDDISK", DriveMedia.Virtual)]
    [InlineData(0x01u, "QEMU    ", "QEMU HARDDISK   ", DriveMedia.Virtual)]
    [InlineData(0x01u, "Red Hat ", "VirtIO          ", DriveMedia.Virtual)]
    [InlineData(0x11u, null, "Samsung SSD 980 PRO 1TB", DriveMedia.Nvme)]
    [InlineData(0x07u, "SanDisk ", "Ultra           ", DriveMedia.Usb)]
    // SATA disks are left to the seek-penalty query, which separates hard disks from SSDs.
    [InlineData(0x0Bu, null, "ST1000DM010-2EP102", DriveMedia.Unknown)]
    [InlineData(0x0Bu, null, "Apacer AS350 512GB", DriveMedia.Unknown)]
    public void DeviceIdentityAndBusClassifyStorage(uint bus, string? vendor, string? product, DriveMedia expected)
        => Assert.Equal(expected, DriveProbe.Classify(Descriptor(bus, vendor, product)));

    [Fact]
    public void MalformedDescriptorsAreReadWithinBounds()
    {
        Assert.Equal(DriveMedia.Unknown, DriveProbe.Classify(new byte[31]));
        var outOfRange = Descriptor(0x11, null, null);
        BinaryPrimitives.WriteInt32LittleEndian(outOfRange.AsSpan(16), 4096);
        Assert.Equal(DriveMedia.Nvme, DriveProbe.Classify(outOfRange));
        var unterminated = Descriptor(0x0B, null, "Virtual Disk");
        Assert.Equal(DriveMedia.Virtual, DriveProbe.Classify(unterminated.AsSpan(0, unterminated.Length - 1)));
    }

    /// <summary>A STORAGE_DEVICE_DESCRIPTOR: vendor and product offsets at 12 and 16, BusType at 28, strings after the header.</summary>
    private static byte[] Descriptor(uint bus, string? vendor, string? product)
    {
        var bytes = new byte[128];
        int next = 36;
        foreach (var (field, text) in new[] { (12, vendor), (16, product) })
        {
            if (text is null) continue;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(field), next);
            next += Encoding.ASCII.GetBytes(text, bytes.AsSpan(next)) + 1;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), bus);
        return bytes[..next];
    }
}
