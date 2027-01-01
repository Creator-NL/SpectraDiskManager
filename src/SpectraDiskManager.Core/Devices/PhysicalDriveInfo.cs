using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Smart;

namespace SpectraDiskManager.Core.Devices;

/// <summary>Values mirror the Win32 STORAGE_BUS_TYPE enumeration; <see cref="ImageFile"/> is our own.</summary>
public enum StorageBusType
{
    Unknown = 0,
    Scsi = 1,
    Atapi = 2,
    Ata = 3,
    Ieee1394 = 4,
    Ssa = 5,
    Fibre = 6,
    Usb = 7,
    Raid = 8,
    IScsi = 9,
    Sas = 10,
    Sata = 11,
    Sd = 12,
    Mmc = 13,
    Virtual = 14,
    FileBackedVirtual = 15,
    Spaces = 16,
    Nvme = 17,
    Scm = 18,
    Ufs = 19,
    ImageFile = 100,
}

public enum MediaKind
{
    Unknown,
    Hdd,
    Ssd,
    Removable,
    NoMedia,
    ImageFile,
}

public sealed record PhysicalDriveInfo
{
    /// <summary>Physical drive number (N in <c>\\.\PhysicalDriveN</c>); -1 for image files.</summary>
    public required int Index { get; init; }

    public required string DevicePath { get; init; }

    public string Vendor { get; init; } = string.Empty;

    public string Model { get; init; } = string.Empty;

    public string SerialNumber { get; init; } = string.Empty;

    public string Firmware { get; init; } = string.Empty;

    public StorageBusType BusType { get; init; }

    public MediaKind MediaKind { get; init; }

    public bool IsRemovable { get; init; }

    public bool HasMedia { get; init; } = true;

    public long SizeBytes { get; init; }

    public int LogicalSectorSize { get; init; } = 512;

    public int PhysicalSectorSize { get; init; } = 512;

    public IReadOnlyList<string> VolumeLetters { get; init; } = [];

    public bool IsSystemDisk { get; init; }

    public string? Error { get; init; }

    public bool IsUsb => BusType == StorageBusType.Usb;

    public bool IsImageFile => BusType == StorageBusType.ImageFile;

    public long SectorCount => LogicalSectorSize > 0 ? SizeBytes / LogicalSectorSize : 0;

    public string DisplayName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Model))
                return DevicePath;
            if (string.IsNullOrWhiteSpace(Vendor) || Model.StartsWith(Vendor, StringComparison.OrdinalIgnoreCase))
                return Model;
            return $"{Vendor} {Model}";
        }
    }

    public string BusLabel => BusType switch
    {
        StorageBusType.Usb => "USB",
        StorageBusType.Nvme => "NVMe",
        StorageBusType.Sata => "SATA",
        StorageBusType.Ata => "ATA",
        StorageBusType.Atapi => "ATAPI",
        StorageBusType.Scsi => "SCSI",
        StorageBusType.Sas => "SAS",
        StorageBusType.Raid => "RAID",
        StorageBusType.Sd => "SD",
        StorageBusType.Mmc => "MMC",
        StorageBusType.Virtual or StorageBusType.FileBackedVirtual => "VIRTUAL",
        StorageBusType.Spaces => "SPACES",
        StorageBusType.ImageFile => "IMAGE",
        _ => BusType.ToString().ToUpperInvariant(),
    };
}

/// <summary>Enumerates physical drives (internal, USB, card readers).</summary>
public interface IDriveEnumerator
{
    IReadOnlyList<PhysicalDriveInfo> EnumerateDrives();
}

/// <summary>Reads S.M.A.R.T. / NVMe health data without issuing any command that modifies the drive.</summary>
public interface ISmartReader
{
    SmartReport ReadSmart(PhysicalDriveInfo drive);
}

/// <summary>Opens physical drives as strictly read-only block devices.</summary>
public interface IRawDiskProvider
{
    IBlockDevice OpenPhysicalDrive(int index);
}

/// <summary>Maps file-system paths back to the physical disk that hosts them.</summary>
public interface IVolumeLocator
{
    /// <summary>Returns the physical drive numbers backing the volume that contains <paramref name="path"/>.</summary>
    IReadOnlyList<int> GetPhysicalDrivesForPath(string path);
}
