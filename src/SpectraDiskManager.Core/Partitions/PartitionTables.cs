using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Partitions;

public enum PartitionScheme
{
    None,
    Mbr,
    Gpt,
}

public sealed record PartitionEntry
{
    public int Number { get; init; }

    public PartitionScheme Scheme { get; init; }

    public long StartLba { get; init; }

    public long SectorCount { get; init; }

    public int SectorSize { get; init; } = 512;

    public string TypeName { get; init; } = string.Empty;

    public byte? MbrType { get; init; }

    public Guid? TypeGuid { get; init; }

    public Guid? UniqueGuid { get; init; }

    public string Name { get; init; } = string.Empty;

    public bool IsActive { get; init; }

    public bool IsLogical { get; init; }

    public ulong GptAttributes { get; init; }

    public FileSystemKind FileSystem { get; init; }

    public long EndLba => StartLba + SectorCount - 1;

    public long OffsetBytes => StartLba * SectorSize;

    public long SizeBytes => SectorCount * SectorSize;

    public string TypeCode => MbrType is byte b
        ? "0x" + b.ToString("X2", CultureInfo.InvariantCulture)
        : TypeGuid?.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant() ?? string.Empty;
}

public readonly record struct DiskRegion(long StartLba, long SectorCount, int SectorSize)
{
    public long OffsetBytes => StartLba * SectorSize;

    public long SizeBytes => SectorCount * SectorSize;
}

public sealed record DiskLayout
{
    public PartitionScheme Scheme { get; init; }

    public int SectorSize { get; init; }

    public long DiskSize { get; init; }

    public IReadOnlyList<PartitionEntry> Partitions { get; init; } = [];

    public IReadOnlyList<DiskRegion> Unallocated { get; init; } = [];

    public IReadOnlyList<string> Notes { get; init; } = [];

    public Guid? DiskGuid { get; init; }

    public uint? MbrDiskSignature { get; init; }

    public GptHeader? PrimaryGpt { get; init; }

    public GptHeader? BackupGpt { get; init; }

    public string SchemeLabel => Scheme switch
    {
        PartitionScheme.Gpt => "GPT (GUID Partition Table)",
        PartitionScheme.Mbr => "MBR (Master Boot Record)",
        _ => Partitions.Count > 0 ? "None (super-floppy, file system at LBA 0)" : "None / unrecognised",
    };
}

// ------------------------------------------------------------------ MBR

public sealed record MbrPartitionRecord(int Slot, byte Status, byte Type, uint StartLba, uint SectorCount)
{
    public bool IsEmpty => Type == 0 || SectorCount == 0;

    public bool IsActive => Status == 0x80;
}

public sealed record MbrInfo(bool HasBootSignature, uint DiskSignature, IReadOnlyList<MbrPartitionRecord> Records)
{
    public bool IsProtective => Records.Any(r => r.Type == 0xEE);

    public bool HasValidStatusBytes => Records.All(r => r.Status is 0x00 or 0x80);
}

public static class MbrParser
{
    public const int TableOffset = 446;

    public static MbrInfo Parse(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < 512)
            throw new ArgumentException("An MBR sector is at least 512 bytes.", nameof(sector));

        bool sig = sector[510] == 0x55 && sector[511] == 0xAA;
        uint diskSig = BinaryPrimitives.ReadUInt32LittleEndian(sector[440..]);
        var records = new List<MbrPartitionRecord>(4);
        for (int i = 0; i < 4; i++)
        {
            var e = sector.Slice(TableOffset + (i * 16), 16);
            records.Add(new MbrPartitionRecord(
                i + 1,
                e[0],
                e[4],
                BinaryPrimitives.ReadUInt32LittleEndian(e[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[12..])));
        }

        return new MbrInfo(sig, diskSig, records);
    }
}

// ------------------------------------------------------------------ GPT

public sealed record GptHeader(
    uint Revision,
    uint HeaderSize,
    bool HeaderCrcValid,
    long CurrentLba,
    long BackupLba,
    long FirstUsableLba,
    long LastUsableLba,
    Guid DiskGuid,
    long PartitionEntryLba,
    uint NumberOfEntries,
    uint SizeOfEntry,
    uint EntriesCrc32);

public sealed record GptEntry(int Index, Guid TypeGuid, Guid UniqueGuid, long FirstLba, long LastLba, ulong Attributes, string Name);

public static class GptParser
{
    public static ReadOnlySpan<byte> Signature => "EFI PART"u8;

    public static GptHeader? ParseHeader(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < 92 || !sector[..8].SequenceEqual(Signature))
            return null;

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(sector[12..]);
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector[16..]);
        bool crcOk = false;
        if (headerSize >= 92 && headerSize <= sector.Length)
        {
            var copy = sector[..(int)headerSize].ToArray();
            copy.AsSpan(16, 4).Clear();
            crcOk = Crc32.Compute(copy) == storedCrc;
        }

        return new GptHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(sector[8..]),
            headerSize,
            crcOk,
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sector[24..]),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sector[32..]),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sector[40..]),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sector[48..]),
            new Guid(sector.Slice(56, 16)),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sector[72..]),
            BinaryPrimitives.ReadUInt32LittleEndian(sector[80..]),
            BinaryPrimitives.ReadUInt32LittleEndian(sector[84..]),
            BinaryPrimitives.ReadUInt32LittleEndian(sector[88..]));
    }

    public static bool HasSaneEntryGeometry(GptHeader header)
        => header.NumberOfEntries is > 0 and <= 4096 && header.SizeOfEntry is >= 128 and <= 4096 && header.SizeOfEntry % 8 == 0;

    public static bool VerifyEntries(ReadOnlySpan<byte> entries, GptHeader header)
    {
        long len = (long)header.NumberOfEntries * header.SizeOfEntry;
        return len <= entries.Length && Crc32.Compute(entries[..(int)len]) == header.EntriesCrc32;
    }

    public static IReadOnlyList<GptEntry> ParseEntries(ReadOnlySpan<byte> entries, uint count, uint entrySize)
    {
        var list = new List<GptEntry>();
        for (int i = 0; i < count; i++)
        {
            long o = (long)i * entrySize;
            if (o + 128 > entries.Length)
                break;
            var e = entries.Slice((int)o, 128);
            var type = new Guid(e[..16]);
            if (type == Guid.Empty)
                continue;

            string name = Encoding.Unicode.GetString(e.Slice(56, 72));
            int nul = name.IndexOf('\0', StringComparison.Ordinal);
            if (nul >= 0)
                name = name[..nul];

            list.Add(new GptEntry(
                i + 1,
                type,
                new Guid(e.Slice(16, 16)),
                (long)BinaryPrimitives.ReadUInt64LittleEndian(e[32..]),
                (long)BinaryPrimitives.ReadUInt64LittleEndian(e[40..]),
                BinaryPrimitives.ReadUInt64LittleEndian(e[48..]),
                name));
        }

        return list;
    }
}

// ------------------------------------------------------------------ reader

/// <summary>Reads MBR / GPT partition tables (read-only) and probes each partition for its file system.</summary>
public static class PartitionTableReader
{
    private const int ProbeSize = 4096;
    private const int MaxLogicalPartitions = 128;

    public static DiskLayout Read(Stream disk, int sectorSize)
    {
        ArgumentNullException.ThrowIfNull(disk);
        BlockDeviceGuard.ValidateSectorSize(sectorSize);
        long diskSize = disk.Length;
        long totalSectors = diskSize / sectorSize;
        var notes = new List<string>();

        if (diskSize < sectorSize * 2L)
            return new DiskLayout { SectorSize = sectorSize, DiskSize = diskSize, Notes = ["Device is too small to hold a partition table."] };

        var lba0 = new byte[sectorSize];
        disk.ReadExactlyAt(0, lba0);

        // Super-floppy: a file system starting directly at LBA 0 (common on USB sticks and SD cards).
        var fsAtZero = Probe(disk, 0);
        if (fsAtZero is not FileSystemKind.Unknown)
        {
            notes.Add("No partition table: the whole device is formatted as a single " + fsAtZero + " volume.");
            var whole = new PartitionEntry
            {
                Number = 1,
                Scheme = PartitionScheme.None,
                StartLba = 0,
                SectorCount = totalSectors,
                SectorSize = sectorSize,
                TypeName = "Whole device (no partition table)",
                FileSystem = fsAtZero,
            };
            return new DiskLayout { Scheme = PartitionScheme.None, SectorSize = sectorSize, DiskSize = diskSize, Partitions = [whole], Notes = notes };
        }

        var mbr = MbrParser.Parse(lba0);
        if (!mbr.HasBootSignature)
        {
            notes.Add("No MBR boot signature (55 AA) at LBA 0: the disk is uninitialised or its partition table is damaged. The signature carver can still recover files.");
            return new DiskLayout
            {
                SectorSize = sectorSize,
                DiskSize = diskSize,
                Notes = notes,
                Unallocated = [new DiskRegion(0, totalSectors, sectorSize)],
            };
        }

        if (!mbr.HasValidStatusBytes)
            notes.Add("MBR contains invalid partition status bytes; entries may be unreliable.");

        if (mbr.IsProtective)
        {
            var gpt = ReadGpt(disk, sectorSize, totalSectors, notes);
            if (gpt is not null)
                return gpt;
            notes.Add("Protective MBR found but no usable GPT header (primary and backup damaged). Showing raw MBR entries.");
        }

        var partitions = new List<PartitionEntry>();
        foreach (var r in mbr.Records.Where(r => !r.IsEmpty))
        {
            if (PartitionTypeCatalog.IsExtendedMbrType(r.Type))
            {
                partitions.Add(CreateMbrEntry(disk, r.Slot, r.Type, r.StartLba, r.SectorCount, r.IsActive, false, sectorSize, probe: false));
                ReadExtendedChain(disk, r.StartLba, sectorSize, totalSectors, partitions, notes);
            }
            else
            {
                partitions.Add(CreateMbrEntry(disk, r.Slot, r.Type, r.StartLba, r.SectorCount, r.IsActive, false, sectorSize, probe: true));
            }
        }

        foreach (var p in partitions.Where(p => p.EndLba >= totalSectors))
            notes.Add($"Partition {p.Number} extends beyond the end of the device (truncated disk or wrong geometry).");

        return new DiskLayout
        {
            Scheme = PartitionScheme.Mbr,
            SectorSize = sectorSize,
            DiskSize = diskSize,
            MbrDiskSignature = mbr.DiskSignature,
            Partitions = partitions,
            Notes = notes,
            Unallocated = ComputeGaps(partitions.Where(p => p.MbrType is not byte t || !PartitionTypeCatalog.IsExtendedMbrType(t)), 1, totalSectors - 1, sectorSize),
        };
    }

    private static DiskLayout? ReadGpt(Stream disk, int sectorSize, long totalSectors, List<string> notes)
    {
        var primary = TryReadGptAt(disk, 1, sectorSize, totalSectors, out var primaryEntries, out bool primaryEntriesOk);
        long backupLba = primary?.BackupLba is long b && b > 1 && b < totalSectors ? b : totalSectors - 1;
        var backup = TryReadGptAt(disk, backupLba, sectorSize, totalSectors, out var backupEntries, out bool backupEntriesOk);

        GptHeader? used = null;
        IReadOnlyList<GptEntry> entries = [];
        if (primary is { HeaderCrcValid: true } && primaryEntriesOk)
        {
            used = primary;
            entries = primaryEntries;
            if (backup is null)
                notes.Add("Backup GPT header is missing or unreadable (disk may have been cloned to a larger/smaller drive).");
            else if (!backup.HeaderCrcValid || !backupEntriesOk)
                notes.Add("Backup GPT header or entry array fails its CRC check.");
        }
        else if (backup is { HeaderCrcValid: true } && backupEntriesOk)
        {
            used = backup;
            entries = backupEntries;
            notes.Add("Primary GPT is damaged (CRC mismatch or missing): partitions were recovered from the BACKUP GPT at the end of the disk.");
        }
        else if (primary is not null)
        {
            used = primary;
            entries = primaryEntries;
            notes.Add("GPT CRC checks failed on both copies; entries shown best-effort.");
        }

        if (used is null)
            return null;

        var partitions = new List<PartitionEntry>();
        foreach (var e in entries)
        {
            long count = e.LastLba - e.FirstLba + 1;
            if (e.FirstLba <= 0 || count <= 0)
                continue;
            partitions.Add(new PartitionEntry
            {
                Number = e.Index,
                Scheme = PartitionScheme.Gpt,
                StartLba = e.FirstLba,
                SectorCount = count,
                SectorSize = sectorSize,
                TypeGuid = e.TypeGuid,
                UniqueGuid = e.UniqueGuid,
                TypeName = PartitionTypeCatalog.GetGptTypeName(e.TypeGuid),
                Name = e.Name,
                GptAttributes = e.Attributes,
                FileSystem = e.FirstLba < totalSectors ? Probe(disk, e.FirstLba * sectorSize) : FileSystemKind.Unknown,
            });
        }

        return new DiskLayout
        {
            Scheme = PartitionScheme.Gpt,
            SectorSize = sectorSize,
            DiskSize = disk.Length,
            DiskGuid = used.DiskGuid,
            PrimaryGpt = primary,
            BackupGpt = backup,
            Partitions = partitions,
            Notes = notes,
            Unallocated = ComputeGaps(partitions, used.FirstUsableLba, Math.Min(used.LastUsableLba, totalSectors - 1), sectorSize),
        };
    }

    private static GptHeader? TryReadGptAt(Stream disk, long lba, int sectorSize, long totalSectors, out IReadOnlyList<GptEntry> entries, out bool entriesOk)
    {
        entries = [];
        entriesOk = false;
        if (lba <= 0 || lba >= totalSectors)
            return null;

        try
        {
            var sector = new byte[sectorSize];
            disk.ReadExactlyAt(lba * sectorSize, sector);
            var header = GptParser.ParseHeader(sector);
            if (header is null || !GptParser.HasSaneEntryGeometry(header))
                return header;
            if (header.PartitionEntryLba <= 0 || header.PartitionEntryLba >= totalSectors)
                return header;

            int len = (int)(header.NumberOfEntries * header.SizeOfEntry);
            var data = new byte[len];
            int read = disk.ReadAtMost(header.PartitionEntryLba * sectorSize, data);
            entriesOk = read == len && GptParser.VerifyEntries(data, header);
            entries = GptParser.ParseEntries(data.AsSpan(0, read), header.NumberOfEntries, header.SizeOfEntry);
            return header;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void ReadExtendedChain(Stream disk, uint extendedStart, int sectorSize, long totalSectors, List<PartitionEntry> partitions, List<string> notes)
    {
        var visited = new HashSet<long>();
        long ebrLba = extendedStart;
        int logicalNumber = 5;
        var sector = new byte[sectorSize];
        while (ebrLba > 0 && ebrLba < totalSectors && visited.Add(ebrLba) && logicalNumber < 5 + MaxLogicalPartitions)
        {
            try
            {
                disk.ReadExactlyAt(ebrLba * sectorSize, sector);
            }
            catch (IOException ex)
            {
                notes.Add($"Extended partition chain broken at LBA {ebrLba}: {ex.Message}");
                return;
            }

            var ebr = MbrParser.Parse(sector);
            if (!ebr.HasBootSignature)
            {
                notes.Add($"EBR at LBA {ebrLba} has no boot signature; logical partition chain ends here.");
                return;
            }

            var logical = ebr.Records[0];
            if (!logical.IsEmpty)
                partitions.Add(CreateMbrEntry(disk, logicalNumber++, logical.Type, (uint)(ebrLba + logical.StartLba), logical.SectorCount, logical.IsActive, true, sectorSize, probe: true));

            var next = ebr.Records[1];
            if (next.IsEmpty || !PartitionTypeCatalog.IsExtendedMbrType(next.Type))
                return;
            ebrLba = extendedStart + next.StartLba;
        }
    }

    private static PartitionEntry CreateMbrEntry(Stream disk, int number, byte type, uint start, uint count, bool active, bool logical, int sectorSize, bool probe) => new()
    {
        Number = number,
        Scheme = PartitionScheme.Mbr,
        StartLba = start,
        SectorCount = count,
        SectorSize = sectorSize,
        MbrType = type,
        TypeName = PartitionTypeCatalog.GetMbrTypeName(type) + (logical ? " (logical)" : string.Empty),
        IsActive = active,
        IsLogical = logical,
        FileSystem = probe && (long)start * sectorSize < disk.Length ? Probe(disk, (long)start * sectorSize) : FileSystemKind.Unknown,
    };

    private static FileSystemKind Probe(Stream disk, long offset)
    {
        try
        {
            var buffer = new byte[ProbeSize];
            int n = disk.ReadAtMost(offset, buffer);
            return n < 512 ? FileSystemKind.Unknown : FileSystemDetector.Detect(buffer.AsSpan(0, n));
        }
        catch (IOException)
        {
            return FileSystemKind.Unknown;
        }
    }

    /// <summary>Unpartitioned gaps of at least 1 MiB between <paramref name="firstLba"/> and <paramref name="lastLba"/>.</summary>
    internal static IReadOnlyList<DiskRegion> ComputeGaps(IEnumerable<PartitionEntry> partitions, long firstLba, long lastLba, int sectorSize)
    {
        long minSectors = (1024 * 1024) / sectorSize;
        var gaps = new List<DiskRegion>();
        long cursor = firstLba;
        foreach (var p in partitions.OrderBy(p => p.StartLba))
        {
            if (p.StartLba - cursor >= minSectors)
                gaps.Add(new DiskRegion(cursor, p.StartLba - cursor, sectorSize));
            cursor = Math.Max(cursor, p.EndLba + 1);
        }

        if (lastLba + 1 - cursor >= minSectors)
            gaps.Add(new DiskRegion(cursor, lastLba + 1 - cursor, sectorSize));
        return gaps;
    }
}
