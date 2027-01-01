using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Partitions;

public sealed record LostPartitionCandidate
{
    public required long StartLba { get; init; }

    public required long SectorCount { get; init; }

    public required int SectorSize { get; init; }

    public required FileSystemKind FileSystem { get; init; }

    public required string Source { get; init; }

    public string VolumeLabel { get; init; } = string.Empty;

    public bool AlreadyInPartitionTable { get; init; }

    public string Detail { get; init; } = string.Empty;

    public long EndLba => StartLba + SectorCount - 1;

    public long OffsetBytes => StartLba * SectorSize;

    public long SizeBytes => SectorCount * SectorSize;

    public PartitionEntry ToVirtualPartition(int number) => new()
    {
        Number = number,
        Scheme = PartitionScheme.None,
        StartLba = StartLba,
        SectorCount = SectorCount,
        SectorSize = SectorSize,
        Name = string.IsNullOrWhiteSpace(VolumeLabel) ? $"Recovered {FileSystemDetector.Describe(FileSystem)}" : VolumeLabel,
        TypeName = $"Lost Partition ({Source})",
        FileSystem = FileSystem,
    };
}

/// <summary>
/// Read-only lost-partition scanner: sweeps a disk/image/region hunting for orphaned NTFS primary
/// and backup boot sectors, FAT12/16/32 VBRs, exFAT VBRs, and ext2/3/4 superblocks.
/// </summary>
public static class LostPartitionScanner
{
    private const int ChunkBytes = 4 * 1024 * 1024;

    public static IReadOnlyList<LostPartitionCandidate> Scan(
        Stream disk,
        int sectorSize,
        long baseOffsetBytes = 0,
        DiskLayout? existingLayout = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(disk);
        BlockDeviceGuard.ValidateSectorSize(sectorSize);

        long totalBytes = disk.Length;
        long totalDiskSectors = (baseOffsetBytes + totalBytes) / sectorSize;
        long baseLba = baseOffsetBytes / sectorSize;

        var existingStarts = new HashSet<long>();
        if (existingLayout is not null)
        {
            foreach (var p in existingLayout.Partitions)
                existingStarts.Add(p.StartLba);
        }

        // Keyed by (StartLba, FileSystem) to merge primary + backup hits for the same partition.
        var found = new Dictionary<(long StartLba, FileSystemKind Kind), LostPartitionCandidate>();
        var buffer = new byte[ChunkBytes + 2048];
        long pos = 0;
        var lastReport = DateTime.UtcNow;

        while (pos < totalBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = disk.ReadAtMost(pos, buffer);
            if (n < sectorSize)
                break;

            int scanBytes = Math.Min(ChunkBytes, n);
            for (int off = 0; off + sectorSize <= scanBytes; off += sectorSize)
            {
                long lba = baseLba + ((pos + off) / sectorSize);
                var sector = buffer.AsSpan(off, sectorSize);

                // 1. Check NTFS (primary OR backup boot sector at volume end, verified by $MFT "FILE" magic).
                if (TryParseNtfsBoot(disk, baseOffsetBytes, sector, lba, sectorSize, totalDiskSectors, existingStarts, out var ntfsPrimary, out var ntfsFromBackup))
                {
                    if (ntfsPrimary is not null)
                        AddOrUpgrade(found, ntfsPrimary);
                    if (ntfsFromBackup is not null)
                        AddOrUpgrade(found, ntfsFromBackup);
                    continue;
                }

                // 2. Check exFAT VBR.
                if (TryParseExFatBoot(sector, lba, sectorSize, totalDiskSectors, existingStarts, out var exfat))
                {
                    AddOrUpgrade(found, exfat);
                    continue;
                }

                // 3. Check FAT12/16/32 VBR.
                if (TryParseFatBoot(sector, lba, sectorSize, totalDiskSectors, existingStarts, out var fat))
                {
                    AddOrUpgrade(found, fat);
                    continue;
                }

                // 4. Check ext2/3/4 superblock (lives 1024 bytes after partition start).
                if (off + 2048 <= n && TryParseExtSuperblock(buffer.AsSpan(off, 2048), lba, sectorSize, totalDiskSectors, existingStarts, out var ext))
                    AddOrUpgrade(found, ext);
            }

            pos += ChunkBytes;
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(150))
            {
                progress?.Report(Math.Min(100.0, pos * 100.0 / Math.Max(1, totalBytes)));
                lastReport = DateTime.UtcNow;
            }
        }

        progress?.Report(100.0);
        return found.Values
            .OrderBy(c => c.StartLba)
            .ThenBy(c => c.AlreadyInPartitionTable)
            .ToArray();
    }

    private static void AddOrUpgrade(Dictionary<(long, FileSystemKind), LostPartitionCandidate> map, LostPartitionCandidate candidate)
    {
        var key = (candidate.StartLba, candidate.FileSystem);
        if (!map.TryGetValue(key, out var prev))
        {
            map[key] = candidate;
            return;
        }

        // Prefer Primary VBR over Backup Boot Sector when both exist, and note confirmation.
        if (prev.Source.Contains("Backup", StringComparison.Ordinal) && !candidate.Source.Contains("Backup", StringComparison.Ordinal))
        {
            map[key] = candidate with { Detail = candidate.Detail + " (confirmed by backup boot sector)" };
        }
        else if (!prev.Source.Contains("Backup", StringComparison.Ordinal) && candidate.Source.Contains("Backup", StringComparison.Ordinal))
        {
            map[key] = prev with { Detail = prev.Detail + " (confirmed by backup boot sector)" };
        }
    }

    private static bool TryParseNtfsBoot(
        Stream disk,
        long baseOffsetBytes,
        ReadOnlySpan<byte> s,
        long foundLba,
        int diskSectorSize,
        long totalDiskSectors,
        HashSet<long> existingStarts,
        out LostPartitionCandidate? primary,
        out LostPartitionCandidate? fromBackup)
    {
        primary = null;
        fromBackup = null;

        if (s.Length < 512 || !s.Slice(3, 8).SequenceEqual("NTFS    "u8))
            return false;
        if (s[510] != 0x55 || s[511] != 0xAA)
            return false;

        int bps = BinaryPrimitives.ReadUInt16LittleEndian(s[11..]);
        byte spcRaw = s[13];
        if (bps is not (512 or 1024 or 2048 or 4096) || spcRaw == 0)
            return false;
        if (spcRaw <= 0x80 && (spcRaw & (spcRaw - 1)) != 0)
            return false;

        // Reserved sectors + FAT count + root entries must be zero on NTFS.
        if (BinaryPrimitives.ReadUInt16LittleEndian(s[14..]) != 0 || s[16] != 0 || BinaryPrimitives.ReadUInt16LittleEndian(s[17..]) != 0)
            return false;

        long spc = spcRaw <= 0x80 ? spcRaw : 1L << (256 - spcRaw);
        long clusterSize = bps * spc;
        long ntfsSectors = (long)BinaryPrimitives.ReadUInt64LittleEndian(s[40..]);
        long mftLcn = (long)BinaryPrimitives.ReadUInt64LittleEndian(s[48..]);
        if (ntfsSectors < 16 || mftLcn <= 0)
            return false;

        long volumeDiskSectors = (ntfsSectors * bps) / diskSectorSize;
        if (volumeDiskSectors <= 0 || volumeDiskSectors > totalDiskSectors)
            return false;

        // Verify the $MFT "FILE" signature to cleanly distinguish primary VBR vs backup VBR (and reject false hits).
        if (foundLba + volumeDiskSectors <= totalDiskSectors && HasMftFileMagic(disk, baseOffsetBytes, foundLba, diskSectorSize, mftLcn, clusterSize))
        {
            primary = new LostPartitionCandidate
            {
                StartLba = foundLba,
                SectorCount = volumeDiskSectors,
                SectorSize = diskSectorSize,
                FileSystem = FileSystemKind.Ntfs,
                Source = "Primary NTFS VBR",
                AlreadyInPartitionTable = existingStarts.Contains(foundLba),
                Detail = string.Create(CultureInfo.InvariantCulture, $"$MFT @ cluster {mftLcn:N0}, {bps}B sectors"),
            };
        }

        // NTFS writes an identical backup boot sector in the very last sector of the volume (StartLba + volumeDiskSectors).
        long backupStartLba = foundLba - volumeDiskSectors;
        if (backupStartLba >= 1 && backupStartLba < foundLba && HasMftFileMagic(disk, baseOffsetBytes, backupStartLba, diskSectorSize, mftLcn, clusterSize))
        {
            fromBackup = new LostPartitionCandidate
            {
                StartLba = backupStartLba,
                SectorCount = volumeDiskSectors + 1,
                SectorSize = diskSectorSize,
                FileSystem = FileSystemKind.Ntfs,
                Source = "Backup NTFS Boot Sector",
                AlreadyInPartitionTable = existingStarts.Contains(backupStartLba),
                Detail = string.Create(CultureInfo.InvariantCulture, $"Derived from backup VBR at LBA {foundLba:N0}"),
            };
        }

        return primary is not null || fromBackup is not null;
    }

    private static bool HasMftFileMagic(Stream disk, long baseOffsetBytes, long volumeStartLba, int diskSectorSize, long mftLcn, long clusterSize)
    {
        long streamPos = (volumeStartLba * diskSectorSize) - baseOffsetBytes + (mftLcn * clusterSize);
        if (streamPos < 0 || streamPos + 4 > disk.Length)
            return false;

        Span<byte> magic = stackalloc byte[4];
        try
        {
            return disk.ReadAtMost(streamPos, magic) == 4 && magic.SequenceEqual("FILE"u8);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool TryParseExFatBoot(
        ReadOnlySpan<byte> s,
        long lba,
        int diskSectorSize,
        long totalDiskSectors,
        HashSet<long> existingStarts,
        out LostPartitionCandidate candidate)
    {
        candidate = null!;
        if (s.Length < 512 || !s.Slice(3, 8).SequenceEqual("EXFAT   "u8) || s[510] != 0x55 || s[511] != 0xAA)
            return false;

        int bpsShift = s[108];
        int spcShift = s[109];
        if (bpsShift is < 9 or > 12 || bpsShift + spcShift > 25)
            return false;

        long volumeSectors = (long)BinaryPrimitives.ReadUInt64LittleEndian(s[72..]);
        uint clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(s[92..]);
        if (volumeSectors < 32 || clusterCount == 0)
            return false;

        int bps = 1 << bpsShift;
        long diskSectors = (volumeSectors * bps) / diskSectorSize;
        if (diskSectors <= 0 || lba + diskSectors > totalDiskSectors)
            return false;

        candidate = new LostPartitionCandidate
        {
            StartLba = lba,
            SectorCount = diskSectors,
            SectorSize = diskSectorSize,
            FileSystem = FileSystemKind.ExFat,
            Source = "exFAT VBR",
            AlreadyInPartitionTable = existingStarts.Contains(lba),
            Detail = string.Create(CultureInfo.InvariantCulture, $"{clusterCount:N0} clusters, cluster size {Formatting.ByteSize.Format(1L << (bpsShift + spcShift))}"),
        };
        return true;
    }

    private static bool TryParseFatBoot(
        ReadOnlySpan<byte> s,
        long lba,
        int diskSectorSize,
        long totalDiskSectors,
        HashSet<long> existingStarts,
        out LostPartitionCandidate candidate)
    {
        candidate = null!;
        if (s.Length < 512 || s[510] != 0x55 || s[511] != 0xAA)
            return false;
        if (s[0] != 0xEB && s[0] != 0xE9)
            return false;

        bool hasExplicitFatSig = s.Slice(82, 5).SequenceEqual("FAT32"u8)
            || s.Slice(54, 5).SequenceEqual("FAT16"u8)
            || s.Slice(54, 5).SequenceEqual("FAT12"u8)
            || s.Slice(54, 8).SequenceEqual("FAT     "u8);
        if (!hasExplicitFatSig)
            return false;

        int bps = BinaryPrimitives.ReadUInt16LittleEndian(s[11..]);
        byte spc = s[13];
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]);
        byte fats = s[16];
        if (bps is not (512 or 1024 or 2048 or 4096) || spc == 0 || (spc & (spc - 1)) != 0 || reserved == 0 || fats is 0 or > 2)
            return false;

        var kind = FatReader.ClassifyFat(s);
        if (kind is not (FileSystemKind.Fat12 or FileSystemKind.Fat16 or FileSystemKind.Fat32))
            return false;

        long tot16 = BinaryPrimitives.ReadUInt16LittleEndian(s[19..]);
        long tot32 = BinaryPrimitives.ReadUInt32LittleEndian(s[32..]);
        long fatSectors = tot16 != 0 ? tot16 : tot32;
        long diskSectors = (fatSectors * bps) / diskSectorSize;
        if (diskSectors < 16 || lba + diskSectors > totalDiskSectors)
            return false;

        int labelOff = kind == FileSystemKind.Fat32 ? 71 : 43;
        string label = Encoding.ASCII.GetString(s.Slice(labelOff, 11)).Trim();
        if (label == "NO NAME")
            label = string.Empty;

        candidate = new LostPartitionCandidate
        {
            StartLba = lba,
            SectorCount = diskSectors,
            SectorSize = diskSectorSize,
            FileSystem = kind,
            Source = FileSystemDetector.Describe(kind) + " VBR",
            VolumeLabel = label,
            AlreadyInPartitionTable = existingStarts.Contains(lba),
            Detail = string.Create(CultureInfo.InvariantCulture, $"Cluster size {Formatting.ByteSize.Format((long)bps * spc)}, {fats} FAT copy/copies"),
        };
        return true;
    }

    private static bool TryParseExtSuperblock(
        ReadOnlySpan<byte> window,
        long startLba,
        int diskSectorSize,
        long totalDiskSectors,
        HashSet<long> existingStarts,
        out LostPartitionCandidate candidate)
    {
        candidate = null!;
        // ext2/3/4 superblock sits at byte offset 1024 from partition start; magic 0xEF53 is at +56 (= 1080).
        if (window.Length < 1200 || BinaryPrimitives.ReadUInt16LittleEndian(window[1080..]) != 0xEF53)
            return false;

        var sb = window[1024..];
        uint inodes = BinaryPrimitives.ReadUInt32LittleEndian(sb[0..]);
        uint blocksLo = BinaryPrimitives.ReadUInt32LittleEndian(sb[4..]);
        uint logBlockSize = BinaryPrimitives.ReadUInt32LittleEndian(sb[24..]);
        uint blocksPerGroup = BinaryPrimitives.ReadUInt32LittleEndian(sb[32..]);
        if (inodes == 0 || blocksLo < 64 || logBlockSize > 6 || blocksPerGroup == 0)
            return false;

        long blockSize = 1024L << (int)logBlockSize;
        long sizeBytes = blocksLo * blockSize;
        long diskSectors = sizeBytes / diskSectorSize;
        if (diskSectors <= 0 || startLba + diskSectors > totalDiskSectors)
            return false;

        string label = Encoding.UTF8.GetString(sb.Slice(120, 16)).TrimEnd('\0').Trim();
        candidate = new LostPartitionCandidate
        {
            StartLba = startLba,
            SectorCount = diskSectors,
            SectorSize = diskSectorSize,
            FileSystem = FileSystemKind.ExtFs,
            Source = "ext2/3/4 Superblock",
            VolumeLabel = label,
            AlreadyInPartitionTable = existingStarts.Contains(startLba),
            Detail = string.Create(CultureInfo.InvariantCulture, $"Block size {blockSize} B, {inodes:N0} inodes"),
        };
        return true;
    }
}
