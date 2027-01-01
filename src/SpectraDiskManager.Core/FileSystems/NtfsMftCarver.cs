using System.Buffers.Binary;
using System.Globalization;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.FileSystems;

/// <summary>
/// Read-only deep NTFS MFT record carver. Sweeps a partition or raw region for valid 1024-byte
/// <c>FILE</c> MFT records when the NTFS boot sector or $MFT record 0 is wiped or damaged.
/// </summary>
public sealed class NtfsMftCarver : FileSystemReaderBase
{
    private const long RootRecord = 5;
    private const int ChunkBytes = 4 * 1024 * 1024;

    private readonly long _clusterSize;
    private readonly int _recordSize;

    public NtfsMftCarver(Stream region, long clusterSize = 4096, int recordSize = 1024)
        : base(region)
    {
        if (clusterSize is < 512 or > 65536 || (clusterSize & (clusterSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(clusterSize));
        if (recordSize is not (1024 or 4096))
            throw new ArgumentOutOfRangeException(nameof(recordSize));

        _clusterSize = clusterSize;
        _recordSize = recordSize;
    }

    public override FileSystemKind Kind => FileSystemKind.Ntfs;

    public override string VolumeLabel => "Carved NTFS MFT";

    public override long ClusterSize => _clusterSize;

    public override IReadOnlyList<KeyValuePair<string, string>> Details =>
    [
        new("Mode", "Deep MFT Record Carver (boot-sector independent)"),
        new("Assumed cluster size", Formatting.ByteSize.Format(_clusterSize)),
        new("MFT record size", _recordSize.ToString(CultureInfo.InvariantCulture) + " bytes"),
        new("Region length", Formatting.ByteSize.Format(Volume.Length)),
    ];

    public override IReadOnlyList<FsEntry> ReadEntries(FsScanOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        var records = new List<NtfsRecord>();
        var names = new Dictionary<long, (string Name, long Parent)>();
        var seenRecordNumbers = new HashSet<long>();
        var buffer = new byte[ChunkBytes + _recordSize];
        var recordCopy = new byte[_recordSize];

        long pos = 0;
        long total = Volume.Length;
        long syntheticId = 10_000_000;

        while (pos < total && records.Count < options.MaxEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = Volume.ReadAtMost(pos, buffer);
            if (n < _recordSize)
                break;

            int scanLimit = Math.Min(ChunkBytes, n - _recordSize + 512);
            for (int off = 0; off + _recordSize <= n && off < scanLimit; off += 512)
            {
                if (!buffer.AsSpan(off, 4).SequenceEqual("FILE"u8))
                    continue;

                Buffer.BlockCopy(buffer, off, recordCopy, 0, _recordSize);
                // MFT record self-number is at offset 44 in NTFS 3.1+ (0 in older versions or uninitialized).
                uint storedId = BinaryPrimitives.ReadUInt32LittleEndian(recordCopy.AsSpan(44));
                long recId = storedId > 0 ? storedId : syntheticId++;

                var parsed = NtfsReader.ParseRecord(recordCopy, recId);
                if (parsed is null || parsed.BaseRecord != 0 || string.IsNullOrWhiteSpace(parsed.Name))
                    continue;

                if (!parsed.InUse && !options.IncludeDeleted)
                    continue;
                if (storedId > 0 && !seenRecordNumbers.Add(storedId))
                    continue;

                names[recId] = (parsed.Name, parsed.ParentRecord);
                if (storedId > 0 && storedId < 16 && !options.IncludeSystemFiles)
                    continue;
                if (storedId == RootRecord)
                    continue;

                records.Add(parsed);
                if (records.Count % 500 == 0)
                    progress?.Report(records.Count);
                if (records.Count >= options.MaxEntries)
                    break;
            }

            pos += ChunkBytes;
        }

        var pathCache = new Dictionary<long, string> { [RootRecord] = string.Empty };
        var result = new List<FsEntry>(records.Count);
        foreach (var rec in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string parentPath = ResolvePath(rec.ParentRecord, names, pathCache);
            string path = CombinePath(parentPath, rec.Name!);
            if (!options.IncludeSystemFiles && parentPath.Length == 0 && rec.Name!.StartsWith('$'))
                continue;

            var extents = new List<FsExtent>();
            if (!rec.IsDirectory)
            {
                foreach (var run in rec.Runs.OrderBy(r => r.Vcn))
                {
                    long len = run.Length * _clusterSize;
                    long off = run.IsSparse ? -1 : run.Lcn * _clusterSize;
                    extents.Add(new FsExtent(off, len));
                }
            }

            string note = rec.ResidentData is not null
                ? (rec.InUse ? "Deep-carved resident MFT record." : "Deep-carved deleted resident MFT record.")
                : string.Create(CultureInfo.InvariantCulture, $"Deep-carved MFT record (cluster size {Formatting.ByteSize.Format(_clusterSize)} assumed).");

            result.Add(new FsEntry
            {
                Name = rec.Name!,
                Path = path,
                IsDirectory = rec.IsDirectory,
                IsDeleted = !rec.InUse,
                Size = rec.IsDirectory ? 0 : rec.DataSize,
                Id = rec.Number,
                Created = rec.Created,
                Modified = rec.Modified,
                ResidentData = rec.IsDirectory ? null : rec.ResidentData,
                Extents = extents,
                Note = note,
            });
        }

        progress?.Report(result.Count);
        return result;
    }

    private static string ResolvePath(long record, Dictionary<long, (string Name, long Parent)> names, Dictionary<long, string> cache)
    {
        if (cache.TryGetValue(record, out var cached))
            return cached;

        var chain = new List<long>();
        long cur = record;
        string basePath = "\\$Carved";
        while (chain.Count < 128)
        {
            if (cache.TryGetValue(cur, out var known))
            {
                basePath = known;
                break;
            }

            if (!names.TryGetValue(cur, out var info) || chain.Contains(cur))
                break;
            chain.Add(cur);
            cur = info.Parent;
        }

        string path = basePath;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            path = CombinePath(path, names[chain[i]].Name);
            cache[chain[i]] = path;
        }

        cache[record] = path;
        return path;
    }
}
