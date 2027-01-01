using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Platform.Windows.Interop;

namespace SpectraDiskManager.Platform.Windows;

/// <summary>
/// Enumerates <c>\\.\PhysicalDrive0..63</c> using query-only handles (zero access rights) and
/// FILE_ANY_ACCESS IOCTLs, so enumeration itself never needs read access to the media.
/// </summary>
public sealed class WindowsDriveEnumerator : IDriveEnumerator
{
    private const int MaxDrives = 64;

    private readonly WindowsVolumeLocator _volumes = new();

    public IReadOnlyList<PhysicalDriveInfo> EnumerateDrives()
    {
        var letters = _volumes.MapDriveLettersToDisks();
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";
        var drives = new List<PhysicalDriveInfo>();

        for (int i = 0; i < MaxDrives; i++)
        {
            string path = DevicePathGuard.PhysicalDrivePath(i);
            using var handle = NativeMethods.OpenDevice(path, NativeMethods.QueryAccess);
            if (handle.IsInvalid)
                continue;

            var myLetters = letters.Where(kv => kv.Value.Contains(i)).Select(kv => kv.Key).OrderBy(l => l, StringComparer.Ordinal).ToArray();
            drives.Add(Describe(handle, i, path, myLetters, myLetters.Contains(systemRoot, StringComparer.OrdinalIgnoreCase)));
        }

        return drives;
    }

    private static PhysicalDriveInfo Describe(SafeFileHandle handle, int index, string path, IReadOnlyList<string> letters, bool isSystem)
    {
        string vendor = string.Empty, model = string.Empty, firmware = string.Empty, serial = string.Empty;
        var bus = StorageBusType.Unknown;
        bool removable = false;
        string? error = null;

        var descriptor = new byte[1024];
        int got = NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageQueryProperty, NativeMethods.PropertyQuery(NativeMethods.StorageDeviceProperty), descriptor);
        if (got >= 36)
        {
            removable = descriptor[10] != 0;
            vendor = AnsiAt(descriptor, got, BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(12)));
            model = AnsiAt(descriptor, got, BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(16)));
            firmware = AnsiAt(descriptor, got, BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(20)));
            serial = AnsiAt(descriptor, got, BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(24)));
            bus = (StorageBusType)BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(28));
        }
        else if (got < 0)
        {
            error = "Device descriptor query failed: " + NativeMethods.Win32Message(-got);
        }

        int logical = 512, physical = 512;
        var alignment = new byte[32];
        if (NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageQueryProperty, NativeMethods.PropertyQuery(NativeMethods.StorageAccessAlignmentProperty), alignment) >= 28)
        {
            int l = BinaryPrimitives.ReadInt32LittleEndian(alignment.AsSpan(16));
            int p = BinaryPrimitives.ReadInt32LittleEndian(alignment.AsSpan(20));
            if (l is 512 or 1024 or 2048 or 4096) logical = l;
            if (p is >= 512 and <= 65536) physical = p;
        }

        bool? seekPenalty = null;
        var penalty = new byte[12];
        if (NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageQueryProperty, NativeMethods.PropertyQuery(NativeMethods.StorageDeviceSeekPenaltyProperty), penalty) >= 9)
            seekPenalty = penalty[8] != 0;

        long size = 0;
        bool hasMedia = true;
        var geometry = new byte[256];
        got = NativeMethods.Ioctl(handle, NativeMethods.IoctlDiskGetDriveGeometryEx, default, geometry);
        if (got >= 32)
        {
            size = BinaryPrimitives.ReadInt64LittleEndian(geometry.AsSpan(24));
            int bps = BinaryPrimitives.ReadInt32LittleEndian(geometry.AsSpan(20));
            if (bps is 512 or 1024 or 2048 or 4096)
                logical = bps;
            int mediaType = BinaryPrimitives.ReadInt32LittleEndian(geometry.AsSpan(8));
            removable |= mediaType == 11;
        }
        else
        {
            hasMedia = false;
            if (got < 0 && -got != NativeMethods.ErrorNotReady)
                error ??= "Geometry query failed: " + NativeMethods.Win32Message(-got);
        }

        if (size <= 0)
            hasMedia = false;

        var kind = !hasMedia ? MediaKind.NoMedia
            : removable ? MediaKind.Removable
            : seekPenalty == false || bus == StorageBusType.Nvme ? MediaKind.Ssd
            : seekPenalty == true ? MediaKind.Hdd
            : MediaKind.Unknown;

        return new PhysicalDriveInfo
        {
            Index = index,
            DevicePath = path,
            Vendor = vendor,
            Model = model,
            Firmware = firmware,
            SerialNumber = serial,
            BusType = bus,
            IsRemovable = removable,
            HasMedia = hasMedia,
            MediaKind = kind,
            SizeBytes = size,
            LogicalSectorSize = logical,
            PhysicalSectorSize = Math.Max(physical, logical),
            VolumeLetters = letters,
            IsSystemDisk = isSystem,
            Error = error,
        };
    }

    private static string AnsiAt(byte[] buffer, int valid, int offset)
    {
        if (offset <= 0 || offset >= valid)
            return string.Empty;
        int end = Array.IndexOf(buffer, (byte)0, offset, valid - offset);
        if (end < 0)
            end = valid;
        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }
}

/// <summary>Maps drive letters / paths to the physical disks backing them (IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS).</summary>
public sealed class WindowsVolumeLocator : IVolumeLocator
{
    public IReadOnlyDictionary<string, int[]> MapDriveLettersToDisks()
    {
        var map = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        uint mask = NativeMethods.GetLogicalDrives();
        for (int i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
                continue;
            string letter = ((char)('A' + i)) + ":";
            var disks = DisksForVolume(letter);
            if (disks.Length > 0)
                map[letter] = disks;
        }

        return map;
    }

    public IReadOnlyList<int> GetPhysicalDrivesForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return [];
        string? root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
            return [];
        return DisksForVolume(root[..2]);
    }

    private static int[] DisksForVolume(string letter)
    {
        using var handle = NativeMethods.OpenDevice(@"\\.\" + letter, NativeMethods.QueryAccess);
        if (handle.IsInvalid)
            return [];

        var buffer = new byte[8 + (24 * 32)];
        int got = NativeMethods.Ioctl(handle, NativeMethods.IoctlVolumeGetVolumeDiskExtents, default, buffer);
        if (got < 8)
            return [];
        int count = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        var disks = new List<int>();
        for (int e = 0; e < count && 8 + ((e + 1) * 24) <= got; e++)
            disks.Add(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(8 + (e * 24))));
        return disks.Distinct().ToArray();
    }
}
