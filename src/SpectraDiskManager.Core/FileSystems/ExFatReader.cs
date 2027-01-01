using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.FileSystems;

/// <summary>Read-only exFAT reader (directory entry sets, NoFatChain streams, deleted entry sets).</summary>
public sealed class ExFatReader : FileSystemReaderBase
{
    private const long MaxDirectoryBytes = 256L * 1024 * 1024;

    private readonly int _bytesPerSector;
    private readonly long _clusterSize;
    private readonly long _fatOffset;
    private readonly long _heapOffset;
    private readonly uint _clusterCount;
    private readonly uint _rootCluster;
    private readonly uint _serial;
    private readonly ushort _revision;
    private string _label = string.Empty;

    public ExFatReader(Stream volume)
        : base(volume)
    {
        var boot = new byte[512];
        volume.ReadExactlyAt(0, boot);
        if (!boot.AsSpan(3, 8).SequenceEqual("EXFAT   "u8))
            throw new InvalidDataException("Not an exFAT boot sector.");

        int bpsShift = boot[108];
        int spcShift = boot[109];
        if (bpsShift is < 9 or > 12 || bpsShift + spcShift > 25)
            throw new InvalidDataException("Invalid exFAT sector / cluster shift.");

        _bytesPerSector = 1 << bpsShift;
        _clusterSize = 1L << (bpsShift + spcShift);
        _fatOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(80)) << bpsShift;
        _heapOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(88)) << bpsShift;
        _clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(92));
        _rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(96));
        _serial = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(100));
        _revision = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(104));
    }

    public override FileSystemKind Kind => FileSystemKind.ExFat;

    public override string VolumeLabel => _label;

    public override long ClusterSize => _clusterSize;

    public override IReadOnlyList<KeyValuePair<string, string>> Details =>
    [
        new("File system", "exFAT " + (_revision >> 8).ToString(CultureInfo.InvariantCulture) + "." + (_revision & 0xFF).ToString("00", CultureInfo.InvariantCulture)),
        new("Bytes per sector", _bytesPerSector.ToString(CultureInfo.InvariantCulture)),
        new("Cluster size", Formatting.ByteSize.Format(_clusterSize)),
        new("Clusters", _clusterCount.ToString("N0", CultureInfo.InvariantCulture)),
        new("Root directory cluster", _rootCluster.ToString(CultureInfo.InvariantCulture)),
        new("Serial number", _serial.ToString("X8", CultureInfo.InvariantCulture)),
        new("Volume label", _label),
    ];

    public override IReadOnlyList<FsEntry> ReadEntries(FsScanOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var result = new List<FsEntry>();
        var visited = new HashSet<uint> { _rootCluster };
        byte[] root = ReadData(_rootCluster, MaxDirectoryBytes, noFatChain: false);
        ParseDirectory(root, string.Empty, 0, true, options, result, visited, progress, cancellationToken);
        return result;
    }

    private void ParseDirectory(byte[] data, string parentPath, int depth, bool isRoot, FsScanOptions options, List<FsEntry> result, HashSet<uint> visited, IProgress<int>? progress, CancellationToken ct)
    {
        var subDirs = new List<(uint Cluster, long Length, bool NoFatChain, string Path)>();
        for (int off = 0; off + 32 <= data.Length; off += 32)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Count >= options.MaxEntries)
                return;

            byte type = data[off];
            if (type == 0x00)
                break;

            if (type == 0x83 && isRoot)
            {
                int count = Math.Min((int)data[off + 1], 11);
                _label = Encoding.Unicode.GetString(data, off + 2, count * 2);
                continue;
            }

            if ((type & 0x7F) != 0x05)
                continue;

            bool deleted = (type & 0x80) == 0;
            if (deleted && !options.IncludeDeleted)
                continue;

            int secondaryCount = data[off + 1];
            if (secondaryCount < 2 || off + ((secondaryCount + 1) * 32) > data.Length)
                continue;

            var file = data.AsSpan(off, 32);
            ushort attributes = BinaryPrimitives.ReadUInt16LittleEndian(file[4..]);
            uint created = BinaryPrimitives.ReadUInt32LittleEndian(file[8..]);
            uint modified = BinaryPrimitives.ReadUInt32LittleEndian(file[12..]);

            var stream = data.AsSpan(off + 32, 32);
            if ((stream[0] & 0x7F) != 0x40)
                continue;
            bool noFatChain = (stream[1] & 0x02) != 0;
            int nameLength = stream[3];
            uint firstCluster = BinaryPrimitives.ReadUInt32LittleEndian(stream[20..]);
            long dataLength = (long)BinaryPrimitives.ReadUInt64LittleEndian(stream[24..]);

            var name = new StringBuilder(nameLength);
            for (int s = 2; s <= secondaryCount && name.Length < nameLength; s++)
            {
                var nameEntry = data.AsSpan(off + (s * 32), 32);
                if ((nameEntry[0] & 0x7F) != 0x41)
                    break;
                for (int c = 0; c < 15 && name.Length < nameLength; c++)
                    name.Append((char)BinaryPrimitives.ReadUInt16LittleEndian(nameEntry[(2 + (c * 2))..]));
            }

            off += secondaryCount * 32;
            if (name.Length == 0)
                continue;

            bool isDir = (attributes & 0x10) != 0;
            string path = CombinePath(parentPath, name.ToString());
            IReadOnlyList<FsExtent> extents = [];
            string? note = null;
            if (!isDir && dataLength > 0 && firstCluster >= 2)
            {
                if (noFatChain || deleted)
                {
                    extents = [new FsExtent(ClusterOffset(firstCluster), dataLength)];
                    if (deleted && !noFatChain)
                        note = "Deleted fragmented file - contiguous clusters assumed.";
                }
                else
                {
                    extents = BuildExtents(firstCluster, dataLength);
                }
            }

            result.Add(new FsEntry
            {
                Name = name.ToString(),
                Path = path,
                IsDirectory = isDir,
                IsDeleted = deleted,
                Size = isDir ? 0 : dataLength,
                Id = firstCluster,
                Created = FromDos((ushort)(created >> 16), (ushort)(created & 0xFFFF), file[20]),
                Modified = FromDos((ushort)(modified >> 16), (ushort)(modified & 0xFFFF), file[21]),
                Extents = extents,
                Note = note,
            });

            if (result.Count % 1000 == 0)
                progress?.Report(result.Count);

            if (isDir && !deleted && firstCluster >= 2 && depth + 1 < options.MaxDepth && visited.Add(firstCluster))
                subDirs.Add((firstCluster, dataLength, noFatChain, path));
        }

        foreach (var (cluster, length, noFat, path) in subDirs)
        {
            byte[] sub;
            try
            {
                sub = ReadData(cluster, Math.Min(length <= 0 ? MaxDirectoryBytes : length, MaxDirectoryBytes), noFat);
            }
            catch (IOException)
            {
                continue;
            }

            ParseDirectory(sub, path, depth + 1, false, options, result, visited, progress, ct);
        }
    }

    private long ClusterOffset(uint cluster) => _heapOffset + ((long)(cluster - 2) * _clusterSize);

    private bool IsValidCluster(uint c) => c >= 2 && c < _clusterCount + 2;

    private uint ReadFat(uint cluster)
    {
        Span<byte> b = stackalloc byte[4];
        Volume.ReadExactlyAt(_fatOffset + (cluster * 4L), b);
        return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    private List<uint> Chain(uint start, long maxClusters)
    {
        var chain = new List<uint>();
        uint c = start;
        while (IsValidCluster(c) && chain.Count < maxClusters)
        {
            chain.Add(c);
            c = ReadFat(c);
        }

        return chain;
    }

    private byte[] ReadData(uint start, long length, bool noFatChain)
    {
        long clusters = Math.Max(1, (length + _clusterSize - 1) / _clusterSize);
        using var ms = new MemoryStream();
        var buffer = new byte[_clusterSize];
        IEnumerable<uint> list = noFatChain
            ? Enumerable.Range(0, (int)Math.Min(clusters, int.MaxValue)).Select(i => start + (uint)i)
            : Chain(start, clusters);
        foreach (uint c in list)
        {
            if (!IsValidCluster(c) || ms.Length >= length)
                break;
            int n = Volume.ReadAtMost(ClusterOffset(c), buffer);
            ms.Write(buffer, 0, n);
            if (n < buffer.Length)
                break;
        }

        return ms.ToArray();
    }

    private List<FsExtent> BuildExtents(uint start, long size)
    {
        var extents = new List<FsExtent>();
        long remaining = size;
        long clusters = (size + _clusterSize - 1) / _clusterSize;
        foreach (uint c in Chain(start, clusters))
        {
            long off = ClusterOffset(c);
            long len = Math.Min(_clusterSize, remaining);
            if (extents.Count > 0 && extents[^1].VolumeOffset + extents[^1].Length == off)
                extents[^1] = extents[^1] with { Length = extents[^1].Length + len };
            else
                extents.Add(new FsExtent(off, len));
            remaining -= len;
            if (remaining <= 0)
                break;
        }

        return extents;
    }
}
