using System.Globalization;
using System.Text;
using System.Text.Json;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Partitions;

namespace SpectraDiskManager.Core.Imaging;

public sealed record BadRangeEntry(
    long StartLba,
    long EndLba,
    long SectorCount,
    long StartByte,
    long LengthBytes,
    BlockStatus Status);

public enum FileImpactStatus
{
    Clean,
    Incomplete,
    Damaged,
}

public sealed record FileImpactEntry(
    FsEntry Entry,
    FileImpactStatus Status,
    long DamagedBytes,
    long IncompleteBytes)
{
    public double DamagedPercent => Entry.Size <= 0 ? 0 : Math.Min(100.0, DamagedBytes * 100.0 / Entry.Size);
}

public sealed record PartitionImpactSummary(
    PartitionEntry Partition,
    long BadBytes,
    long IncompleteBytes,
    int BadRanges);

/// <summary>
/// Exports bad-sector LBA maps (CSV / JSON) and cross-references <see cref="RescueMap"/> bad regions
/// against partitions and file extents so you immediately know which recovered files are 100% clean.
/// </summary>
public static class BadSectorAnalyzer
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static IReadOnlyList<BadRangeEntry> ExtractBadRanges(RescueMap map, int sectorSize, bool includeUnfinished = false)
    {
        ArgumentNullException.ThrowIfNull(map);
        IO.BlockDeviceGuard.ValidateSectorSize(sectorSize);

        var result = new List<BadRangeEntry>();
        foreach (var b in map.Snapshot())
        {
            if (b.Status == BlockStatus.Finished)
                continue;
            if (!includeUnfinished && b.Status != BlockStatus.BadSector)
                continue;

            long startLba = b.Position / sectorSize;
            long endLba = (b.End - 1) / sectorSize;
            result.Add(new BadRangeEntry(startLba, endLba, endLba - startLba + 1, b.Position, b.Size, b.Status));
        }

        return result;
    }

    public static string ExportCsv(RescueMap map, int sectorSize, bool includeUnfinished = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("StartLba,EndLba,SectorCount,StartByteHex,LengthBytes,Status");
        foreach (var r in ExtractBadRanges(map, sectorSize, includeUnfinished))
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{r.StartLba},{r.EndLba},{r.SectorCount},0x{r.StartByte:X},{r.LengthBytes},{r.Status}"));
        }

        return sb.ToString();
    }

    public static string ExportJson(RescueMap map, int sectorSize, bool includeUnfinished = false)
    {
        var ranges = ExtractBadRanges(map, sectorSize, includeUnfinished);
        var payload = new
        {
            deviceSize = map.DeviceSize,
            sectorSize,
            phase = map.CurrentPhase.ToString(),
            rescuedBytes = map.BytesWith(BlockStatus.Finished),
            badBytes = map.BytesWith(BlockStatus.BadSector),
            ranges = ranges.Select(r => new
            {
                r.StartLba,
                r.EndLba,
                r.SectorCount,
                startByteHex = "0x" + r.StartByte.ToString("X", CultureInfo.InvariantCulture),
                r.LengthBytes,
                status = r.Status.ToString(),
            }),
        };
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static IReadOnlyList<PartitionImpactSummary> AnalyzePartitionImpact(RescueMap map, DiskLayout layout)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(layout);

        var blocks = map.Snapshot();
        var list = new List<PartitionImpactSummary>();
        foreach (var p in layout.Partitions)
        {
            long pStart = p.OffsetBytes;
            long pEnd = p.OffsetBytes + p.SizeBytes;
            long bad = 0;
            long incomplete = 0;
            int badRanges = 0;

            foreach (var b in blocks)
            {
                if (b.Status == BlockStatus.Finished || b.End <= pStart || b.Position >= pEnd)
                    continue;
                long overlap = Math.Min(b.End, pEnd) - Math.Max(b.Position, pStart);
                if (overlap <= 0)
                    continue;

                if (b.Status == BlockStatus.BadSector)
                {
                    bad += overlap;
                    badRanges++;
                }
                else
                {
                    incomplete += overlap;
                }
            }

            list.Add(new PartitionImpactSummary(p, bad, incomplete, badRanges));
        }

        return list;
    }

    /// <summary>Cross-references every non-directory file's physical disk extents against a <see cref="RescueMap"/>.</summary>
    public static IReadOnlyList<FileImpactEntry> AnalyzeFileImpact(RescueMap map, PartitionEntry partition, IReadOnlyList<FsEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(entries);

        var problemBlocks = map.Snapshot().Where(b => b.Status != BlockStatus.Finished).ToArray();
        var result = new List<FileImpactEntry>(entries.Count);

        foreach (var entry in entries)
        {
            if (entry.IsDirectory || entry.Size <= 0 || entry.ResidentData is not null || entry.Extents.Count == 0 || problemBlocks.Length == 0)
            {
                result.Add(new FileImpactEntry(entry, FileImpactStatus.Clean, 0, 0));
                continue;
            }

            long damaged = 0;
            long incomplete = 0;
            long remaining = entry.Size;

            foreach (var extent in entry.Extents)
            {
                long extLen = Math.Min(extent.Length, remaining);
                remaining -= extLen;
                if (extent.IsSparse || extLen <= 0)
                    continue;

                long absStart = partition.OffsetBytes + extent.VolumeOffset;
                long absEnd = absStart + extLen;

                int idx = LowerBound(problemBlocks, absStart);
                for (int i = idx; i < problemBlocks.Length; i++)
                {
                    var b = problemBlocks[i];
                    if (b.Position >= absEnd)
                        break;
                    long overlap = Math.Min(b.End, absEnd) - Math.Max(b.Position, absStart);
                    if (overlap <= 0)
                        continue;

                    if (b.Status == BlockStatus.BadSector)
                        damaged += overlap;
                    else
                        incomplete += overlap;
                }

                if (remaining <= 0)
                    break;
            }

            var status = damaged > 0
                ? FileImpactStatus.Damaged
                : incomplete > 0 ? FileImpactStatus.Incomplete : FileImpactStatus.Clean;
            result.Add(new FileImpactEntry(entry, status, damaged, incomplete));
        }

        return result;
    }

    public static string ExportFileImpactCsv(IEnumerable<FileImpactEntry> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Path,SizeBytes,Deleted,ImpactStatus,DamagedBytes,DamagedPercent,IncompleteBytes");
        foreach (var item in items)
        {
            string escapedPath = "\"" + item.Entry.Path.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{escapedPath},{item.Entry.Size},{item.Entry.IsDeleted},{item.Status},{item.DamagedBytes},{item.DamagedPercent:0.00},{item.IncompleteBytes}"));
        }

        return sb.ToString();
    }

    private static int LowerBound(RescueBlock[] blocks, long offset)
    {
        int lo = 0;
        int hi = blocks.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (blocks[mid].End <= offset)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }
}
