using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.FileSystems;

/// <summary>Read-only FAT12 / FAT16 / FAT32 reader with long-file-name and deleted-entry support.</summary>
public sealed class FatReader : FileSystemReaderBase
{
    private const long MaxDirectoryBytes = 64L * 1024 * 1024;

    private readonly int _bps;
    private readonly int _spc;
    private readonly int _reserved;
    private readonly int _numFats;
    private readonly int _rootEntries;
    private readonly long _fatSectors;
    private readonly long _totalSectors;
    private readonly uint _rootCluster;
    private readonly long _firstDataSector;
    private readonly long _clusterCount;
    private readonly FileSystemKind _kind;
    private readonly string _bpbLabel;
    private readonly byte[] _fatWindow = new byte[64 * 1024];
    private long _fatWindowStart = -1;
    private int _fatWindowLength;
    private string? _rootLabel;

    public FatReader(Stream volume)
        : base(volume)
    {
        var boot = new byte[512];
        volume.ReadExactlyAt(0, boot);
        _bps = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
        _spc = boot[13];
        _reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(14));
        _numFats = boot[16];
        _rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(17));
        ushort tot16 = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(19));
        ushort fat16 = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(22));
        uint tot32 = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(32));
        uint fat32 = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(36));

        if (_bps is not (512 or 1024 or 2048 or 4096) || _spc == 0 || _reserved == 0 || _numFats == 0)
            throw new InvalidDataException("Invalid FAT BIOS parameter block.");

        _fatSectors = fat16 != 0 ? fat16 : fat32;
        _totalSectors = tot16 != 0 ? tot16 : tot32;
        long rootDirSectors = ((_rootEntries * 32L) + (_bps - 1)) / _bps;
        _firstDataSector = _reserved + (_numFats * _fatSectors) + rootDirSectors;
        _clusterCount = Math.Max(0, (_totalSectors - _firstDataSector) / _spc);
        _kind = ClassifyByClusters(_clusterCount);
        _rootCluster = _kind == FileSystemKind.Fat32 ? BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(44)) : 0;
        int labelOffset = _kind == FileSystemKind.Fat32 ? 71 : 43;
        _bpbLabel = Encoding.ASCII.GetString(boot, labelOffset, 11).Trim();
    }

    public override FileSystemKind Kind => _kind;

    public override string VolumeLabel => _rootLabel ?? (_bpbLabel is "NO NAME" ? string.Empty : _bpbLabel);

    public override long ClusterSize => (long)_spc * _bps;

    public override IReadOnlyList<KeyValuePair<string, string>> Details =>
    [
        new("File system", FileSystemDetector.Describe(_kind)),
        new("Bytes per sector", _bps.ToString(CultureInfo.InvariantCulture)),
        new("Cluster size", Formatting.ByteSize.Format(ClusterSize)),
        new("Clusters", _clusterCount.ToString("N0", CultureInfo.InvariantCulture)),
        new("Reserved sectors", _reserved.ToString(CultureInfo.InvariantCulture)),
        new("FAT copies", _numFats.ToString(CultureInfo.InvariantCulture)),
        new("Sectors per FAT", _fatSectors.ToString("N0", CultureInfo.InvariantCulture)),
        new("Root directory", _kind == FileSystemKind.Fat32 ? "cluster " + _rootCluster.ToString(CultureInfo.InvariantCulture) : _rootEntries + " fixed entries"),
        new("Volume label", VolumeLabel),
    ];

    public static FileSystemKind ClassifyFat(ReadOnlySpan<byte> boot)
    {
        int bps = BinaryPrimitives.ReadUInt16LittleEndian(boot[11..]);
        int spc = boot[13];
        if (bps == 0 || spc == 0)
            return FileSystemKind.Unknown;
        long reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot[14..]);
        long fats = boot[16];
        long rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot[17..]);
        long tot16 = BinaryPrimitives.ReadUInt16LittleEndian(boot[19..]);
        long fat16 = BinaryPrimitives.ReadUInt16LittleEndian(boot[22..]);
        long tot32 = BinaryPrimitives.ReadUInt32LittleEndian(boot[32..]);
        long fat32 = BinaryPrimitives.ReadUInt32LittleEndian(boot[36..]);
        long fatSz = fat16 != 0 ? fat16 : fat32;
        long total = tot16 != 0 ? tot16 : tot32;
        long rootSectors = ((rootEntries * 32) + (bps - 1)) / bps;
        long clusters = (total - (reserved + (fats * fatSz) + rootSectors)) / spc;
        return clusters <= 0 ? FileSystemKind.Unknown : ClassifyByClusters(clusters);
    }

    private static FileSystemKind ClassifyByClusters(long clusters)
        => clusters < 4085 ? FileSystemKind.Fat12 : clusters < 65525 ? FileSystemKind.Fat16 : FileSystemKind.Fat32;

    public override IReadOnlyList<FsEntry> ReadEntries(FsScanOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var result = new List<FsEntry>();
        var visited = new HashSet<long>();
        byte[] root = _kind == FileSystemKind.Fat32 ? ReadChainData(_rootCluster, MaxDirectoryBytes) : ReadFixedRoot();
        if (_kind == FileSystemKind.Fat32)
            visited.Add(_rootCluster);
        ParseDirectory(root, string.Empty, 0, options, result, visited, progress, cancellationToken);
        return result;
    }

    private void ParseDirectory(byte[] data, string parentPath, int depth, FsScanOptions options, List<FsEntry> result, HashSet<long> visited, IProgress<int>? progress, CancellationToken ct)
    {
        var lfnParts = new List<string>();
        byte lfnChecksum = 0;
        var subDirs = new List<(uint Cluster, string Path)>();

        for (int off = 0; off + 32 <= data.Length; off += 32)
        {
            ct.ThrowIfCancellationRequested();
            if (result.Count >= options.MaxEntries)
                return;

            var e = data.AsSpan(off, 32);
            byte first = e[0];
            if (first == 0x00)
                break;

            byte attr = e[11];
            bool deleted = first == 0xE5;

            if (attr == 0x0F)
            {
                if (!deleted && (first & 0x40) != 0)
                    lfnParts.Clear();
                lfnParts.Add(ReadLfnChars(e));
                lfnChecksum = e[13];
                continue;
            }

            if ((attr & 0x08) != 0)
            {
                if (!deleted && depth == 0 && (attr & 0x10) == 0)
                    _rootLabel = Encoding.ASCII.GetString(e[..11]).Trim();
                lfnParts.Clear();
                continue;
            }

            string shortName = FormatShortName(e, deleted);
            string name = shortName;
            if (lfnParts.Count > 0)
            {
                lfnParts.Reverse();
                string lfn = string.Concat(lfnParts);
                if (lfn.Length > 0 && (deleted || lfnChecksum == ShortNameChecksum(e[..11])))
                    name = lfn;
                lfnParts.Clear();
            }

            if (name is "." or "..")
                continue;
            if (deleted && !options.IncludeDeleted)
                continue;

            bool isDir = (attr & 0x10) != 0;
            uint cluster = BinaryPrimitives.ReadUInt16LittleEndian(e[26..]);
            if (_kind == FileSystemKind.Fat32)
                cluster |= (uint)BinaryPrimitives.ReadUInt16LittleEndian(e[20..]) << 16;
            long size = isDir ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(e[28..]);
            string path = CombinePath(parentPath, name);

            IReadOnlyList<FsExtent> extents = [];
            string? note = null;
            if (!isDir && size > 0 && cluster >= 2)
            {
                if (deleted)
                {
                    extents = [new FsExtent(ClusterOffset(cluster), size)];
                    note = "Deleted - contiguous clusters assumed (FAT chain is cleared on delete).";
                }
                else
                {
                    extents = BuildExtents(cluster, size);
                }
            }

            result.Add(new FsEntry
            {
                Name = name,
                Path = path,
                IsDirectory = isDir,
                IsDeleted = deleted,
                Size = size,
                Id = cluster,
                Created = FromDos(BinaryPrimitives.ReadUInt16LittleEndian(e[16..]), BinaryPrimitives.ReadUInt16LittleEndian(e[14..])),
                Modified = FromDos(BinaryPrimitives.ReadUInt16LittleEndian(e[24..]), BinaryPrimitives.ReadUInt16LittleEndian(e[22..])),
                Extents = extents,
                Note = note,
            });

            if (result.Count % 1000 == 0)
                progress?.Report(result.Count);

            if (isDir && !deleted && cluster >= 2 && depth + 1 < options.MaxDepth && visited.Add(cluster))
                subDirs.Add((cluster, path));
        }

        foreach (var (cluster, path) in subDirs)
        {
            byte[] sub;
            try
            {
                sub = ReadChainData(cluster, MaxDirectoryBytes);
            }
            catch (IOException)
            {
                continue;
            }

            ParseDirectory(sub, path, depth + 1, options, result, visited, progress, ct);
        }
    }

    private static string ReadLfnChars(ReadOnlySpan<byte> e)
    {
        Span<char> chars = stackalloc char[13];
        int n = 0;
        ReadOnlySpan<int> offsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        foreach (int o in offsets)
        {
            char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(e[o..]);
            if (c is '\0' or '\uFFFF')
                break;
            chars[n++] = c;
        }

        return new string(chars[..n]);
    }

    private static string FormatShortName(ReadOnlySpan<byte> e, bool deleted)
    {
        Span<byte> raw = stackalloc byte[11];
        e[..11].CopyTo(raw);
        if (deleted)
            raw[0] = (byte)'_';
        else if (raw[0] == 0x05)
            raw[0] = 0xE5;

        byte caseFlags = e[12];
        string baseName = Encoding.Latin1.GetString(raw[..8]).TrimEnd();
        string ext = Encoding.Latin1.GetString(raw.Slice(8, 3)).TrimEnd();
        if ((caseFlags & 0x08) != 0)
            baseName = baseName.ToLowerInvariant();
        if ((caseFlags & 0x10) != 0)
            ext = ext.ToLowerInvariant();
        return ext.Length == 0 ? baseName : baseName + "." + ext;
    }

    internal static byte ShortNameChecksum(ReadOnlySpan<byte> name11)
    {
        byte sum = 0;
        foreach (byte b in name11)
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
        return sum;
    }

    private byte[] ReadFixedRoot()
    {
        long offset = (_reserved + (_numFats * _fatSectors)) * _bps;
        var data = new byte[_rootEntries * 32];
        int n = Volume.ReadAtMost(offset, data);
        return n == data.Length ? data : data[..n];
    }

    private long ClusterOffset(uint cluster) => (_firstDataSector + ((long)(cluster - 2) * _spc)) * _bps;

    private bool IsValidCluster(uint value) => value >= 2 && value < _clusterCount + 2;

    private uint ReadFatEntry(uint cluster)
    {
        long fatStart = (long)_reserved * _bps;
        switch (_kind)
        {
            case FileSystemKind.Fat32:
                return ReadFatUInt32(fatStart + (cluster * 4L)) & 0x0FFFFFFF;
            case FileSystemKind.Fat16:
                return ReadFatUInt16(fatStart + (cluster * 2L));
            default:
                ushort v = ReadFatUInt16(fatStart + (cluster * 3L / 2));
                return (cluster & 1) != 0 ? (uint)(v >> 4) : (uint)(v & 0x0FFF);
        }
    }

    private ushort ReadFatUInt16(long offset) => BinaryPrimitives.ReadUInt16LittleEndian(FatBytes(offset, 2));

    private uint ReadFatUInt32(long offset) => BinaryPrimitives.ReadUInt32LittleEndian(FatBytes(offset, 4));

    private ReadOnlySpan<byte> FatBytes(long offset, int count)
    {
        if (_fatWindowStart < 0 || offset < _fatWindowStart || offset + count > _fatWindowStart + _fatWindowLength)
        {
            _fatWindowStart = offset - (offset % _bps);
            _fatWindowLength = Volume.ReadAtMost(_fatWindowStart, _fatWindow);
            if (offset + count > _fatWindowStart + _fatWindowLength)
                throw new IOException("FAT entry lies beyond the end of the volume.");
        }

        return _fatWindow.AsSpan((int)(offset - _fatWindowStart), count);
    }

    private List<uint> Chain(uint start)
    {
        var chain = new List<uint>();
        uint c = start;
        long guard = _clusterCount + 2;
        while (IsValidCluster(c) && chain.Count < guard)
        {
            chain.Add(c);
            c = ReadFatEntry(c);
        }

        return chain;
    }

    private byte[] ReadChainData(uint start, long maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[ClusterSize];
        foreach (uint c in Chain(start))
        {
            if (ms.Length + buffer.Length > maxBytes)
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
        long runStart = -1;
        long runLength = 0;
        foreach (uint c in Chain(start))
        {
            if (remaining <= 0)
                break;
            long off = ClusterOffset(c);
            long len = Math.Min(ClusterSize, remaining);
            if (runStart >= 0 && runStart + runLength == off)
            {
                runLength += len;
            }
            else
            {
                if (runStart >= 0)
                    extents.Add(new FsExtent(runStart, runLength));
                runStart = off;
                runLength = len;
            }

            remaining -= len;
        }

        if (runStart >= 0)
            extents.Add(new FsExtent(runStart, runLength));
        return extents;
    }
}
