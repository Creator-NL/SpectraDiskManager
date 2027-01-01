using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Repair.IO;
using SpectraDiskManager.Repair.Safety;

namespace SpectraDiskManager.Repair.PartitionRepair;

public sealed record SectorPatch(long Lba, int SectorSize, string Description, byte[] BeforeBytes, byte[] AfterBytes)
{
    public int SectorCount => AfterBytes.Length / SectorSize;

    public int ChangedByteCount
    {
        get
        {
            int n = Math.Min(BeforeBytes.Length, AfterBytes.Length);
            int diff = Math.Abs(BeforeBytes.Length - AfterBytes.Length);
            for (int i = 0; i < n; i++)
            {
                if (BeforeBytes[i] != AfterBytes[i])
                    diff++;
            }

            return diff;
        }
    }

    public string FormatDiff(int maxDiffLines = 48)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"--- LBA {Lba:N0}..{Lba + SectorCount - 1:N0} ({AfterBytes.Length:N0} bytes) : {Description} [{ChangedByteCount:N0} byte(s) changed] ---"));
        int printed = 0;
        int len = Math.Max(BeforeBytes.Length, AfterBytes.Length);
        for (int off = 0; off < len; off += 16)
        {
            int count = Math.Min(16, len - off);
            bool differs = false;
            for (int i = 0; i < count; i++)
            {
                byte b0 = off + i < BeforeBytes.Length ? BeforeBytes[off + i] : (byte)0;
                byte b1 = off + i < AfterBytes.Length ? AfterBytes[off + i] : (byte)0;
                if (b0 != b1)
                {
                    differs = true;
                    break;
                }
            }

            if (!differs)
                continue;

            if (printed >= maxDiffLines)
            {
                sb.AppendLine("  ... (additional modified lines truncated in preview)");
                break;
            }

            long abs = (Lba * SectorSize) + off;
            sb.Append("  - ").Append(FormatRow(BeforeBytes, off, count, abs));
            sb.Append("  + ").Append(FormatRow(AfterBytes, off, count, abs));
            printed++;
        }

        if (printed == 0)
            sb.AppendLine("  (no byte differences)");
        return sb.ToString();
    }

    private static string FormatRow(byte[] data, int off, int count, long abs)
    {
        var sb = new StringBuilder(80);
        sb.Append(abs.ToString("X10", CultureInfo.InvariantCulture)).Append("  ");
        for (int i = 0; i < 16; i++)
        {
            if (i == 8) sb.Append(' ');
            if (i < count && off + i < data.Length)
                sb.Append(data[off + i].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
            else
                sb.Append("   ");
        }

        sb.Append(" |");
        for (int i = 0; i < count && off + i < data.Length; i++)
        {
            byte c = data[off + i];
            sb.Append(c is >= 0x20 and < 0x7F ? (char)c : '.');
        }

        sb.AppendLine("|");
        return sb.ToString();
    }
}

public sealed record RepairPlan(
    string Title,
    string Summary,
    int SectorSize,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<SectorPatch> Patches)
{
    public long TotalBytesToWrite => Patches.Sum(p => (long)p.AfterBytes.Length);

    public int TotalChangedBytes => Patches.Sum(p => p.ChangedByteCount);

    public string FormatFullPreview()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== DRY-RUN REPAIR PREVIEW: {Title} ===");
        sb.AppendLine(Summary);
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Patches: {Patches.Count} region(s)  |  Total write span: {ByteSize.Format(TotalBytesToWrite)}  |  Modified bytes: {TotalChangedBytes:N0}"));
        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Warnings:");
            foreach (string w in Warnings)
                sb.AppendLine("  [!] " + w);
        }

        sb.AppendLine();
        foreach (var p in Patches)
            sb.AppendLine(p.FormatDiff());
        return sb.ToString();
    }
}

public sealed record RepairExecutionResult(string? BackupPath, int PatchesApplied, DiskLayout VerifiedLayout);

/// <summary>
/// Non-destructive dry-run planner + safe executor for partition-table repair:
/// - Restore Primary GPT from verified Backup GPT
/// - Rebuild GPT or MBR from recovered / lost partitions
/// - Automatic pre-write CRC-32 .bak snapshot &amp; rollback
/// </summary>
public static class PartitionRepairPlanner
{
    /// <summary>
    /// Inspects a disk/image and builds a dry-run plan to restore a damaged Primary GPT (LBA 1 + LBA 2..33 +
    /// Protective MBR at LBA 0) from the verified Backup GPT at the end of the disk.
    /// </summary>
    public static RepairPlan PlanRestorePrimaryGptFromBackup(IBlockDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        int sector = device.SectorSize;
        long totalSectors = device.Length / sector;
        if (totalSectors < 100)
            throw new InvalidOperationException("Disk/image is too small to hold a GPT partition table.");

        using var stream = new BlockDeviceStream(device) { ZeroFillOnError = false };
        long backupLba = totalSectors - 1;
        var backupHeaderSector = new byte[sector];
        stream.ReadExactlyAt(backupLba * sector, backupHeaderSector);

        var backupHeader = GptParser.ParseHeader(backupHeaderSector)
            ?? throw new InvalidDataException($"No valid Backup GPT header ('EFI PART') found at last sector (LBA {backupLba:N0}).");
        if (!backupHeader.HeaderCrcValid)
            throw new InvalidDataException("Backup GPT header fails its CRC-32 check — refusing to restore from a corrupted backup.");
        if (!GptParser.HasSaneEntryGeometry(backupHeader))
            throw new InvalidDataException("Backup GPT entry geometry is invalid.");

        int entriesBytesLen = (int)(backupHeader.NumberOfEntries * backupHeader.SizeOfEntry);
        int alignedEntriesLen = (int)BlockDeviceGuard.AlignUp(entriesBytesLen, sector);
        var backupEntries = new byte[alignedEntriesLen];
        stream.ReadExactlyAt(backupHeader.PartitionEntryLba * sector, backupEntries.AsSpan(0, entriesBytesLen));
        if (!GptParser.VerifyEntries(backupEntries.AsSpan(0, entriesBytesLen), backupHeader))
            throw new InvalidDataException("Backup GPT partition entry array fails its CRC-32 check — refusing to restore.");

        var parsedEntries = GptParser.ParseEntries(backupEntries.AsSpan(0, entriesBytesLen), backupHeader.NumberOfEntries, backupHeader.SizeOfEntry);

        var patches = new List<SectorPatch>();
        var warnings = new List<string>();

        // 1. Ensure LBA 0 has a valid Protective MBR (type 0xEE + 55 AA).
        var beforeLba0 = new byte[sector];
        stream.ReadExactlyAt(0, beforeLba0);
        var mbr = MbrParser.Parse(beforeLba0);
        if (!mbr.HasBootSignature || !mbr.IsProtective)
        {
            var afterLba0 = BuildProtectiveMbr(sector, totalSectors);
            patches.Add(new SectorPatch(0, sector, "Restore Protective MBR (0xEE)", beforeLba0, afterLba0));
            warnings.Add("LBA 0 Protective MBR was missing or non-protective and will be restored.");
        }

        // 2. Reconstruct Primary GPT Header at LBA 1 from Backup GPT Header.
        var beforeLba1 = new byte[sector];
        stream.ReadExactlyAt(1 * sector, beforeLba1);
        var afterLba1 = new byte[sector];
        backupHeaderSector.CopyTo(afterLba1, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(afterLba1.AsSpan(24), 1);                 // CurrentLba = 1
        BinaryPrimitives.WriteUInt64LittleEndian(afterLba1.AsSpan(32), (ulong)backupLba);  // BackupLba = last LBA
        BinaryPrimitives.WriteUInt64LittleEndian(afterLba1.AsSpan(72), 2);                 // PartitionEntryLba = 2
        afterLba1.AsSpan(16, 4).Clear();
        uint newCrc = Crc32.Compute(afterLba1.AsSpan(0, (int)backupHeader.HeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(afterLba1.AsSpan(16), newCrc);
        patches.Add(new SectorPatch(1, sector, "Restore Primary GPT Header (valid CRC-32)", beforeLba1, afterLba1));

        // 3. Copy Backup Entry Array into Primary Entry Array at LBA 2..
        var beforeEntries = new byte[alignedEntriesLen];
        stream.ReadExactlyAt(2 * sector, beforeEntries);
        patches.Add(new SectorPatch(2, sector, $"Restore Primary GPT Partition Entries ({parsedEntries.Count} partition(s))", beforeEntries, backupEntries));

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Restores Primary GPT at LBA 1..{1 + (alignedEntriesLen / sector)} from verified Backup GPT at LBA {backupLba:N0} " +
            $"(Disk GUID {backupHeader.DiskGuid:D}, {parsedEntries.Count} partition(s): {string.Join(", ", parsedEntries.Select(e => string.IsNullOrWhiteSpace(e.Name) ? $"P{e.Index}" : e.Name))}).");

        return new RepairPlan("Restore Primary GPT from Backup GPT", summary, sector, warnings, patches);
    }

    /// <summary>Builds a dry-run plan to write a fresh GPT (Protective MBR + Primary &amp; Backup GPT) from recovered partitions.</summary>
    public static RepairPlan PlanRebuildGpt(IBlockDevice device, IReadOnlyList<PartitionEntry> partitions)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(partitions);
        if (partitions.Count == 0)
            throw new ArgumentException("Select at least one partition to include in the rebuilt GPT.", nameof(partitions));
        if (partitions.Count > 128)
            throw new ArgumentException("Standard GPT supports at most 128 partition entries.", nameof(partitions));

        int sector = device.SectorSize;
        long totalSectors = device.Length / sector;
        int entryTableSectors = (128 * 128 + sector - 1) / sector;
        long firstUsable = 2 + entryTableSectors;
        long lastUsable = totalSectors - 2 - entryTableSectors;
        if (lastUsable <= firstUsable)
            throw new InvalidOperationException("Disk/image is too small for a GPT layout.");

        var ordered = partitions.OrderBy(p => p.StartLba).ToList();
        ValidateNoOverlap(ordered, firstUsable, lastUsable);

        var entries = new byte[entryTableSectors * sector];
        for (int i = 0; i < ordered.Count; i++)
        {
            var p = ordered[i];
            var e = entries.AsSpan(i * 128, 128);
            Guid typeGuid = p.TypeGuid ?? GuessGptType(p.FileSystem);
            Guid uniqueGuid = p.UniqueGuid ?? Guid.NewGuid();
            typeGuid.TryWriteBytes(e[..16]);
            uniqueGuid.TryWriteBytes(e.Slice(16, 16));
            BinaryPrimitives.WriteUInt64LittleEndian(e[32..], (ulong)p.StartLba);
            BinaryPrimitives.WriteUInt64LittleEndian(e[40..], (ulong)p.EndLba);
            BinaryPrimitives.WriteUInt64LittleEndian(e[48..], p.GptAttributes);
            string name = string.IsNullOrWhiteSpace(p.Name) ? $"Recovered_{i + 1}" : p.Name;
            if (name.Length > 35)
                name = name[..35];
            Encoding.Unicode.GetBytes(name).CopyTo(e[56..]);
        }

        uint entriesCrc = Crc32.Compute(entries.AsSpan(0, 128 * 128));
        Guid diskGuid = Guid.NewGuid();
        long backupHeaderLba = totalSectors - 1;
        long backupEntriesLba = backupHeaderLba - entryTableSectors;

        var primaryHeader = BuildGptHeader(sector, 1, backupHeaderLba, firstUsable, lastUsable, diskGuid, 2, entriesCrc);
        var backupHeader = BuildGptHeader(sector, backupHeaderLba, 1, firstUsable, lastUsable, diskGuid, backupEntriesLba, entriesCrc);
        var protectiveMbr = BuildProtectiveMbr(sector, totalSectors);

        using var stream = new BlockDeviceStream(device) { ZeroFillOnError = true };
        byte[] ReadExact(long lba, int len)
        {
            var b = new byte[len];
            _ = stream.ReadAtMost(lba * sector, b);
            return b;
        }

        var patches = new List<SectorPatch>
        {
            new(0, sector, "Write Protective MBR (0xEE)", ReadExact(0, sector), protectiveMbr),
            new(1, sector, "Write Primary GPT Header", ReadExact(1, sector), primaryHeader),
            new(2, sector, $"Write Primary GPT Entries ({ordered.Count} partition(s))", ReadExact(2, entries.Length), entries),
            new(backupEntriesLba, sector, "Write Backup GPT Entries", ReadExact(backupEntriesLba, entries.Length), (byte[])entries.Clone()),
            new(backupHeaderLba, sector, "Write Backup GPT Header", ReadExact(backupHeaderLba, sector), backupHeader),
        };

        var warnings = new List<string>
        {
            "Rebuilding GPT replaces LBA 0..33 and the last 33 sectors. File data inside partition ranges is NOT touched.",
            "An automatic .bak metadata snapshot will be saved before writing.",
        };

        return new RepairPlan(
            "Rebuild GPT from Recovered Partitions",
            $"Writes Protective MBR + Primary/Backup GPT containing {ordered.Count} partition(s) (Disk GUID {diskGuid:D}).",
            sector,
            warnings,
            patches);
    }

    /// <summary>Builds a dry-run plan to write an MBR (up to 4 primary partitions, preserving bootstrap code).</summary>
    public static RepairPlan PlanRebuildMbr(IBlockDevice device, IReadOnlyList<PartitionEntry> partitions)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(partitions);
        if (partitions.Count is 0 or > 4)
            throw new ArgumentException("MBR supports between 1 and 4 primary partitions.", nameof(partitions));

        int sector = device.SectorSize;
        long totalSectors = device.Length / sector;
        var ordered = partitions.OrderBy(p => p.StartLba).ToList();
        ValidateNoOverlap(ordered, 1, Math.Min(totalSectors - 1, uint.MaxValue));

        using var stream = new BlockDeviceStream(device) { ZeroFillOnError = true };
        var before = new byte[sector];
        _ = stream.ReadAtMost(0, before);
        var after = (byte[])before.Clone();

        // Preserve boot code (0..439); ensure disk signature exists.
        if (BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(440)) == 0)
            BinaryPrimitives.WriteUInt32LittleEndian(after.AsSpan(440), (uint)Random.Shared.Next(1, int.MaxValue));

        after.AsSpan(446, 64).Clear();
        for (int i = 0; i < ordered.Count; i++)
        {
            var p = ordered[i];
            if (p.StartLba > uint.MaxValue || p.SectorCount > uint.MaxValue)
                throw new InvalidOperationException($"Partition {p.Number} exceeds 32-bit MBR LBA limit (2 TiB). Use Rebuild GPT instead.");

            var slot = after.AsSpan(446 + (i * 16), 16);
            slot[0] = p.IsActive ? (byte)0x80 : (byte)0x00;
            slot[4] = p.MbrType ?? GuessMbrType(p.FileSystem);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[8..], (uint)p.StartLba);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[12..], (uint)p.SectorCount);
        }

        after[510] = 0x55;
        after[511] = 0xAA;

        var patch = new SectorPatch(0, sector, $"Write MBR with {ordered.Count} primary partition(s)", before, after);
        return new RepairPlan(
            "Repair / Rebuild MBR",
            $"Updates LBA 0 partition table entries for {ordered.Count} partition(s) while preserving boot code.",
            sector,
            ["An automatic .bak metadata snapshot of original LBA 0 will be saved before writing."],
            [patch]);
    }

    public static RepairExecutionResult ExecutePlan(IWritableBlockDevice target, RepairPlan plan, string? backupDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(plan);
        if (target.SectorSize != plan.SectorSize)
            throw new InvalidOperationException($"Target sector size ({target.SectorSize}) does not match plan ({plan.SectorSize}).");

        string? backupPath = null;
        if (!string.IsNullOrWhiteSpace(backupDirectory))
        {
            var origSectors = plan.Patches.Select(p => new MetadataBackupSector(p.Lba, p.BeforeBytes)).ToArray();
            string targetLabel = DevicePathGuard.SafeDisplayFileName(target.Name);
            backupPath = MetadataBackup.Save(backupDirectory, Path.GetFileNameWithoutExtension(targetLabel) + "_pre_repair", target.SectorSize, origSectors);
        }

        foreach (var patch in plan.Patches)
        {
            var wr = target.Write(patch.Lba * target.SectorSize, patch.AfterBytes);
            if (!wr.IsSuccess)
                throw new IOException($"Failed writing LBA {patch.Lba:N0}: {wr.ErrorMessage} [code {wr.ErrorCode}]");
        }

        target.Flush();

        using var verifyStream = new BlockDeviceStream(target) { ZeroFillOnError = false };
        var verified = PartitionTableReader.Read(verifyStream, target.SectorSize);
        return new RepairExecutionResult(backupPath, plan.Patches.Count, verified);
    }

    public static DiskLayout RollbackFromBackup(IWritableBlockDevice target, string backupFilePath)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (sectorSize, sectors) = MetadataBackup.Load(backupFilePath);
        if (sectorSize != target.SectorSize)
            throw new InvalidOperationException($"Backup sector size ({sectorSize}) does not match target ({target.SectorSize}).");

        foreach (var s in sectors)
        {
            var wr = target.Write(s.Lba * target.SectorSize, s.Data);
            if (!wr.IsSuccess)
                throw new IOException($"Rollback write failed at LBA {s.Lba:N0}: {wr.ErrorMessage} [code {wr.ErrorCode}]");
        }

        target.Flush();
        using var stream = new BlockDeviceStream(target) { ZeroFillOnError = true };
        return PartitionTableReader.Read(stream, target.SectorSize);
    }

    private static void ValidateNoOverlap(List<PartitionEntry> ordered, long minLba, long maxLba)
    {
        long prevEnd = minLba - 1;
        foreach (var p in ordered)
        {
            if (p.StartLba < minLba || p.EndLba > maxLba || p.SectorCount <= 0)
                throw new InvalidOperationException($"Partition at LBA {p.StartLba:N0}..{p.EndLba:N0} lies outside usable range ({minLba:N0}..{maxLba:N0}).");
            if (p.StartLba <= prevEnd)
                throw new InvalidOperationException($"Partitions overlap near LBA {p.StartLba:N0}. Deselect overlapping candidates.");
            prevEnd = p.EndLba;
        }
    }

    private static byte[] BuildProtectiveMbr(int sectorSize, long totalSectors)
    {
        var mbr = new byte[sectorSize];
        var e = mbr.AsSpan(446, 16);
        e[0] = 0x00;
        e[1] = 0x00; e[2] = 0x02; e[3] = 0x00;
        e[4] = 0xEE;
        e[5] = 0xFF; e[6] = 0xFF; e[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], 1);
        uint count = (uint)Math.Min(totalSectors - 1, uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], count);
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        return mbr;
    }

    private static byte[] BuildGptHeader(int sectorSize, long cur, long bak, long firstUsable, long lastUsable, Guid diskGuid, long entryLba, uint entriesCrc)
    {
        var s = new byte[sectorSize];
        "EFI PART"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(8), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(12), 92);
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(24), (ulong)cur);
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(32), (ulong)bak);
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(40), (ulong)firstUsable);
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(48), (ulong)lastUsable);
        diskGuid.TryWriteBytes(s.AsSpan(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(72), (ulong)entryLba);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(80), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(84), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(88), entriesCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(16), Crc32.Compute(s.AsSpan(0, 92)));
        return s;
    }

    private static Guid GuessGptType(FileSystemKind fs) => fs switch
    {
        FileSystemKind.ExtFs => new Guid("0FC63DAF-8483-4772-8E79-3D69D8477DE4"),
        _ => PartitionTypeCatalog.MicrosoftBasicData,
    };

    private static byte GuessMbrType(FileSystemKind fs) => fs switch
    {
        FileSystemKind.Ntfs or FileSystemKind.ExFat => 0x07,
        FileSystemKind.Fat32 => 0x0C,
        FileSystemKind.Fat16 => 0x0E,
        FileSystemKind.Fat12 => 0x01,
        FileSystemKind.ExtFs => 0x83,
        _ => 0x07,
    };
}
