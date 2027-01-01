using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;

namespace SpectraDiskManager.Repair.Safety;

/// <summary>
/// Hard safety interlocks for all Phase 3 mutating operations.
/// Unconditionally refuses any write to the OS system disk or raw device paths.
/// </summary>
public static class RepairSafetyGuard
{
    public static void EnsureNotSystemDisk(PhysicalDriveInfo drive, IVolumeLocator? locator = null)
    {
        ArgumentNullException.ThrowIfNull(drive);
        if (drive.IsImageFile)
            return;

        if (drive.IsSystemDisk)
            throw new InvalidOperationException($"SAFETY BLOCK: PhysicalDrive{drive.Index} ({drive.DisplayName}) is marked as the OS System Disk. Write operations on the system disk are permanently disabled.");

        if (locator is not null && drive.Index >= 0)
        {
            var sysDrives = locator.GetPhysicalDrivesForPath(Environment.SystemDirectory);
            if (sysDrives.Contains(drive.Index))
                throw new InvalidOperationException($"SAFETY BLOCK: PhysicalDrive{drive.Index} hosts the active Windows system directory ({Environment.SystemDirectory}). Write operations are permanently disabled.");

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(winDir) && locator.GetPhysicalDrivesForPath(winDir).Contains(drive.Index))
                throw new InvalidOperationException($"SAFETY BLOCK: PhysicalDrive{drive.Index} hosts Windows ({winDir}). Write operations are permanently disabled.");
        }
    }

    public static string RequiredConfirmationPhrase(PhysicalDriveInfo drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        return drive.IsImageFile
            ? "WRITE IMAGE"
            : string.Create(CultureInfo.InvariantCulture, $"WRITE DISK {drive.Index}");
    }
}

public sealed record MetadataBackupSector(long Lba, byte[] Data);

/// <summary>
/// Binary pre-write metadata backup format (magic + CRC-32) written before every partition-table repair
/// so any sector write can be rolled back byte-for-byte.
/// </summary>
public static class MetadataBackup
{
    private static ReadOnlySpan<byte> Magic => "SPDMBK01"u8;

    public static string Save(string directory, string label, int sectorSize, IReadOnlyList<MetadataBackupSector> sectors)
    {
        string safeDir = DevicePathGuard.EnsureSafeOutputPath(directory);
        Directory.CreateDirectory(safeDir);
        string cleanLabel = Sanitize(label);
        string fileName = string.Create(CultureInfo.InvariantCulture, $"{cleanLabel}_{DateTime.Now:yyyyMMdd_HHmmss}.bak");
        string fullPath = Path.Combine(safeDir, fileName);

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(Magic);
            bw.Write(sectorSize);
            bw.Write(sectors.Count);
            foreach (var s in sectors)
            {
                bw.Write(s.Lba);
                bw.Write(s.Data.Length);
                bw.Write(s.Data);
            }
        }

        byte[] payload = ms.ToArray();
        uint crc = Crc32.Compute(payload);
        var final = new byte[payload.Length + 4];
        payload.CopyTo(final, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(final.AsSpan(payload.Length), crc);
        File.WriteAllBytes(fullPath, final);
        return fullPath;
    }

    public static (int SectorSize, IReadOnlyList<MetadataBackupSector> Sectors) Load(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length < 20 || !raw.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("Not a valid SpectraDiskManager metadata backup (.bak) file.");

        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(raw.Length - 4));
        uint actualCrc = Crc32.Compute(raw.AsSpan(0, raw.Length - 4));
        if (expectedCrc != actualCrc)
            throw new InvalidDataException("Metadata backup file failed its CRC-32 integrity check and will not be applied.");

        using var ms = new MemoryStream(raw, 8, raw.Length - 12, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);
        int sectorSize = br.ReadInt32();
        BlockDeviceGuard.ValidateSectorSize(sectorSize);
        int count = br.ReadInt32();
        if (count is <= 0 or > 4096)
            throw new InvalidDataException("Invalid sector count in metadata backup.");

        var list = new List<MetadataBackupSector>(count);
        for (int i = 0; i < count; i++)
        {
            long lba = br.ReadInt64();
            int len = br.ReadInt32();
            if (lba < 0 || len <= 0 || len % sectorSize != 0)
                throw new InvalidDataException("Corrupt sector entry in metadata backup.");
            byte[] data = br.ReadBytes(len);
            if (data.Length != len)
                throw new InvalidDataException("Truncated metadata backup file.");
            list.Add(new MetadataBackupSector(lba, data));
        }

        return (sectorSize, list);
    }

    private static string Sanitize(string text)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            sb.Append(Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c) ? '_' : c);
        return sb.Length == 0 ? "disk_backup" : sb.ToString();
    }
}
