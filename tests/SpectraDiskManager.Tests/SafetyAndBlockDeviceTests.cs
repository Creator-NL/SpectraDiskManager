using System.Reflection;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Platform.Windows.Interop;

namespace SpectraDiskManager.Tests;

public sealed class SafetyAndBlockDeviceTests
{
    [Fact]
    public void IBlockDevice_ExposesNoWriteMembers()
    {
        var members = typeof(IBlockDevice).GetMembers(BindingFlags.Public | BindingFlags.Instance);
        Assert.DoesNotContain(members, m => m.Name.Contains("Write", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, m => m.Name.Contains("SetLength", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, m => m.Name.Contains("Format", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NativeMethods_HasNoWriteImportsOrMutatingIoctls()
    {
        var type = typeof(NativeMethods);
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.DoesNotContain(methods, m => m.Name.Contains("Write", StringComparison.OrdinalIgnoreCase));

        var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.DoesNotContain(fields, f => f.Name.Contains("Write", StringComparison.OrdinalIgnoreCase) && !f.Name.Equals("FileShareWrite", StringComparison.Ordinal));

        // Allowlist every IOCTL constant in NativeMethods to guarantee no mutating IOCTL sneaks in.
        var allowedIoctls = new HashSet<uint>
        {
            0x002D1400, // IOCTL_STORAGE_QUERY_PROPERTY
            0x002D1080, // IOCTL_STORAGE_GET_DEVICE_NUMBER
            0x002D1100, // IOCTL_STORAGE_PREDICT_FAILURE
            0x002D0800, // IOCTL_STORAGE_CHECK_VERIFY2
            0x000700A0, // IOCTL_DISK_GET_DRIVE_GEOMETRY_EX
            0x0007405C, // IOCTL_DISK_GET_LENGTH_INFO
            0x00070024, // IOCTL_DISK_IS_WRITABLE (read-only Mode Sense WP query)
            0x00560000, // IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS
        };

        foreach (var f in fields.Where(f => f.Name.StartsWith("Ioctl", StringComparison.Ordinal)))
        {
            uint code = Assert.IsType<uint>(f.GetRawConstantValue());
            Assert.Contains(code, allowedIoctls);
        }
    }

    [Fact]
    public void BlockDeviceStream_IsStrictlyReadOnly_AndHandlesUnalignedAndBadSectors()
    {
        var raw = new byte[4096];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)(i & 0xFF);

        // Sector 2 (bytes 1024..1535) fails to read.
        using var dev = new SingleBadSectorDevice(raw, badOffset: 1024);
        using var stream = new BlockDeviceStream(dev, cacheSize: 2048);

        Assert.False(stream.CanWrite);
        Assert.Throws<NotSupportedException>(() => stream.Write([1, 2, 3], 0, 3));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(100));

        // Without ZeroFillOnError, reading across the bad sector throws IOException and records the error.
        var buf = new byte[600];
        stream.Position = 900;
        Assert.Throws<IOException>(() => stream.Read(buf));
        Assert.Equal(1, stream.ReadErrorCount);

        // With ZeroFillOnError, healthy neighbors remain intact and only sector 2 is zeroed.
        stream.ZeroFillOnError = true;
        stream.Position = 900;
        int n = stream.Read(buf);
        Assert.Equal(600, n);
        Assert.Equal(2, stream.ReadErrorCount);
        Assert.Equal(raw.AsSpan(900, 124).ToArray(), buf[..124]);
        Assert.All(buf[124..], b => Assert.Equal(0, b));

        // Sector 3 (bytes 1536..2047) in the same cache chunk is still intact.
        var tail = new byte[200];
        stream.Position = 1600;
        Assert.Equal(200, stream.Read(tail));
        Assert.Equal(raw.AsSpan(1600, 200).ToArray(), tail);
    }

    [Theory]
    [InlineData(@"\\.\PhysicalDrive0", true)]
    [InlineData(@"\\.\PHYSICALDRIVE12", true)]
    [InlineData(@"\\.\C:", true)]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-1234567890ab}\", true)]
    [InlineData(@"\\?\GLOBALROOT\Device\Harddisk0\DR0", true)]
    [InlineData("CON", true)]
    [InlineData("NUL", true)]
    [InlineData(@"C:\Recovery\disk0.img", false)]
    [InlineData(@"\\?\C:\Recovery\disk0.img", false)]
    public void DevicePathGuard_ClassifiesPaths(string path, bool expectedDevice)
    {
        Assert.Equal(expectedDevice, DevicePathGuard.LooksLikeDevicePath(path));
        if (expectedDevice)
            Assert.Throws<InvalidOperationException>(() => DevicePathGuard.EnsureSafeOutputPath(path));
        else
            Assert.NotEmpty(DevicePathGuard.EnsureSafeOutputPath(path));
    }

    [Fact]
    public void DevicePathGuard_ParsesPhysicalDriveIndex()
    {
        Assert.Equal(@"\\.\PhysicalDrive3", DevicePathGuard.PhysicalDrivePath(3));
        Assert.True(DevicePathGuard.TryParsePhysicalDrive(@"\\.\PhysicalDrive17", out int idx));
        Assert.Equal(17, idx);
        Assert.False(DevicePathGuard.TryParsePhysicalDrive(@"\\.\C:", out _));

        // Regression test: Path.GetFileName(@"\\.\PhysicalDrive1") returns "" on Windows,
        // and Path.GetFileName(@"E:\Images\disk0.img") does not split '\' on Linux; SafeDisplayFileName handles both!
        Assert.Equal("PhysicalDrive1", DevicePathGuard.SafeDisplayFileName(@"\\.\PhysicalDrive1"));
        Assert.Equal("disk0.img", DevicePathGuard.SafeDisplayFileName(@"E:\Images\disk0.img"));
        Assert.Equal("disk0.img", DevicePathGuard.SafeDisplayFileName("/mnt/recovery/disk0.img"));
        Assert.Equal("disk", DevicePathGuard.SafeDisplayFileName(@"E:\"));
        Assert.True(DevicePathGuard.LooksLikeDevicePath(@"C:\Recovery\CON.txt"));
    }

    private sealed class SingleBadSectorDevice(byte[] data, long badOffset) : IBlockDevice
    {
        public string Name => "faulty";

        public long Length => data.Length;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            if (badOffset >= offset && badOffset < offset + buffer.Length)
                return BlockReadResult.Fail(23, "Data error (cyclic redundancy check).");
            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            return BlockReadResult.Ok(buffer.Length);
        }

        public void Dispose()
        {
        }
    }
}
