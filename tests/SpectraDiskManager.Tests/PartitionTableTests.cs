using System.Buffers.Binary;
using System.Text;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Partitions;

namespace SpectraDiskManager.Tests;

public sealed class PartitionTableTests
{
    [Fact]
    public void PartitionTableReader_ReadsMbrPrimaryAndExtendedLogicalChain()
    {
        const int sector = 512;
        const int totalSectors = 16384; // 8 MiB
        var disk = new byte[totalSectors * sector];

        // MBR at LBA 0
        BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(440), 0xCAFEBABE);
        WriteMbrEntry(disk, 0, status: 0x80, type: 0x07, startLba: 2048, sectorCount: 4096); // Primary NTFS
        WriteMbrEntry(disk, 1, status: 0x00, type: 0x0F, startLba: 6144, sectorCount: 8192); // Extended container
        disk[510] = 0x55;
        disk[511] = 0xAA;

        // Place NTFS OEM signature at LBA 2048
        "NTFS    "u8.CopyTo(disk.AsSpan(2048 * sector + 3));

        // EBR 1 at LBA 6144 -> logical partition at +64 (LBA 6208, len 2048) + next EBR at +2112 (LBA 8256)
        int ebr1 = 6144 * sector;
        WriteMbrEntry(disk.AsSpan(ebr1), 0, 0x00, 0x0C, startLba: 64, sectorCount: 2048);
        WriteMbrEntry(disk.AsSpan(ebr1), 1, 0x00, 0x0F, startLba: 2112, sectorCount: 4096);
        disk[ebr1 + 510] = 0x55;
        disk[ebr1 + 511] = 0xAA;

        // Place FAT32 boot signature at LBA 6208
        int fat32Boot = 6208 * sector;
        "FAT32   "u8.CopyTo(disk.AsSpan(fat32Boot + 82));
        disk[fat32Boot + 510] = 0x55;
        disk[fat32Boot + 511] = 0xAA;

        // EBR 2 at LBA 8256 -> logical partition at +64 (LBA 8320, len 2048)
        int ebr2 = 8256 * sector;
        WriteMbrEntry(disk.AsSpan(ebr2), 0, 0x00, 0x07, startLba: 64, sectorCount: 2048);
        disk[ebr2 + 510] = 0x55;
        disk[ebr2 + 511] = 0xAA;
        "EXFAT   "u8.CopyTo(disk.AsSpan(8320 * sector + 3));

        using var ms = new MemoryStream(disk, writable: false);
        var layout = PartitionTableReader.Read(ms, sector);

        Assert.Equal(PartitionScheme.Mbr, layout.Scheme);
        Assert.Equal(0xCAFEBABEu, layout.MbrDiskSignature);
        Assert.Equal(4, layout.Partitions.Count); // P1 primary, P2 extended container, P5 logical FAT32, P6 logical exFAT

        var p1 = layout.Partitions.Single(p => p.Number == 1);
        Assert.True(p1.IsActive);
        Assert.Equal(FileSystemKind.Ntfs, p1.FileSystem);

        var p5 = layout.Partitions.Single(p => p.Number == 5);
        Assert.True(p5.IsLogical);
        Assert.Equal(6208, p5.StartLba);
        Assert.Equal(FileSystemKind.Fat32, p5.FileSystem);

        var p6 = layout.Partitions.Single(p => p.Number == 6);
        Assert.True(p6.IsLogical);
        Assert.Equal(8320, p6.StartLba);
        Assert.Equal(FileSystemKind.ExFat, p6.FileSystem);
    }

    [Fact]
    public void PartitionTableReader_ReadsValidGpt_AndRecoversFromBackupWhenPrimaryCorrupted()
    {
        const int sector = 512;
        const int totalSectors = 8192; // 4 MiB
        var disk = BuildGptDisk(totalSectors, sector, out Guid diskGuid, out Guid partGuid);

        // 1. Healthy primary & backup GPT.
        using (var ms = new MemoryStream(disk, writable: false))
        {
            var layout = PartitionTableReader.Read(ms, sector);
            Assert.Equal(PartitionScheme.Gpt, layout.Scheme);
            Assert.Equal(diskGuid, layout.DiskGuid);
            Assert.NotNull(layout.PrimaryGpt);
            Assert.True(layout.PrimaryGpt!.HeaderCrcValid);
            Assert.NotNull(layout.BackupGpt);
            Assert.True(layout.BackupGpt!.HeaderCrcValid);
            Assert.Single(layout.Partitions);
            Assert.Equal("SpectraData", layout.Partitions[0].Name);
            Assert.Equal(partGuid, layout.Partitions[0].UniqueGuid);
            Assert.Equal(FileSystemKind.Ntfs, layout.Partitions[0].FileSystem);
        }

        // 2. Corrupt primary GPT header at LBA 1 -> must recover from Backup GPT at last LBA!
        disk[sector + 16] ^= 0xFF;
        using (var ms = new MemoryStream(disk, writable: false))
        {
            var recovered = PartitionTableReader.Read(ms, sector);
            Assert.Equal(PartitionScheme.Gpt, recovered.Scheme);
            Assert.Single(recovered.Partitions);
            Assert.Equal("SpectraData", recovered.Partitions[0].Name);
            Assert.Contains(recovered.Notes, n => n.Contains("BACKUP GPT", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void PartitionTableReader_DetectsSuperFloppyWithoutPartitionTable()
    {
        var disk = new byte[4096 * 512];
        "EXFAT   "u8.CopyTo(disk.AsSpan(3));

        using var ms = new MemoryStream(disk, writable: false);
        var layout = PartitionTableReader.Read(ms, 512);

        Assert.Equal(PartitionScheme.None, layout.Scheme);
        Assert.Single(layout.Partitions);
        Assert.Equal(0, layout.Partitions[0].StartLba);
        Assert.Equal(FileSystemKind.ExFat, layout.Partitions[0].FileSystem);
    }

    private static void WriteMbrEntry(Span<byte> sector, int slot, byte status, byte type, uint startLba, uint sectorCount)
    {
        var e = sector.Slice(446 + (slot * 16), 16);
        e[0] = status;
        e[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], startLba);
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], sectorCount);
    }

    private static byte[] BuildGptDisk(int totalSectors, int sector, out Guid diskGuid, out Guid partGuid)
    {
        var disk = new byte[totalSectors * sector];
        diskGuid = Guid.NewGuid();
        partGuid = Guid.NewGuid();

        // Protective MBR at LBA 0
        WriteMbrEntry(disk, 0, 0x00, 0xEE, 1, (uint)(totalSectors - 1));
        disk[510] = 0x55;
        disk[511] = 0xAA;

        // Partition entries array (128 entries * 128 bytes = 16384 bytes = 32 sectors)
        var entries = new byte[128 * 128];
        PartitionTypeCatalog.MicrosoftBasicData.TryWriteBytes(entries.AsSpan(0, 16));
        partGuid.TryWriteBytes(entries.AsSpan(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(32), 2048); // FirstLba
        BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(40), 6143); // LastLba
        Encoding.Unicode.GetBytes("SpectraData").CopyTo(entries, 56);
        uint entriesCrc = Crc32.Compute(entries);

        // Write NTFS marker at partition start (LBA 2048)
        "NTFS    "u8.CopyTo(disk.AsSpan(2048 * sector + 3));

        // Primary entries at LBA 2..33, backup entries at (totalSectors - 33)..(totalSectors - 2)
        long backupEntriesLba = totalSectors - 33;
        entries.CopyTo(disk, 2 * sector);
        entries.CopyTo(disk, (int)(backupEntriesLba * sector));

        // Primary GPT header at LBA 1
        WriteGptHeader(disk.AsSpan(1 * sector, sector), currentLba: 1, backupLba: totalSectors - 1, firstUsable: 34, lastUsable: totalSectors - 34, diskGuid, entryLba: 2, entriesCrc);
        // Backup GPT header at last LBA
        WriteGptHeader(disk.AsSpan((totalSectors - 1) * sector, sector), currentLba: totalSectors - 1, backupLba: 1, firstUsable: 34, lastUsable: totalSectors - 34, diskGuid, entryLba: backupEntriesLba, entriesCrc);

        return disk;
    }

    private static void WriteGptHeader(Span<byte> s, long currentLba, long backupLba, long firstUsable, long lastUsable, Guid diskGuid, long entryLba, uint entriesCrc)
    {
        "EFI PART"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], 92);
        BinaryPrimitives.WriteUInt64LittleEndian(s[24..], (ulong)currentLba);
        BinaryPrimitives.WriteUInt64LittleEndian(s[32..], (ulong)backupLba);
        BinaryPrimitives.WriteUInt64LittleEndian(s[40..], (ulong)firstUsable);
        BinaryPrimitives.WriteUInt64LittleEndian(s[48..], (ulong)lastUsable);
        diskGuid.TryWriteBytes(s.Slice(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(s[72..], (ulong)entryLba);
        BinaryPrimitives.WriteUInt32LittleEndian(s[80..], 128);
        BinaryPrimitives.WriteUInt32LittleEndian(s[84..], 128);
        BinaryPrimitives.WriteUInt32LittleEndian(s[88..], entriesCrc);
        uint headerCrc = Crc32.Compute(s[..92]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], headerCrc);
    }
}
