using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.FileSystems;

internal readonly record struct DataRun(long Vcn, long Lcn, long Length)
{
    public bool IsSparse => Lcn < 0;
}

internal static class NtfsStructures
{
    public const uint AttrStandardInformation = 0x10;
    public const uint AttrAttributeList = 0x20;
    public const uint AttrFileName = 0x30;
    public const uint AttrVolumeName = 0x60;
    public const uint AttrData = 0x80;
    public const uint AttrEnd = 0xFFFFFFFF;

    /// <summary>Applies the NTFS update-sequence-array fixups (512-byte stride). Returns false for torn / corrupt records.</summary>
    public static bool ApplyFixups(Span<byte> record)
    {
        if (record.Length < 48)
            return false;
        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        if (usaCount == 0 || usaOffset + (usaCount * 2) > record.Length)
            return false;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(record[usaOffset..]);
        for (int i = 1; i < usaCount; i++)
        {
            int pos = (i * 512) - 2;
            if (pos + 2 > record.Length)
                break;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[pos..]) != usn)
                return false;
            record.Slice(usaOffset + (i * 2), 2).CopyTo(record.Slice(pos, 2));
        }

        return true;
    }

    /// <summary>Decodes an NTFS mapping-pairs (data run) array.</summary>
    public static List<DataRun> DecodeDataRuns(ReadOnlySpan<byte> data, long startVcn)
    {
        var runs = new List<DataRun>();
        long vcn = startVcn;
        long lcn = 0;
        int i = 0;
        while (i < data.Length)
        {
            byte header = data[i++];
            if (header == 0)
                break;
            int lenSize = header & 0x0F;
            int offSize = header >> 4;
            if (lenSize is 0 or > 8 || offSize > 8 || i + lenSize + offSize > data.Length)
                break;

            long length = 0;
            for (int k = 0; k < lenSize; k++)
                length |= (long)data[i + k] << (8 * k);
            i += lenSize;
            if (length <= 0)
                break;

            if (offSize == 0)
            {
                runs.Add(new DataRun(vcn, -1, length));
            }
            else
            {
                long delta = 0;
                for (int k = 0; k < offSize; k++)
                    delta |= (long)data[i + k] << (8 * k);
                if (offSize < 8 && (data[i + offSize - 1] & 0x80) != 0)
                    delta |= -1L << (8 * offSize);
                i += offSize;
                lcn += delta;
                runs.Add(new DataRun(vcn, lcn, length));
            }

            vcn += length;
        }

        return runs;
    }

    public static DateTime? FromFileTime(long value)
    {
        if (value <= 0 || value >= 2650467743999999999L)
            return null;
        return DateTime.FromFileTimeUtc(value).ToLocalTime();
    }
}

internal sealed class NtfsRecord
{
    public long Number { get; init; }

    public bool InUse { get; init; }

    public bool IsDirectory { get; init; }

    public long BaseRecord { get; init; }

    public string? Name { get; set; }

    public byte NameSpace { get; set; } = 255;

    public long ParentRecord { get; set; } = -1;

    public DateTime? Created { get; set; }

    public DateTime? Modified { get; set; }

    public bool HasUnnamedData { get; set; }

    public long DataSize { get; set; }

    public byte[]? ResidentData { get; set; }

    public List<DataRun> Runs { get; } = [];

    public bool Compressed { get; set; }

    public bool Encrypted { get; set; }

    public byte[]? AttributeListResident { get; set; }

    public List<DataRun>? AttributeListRuns { get; set; }

    public long AttributeListSize { get; set; }

    public string? VolumeName { get; set; }

    public bool HasAttributeList => AttributeListResident is not null || AttributeListRuns is not null;
}

/// <summary>Read-only NTFS reader: walks the $MFT, resolves paths and lists live and deleted files.</summary>
public sealed class NtfsReader : FileSystemReaderBase
{
    private const long RootRecord = 5;
    private const int MaxAttributeListBytes = 16 * 1024 * 1024;

    private readonly int _bytesPerSector;
    private readonly long _clusterSize;
    private readonly long _mftLcn;
    private readonly long _mftMirrorLcn;
    private readonly int _recordSize;
    private readonly long _totalSectors;
    private readonly ulong _serial;
    private readonly List<DataRun> _mftRuns;
    private readonly long _mftSize;
    private readonly string _label = string.Empty;

    public NtfsReader(Stream volume)
        : base(volume)
    {
        var boot = new byte[512];
        volume.ReadExactlyAt(0, boot);
        if (!boot.AsSpan(3, 8).SequenceEqual("NTFS    "u8))
            throw new InvalidDataException("Not an NTFS boot sector.");

        _bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
        int spcRaw = boot[13];
        long spc = spcRaw <= 0x80 ? spcRaw : 1L << (256 - spcRaw);
        if (_bytesPerSector is not (512 or 1024 or 2048 or 4096) || spc == 0)
            throw new InvalidDataException("Invalid NTFS geometry.");

        _clusterSize = _bytesPerSector * spc;
        _totalSectors = (long)BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(40));
        _mftLcn = (long)BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(48));
        _mftMirrorLcn = (long)BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(56));
        sbyte cpr = unchecked((sbyte)boot[64]);
        _recordSize = cpr > 0 ? (int)(cpr * _clusterSize) : 1 << -cpr;
        _serial = BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(72));
        if (_recordSize is < 256 or > 65536)
            throw new InvalidDataException("Invalid NTFS MFT record size.");

        // Bootstrap: $MFT record 0 lives at the start of the MFT.
        _mftRuns = [new DataRun(0, _mftLcn, Math.Max(1, (16L * _recordSize) / _clusterSize))];
        var mft = ReadRecord(0) ?? TryMirror() ?? throw new InvalidDataException("$MFT record 0 is unreadable or corrupt (and $MFTMirr too).");
        if (mft.HasAttributeList)
            ResolveAttributeList(mft);
        if (mft.Runs.Count == 0)
            throw new InvalidDataException("$MFT has no data runs.");
        _mftRuns = mft.Runs.OrderBy(r => r.Vcn).ToList();
        _mftSize = mft.DataSize > 0 ? mft.DataSize : _mftRuns.Sum(r => r.Length) * _clusterSize;

        var volumeRecord = ReadRecord(3);
        _label = volumeRecord?.VolumeName ?? string.Empty;
    }

    public override FileSystemKind Kind => FileSystemKind.Ntfs;

    public override string VolumeLabel => _label;

    public override long ClusterSize => _clusterSize;

    public long MftRecordCount => _mftSize / _recordSize;

    public override IReadOnlyList<KeyValuePair<string, string>> Details =>
    [
        new("File system", "NTFS"),
        new("Bytes per sector", _bytesPerSector.ToString(CultureInfo.InvariantCulture)),
        new("Cluster size", Formatting.ByteSize.Format(_clusterSize)),
        new("Total sectors", _totalSectors.ToString("N0", CultureInfo.InvariantCulture)),
        new("$MFT cluster", _mftLcn.ToString("N0", CultureInfo.InvariantCulture)),
        new("$MFTMirr cluster", _mftMirrorLcn.ToString("N0", CultureInfo.InvariantCulture)),
        new("MFT record size", _recordSize.ToString(CultureInfo.InvariantCulture) + " bytes"),
        new("MFT records", MftRecordCount.ToString("N0", CultureInfo.InvariantCulture)),
        new("MFT fragments", _mftRuns.Count.ToString(CultureInfo.InvariantCulture)),
        new("Serial number", _serial.ToString("X16", CultureInfo.InvariantCulture)),
        new("Volume label", _label),
    ];

    public override IReadOnlyList<FsEntry> ReadEntries(FsScanOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var records = new List<NtfsRecord>();
        var names = new Dictionary<long, (string Name, long Parent)>();
        long count = MftRecordCount;

        for (long n = 0; n < count; n++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (n % 4096 == 0)
                progress?.Report((int)Math.Min(int.MaxValue, n));

            NtfsRecord? rec;
            try
            {
                rec = ReadRecord(n);
            }
            catch (IOException)
            {
                continue;
            }

            if (rec is null || rec.BaseRecord != 0 || rec.Name is null)
                continue;
            if (!rec.InUse && !options.IncludeDeleted)
                continue;

            names[n] = (rec.Name, rec.ParentRecord);
            if (n < 16 && !options.IncludeSystemFiles)
                continue;
            if (n == RootRecord)
                continue;
            records.Add(rec);
            if (records.Count >= options.MaxEntries)
                break;
        }

        var pathCache = new Dictionary<long, string> { [RootRecord] = string.Empty };
        var result = new List<FsEntry>(records.Count);
        foreach (var rec in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rec.HasAttributeList && !rec.HasUnnamedData)
            {
                try
                {
                    ResolveAttributeList(rec);
                }
                catch (IOException)
                {
                    // Best effort: leave extents empty.
                }
            }

            string parentPath = ResolveDirectoryPath(rec.ParentRecord, names, pathCache);
            string path = CombinePath(parentPath, rec.Name!);
            if (!options.IncludeSystemFiles && parentPath.Length == 0 && rec.Name!.StartsWith('$'))
                continue;

            var notes = new List<string>();
            if (!rec.InUse)
                notes.Add("Deleted - clusters may since have been reused.");
            if (rec.Compressed)
                notes.Add("NTFS-compressed (LZNT1): extracted data is the raw compressed stream.");
            if (rec.Encrypted)
                notes.Add("EFS-encrypted: extracted data is ciphertext.");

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
                Extents = rec.IsDirectory ? [] : ToExtents(rec.Runs),
                Note = notes.Count == 0 ? null : string.Join(" ", notes),
            });
        }

        progress?.Report(result.Count);
        return result;
    }

    private string ResolveDirectoryPath(long record, Dictionary<long, (string Name, long Parent)> names, Dictionary<long, string> cache)
    {
        if (cache.TryGetValue(record, out var cached))
            return cached;

        var chain = new List<long>();
        long current = record;
        string basePath = "\\$Orphans";
        while (chain.Count < 256)
        {
            if (cache.TryGetValue(current, out var known))
            {
                basePath = known;
                break;
            }

            if (!names.TryGetValue(current, out var info) || chain.Contains(current))
                break;
            chain.Add(current);
            current = info.Parent;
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

    private List<FsExtent> ToExtents(List<DataRun> runs)
    {
        var extents = new List<FsExtent>();
        foreach (var run in runs.OrderBy(r => r.Vcn))
        {
            long len = run.Length * _clusterSize;
            long off = run.IsSparse ? -1 : run.Lcn * _clusterSize;
            if (extents.Count > 0)
            {
                var last = extents[^1];
                bool contiguous = run.IsSparse ? last.IsSparse : !last.IsSparse && last.VolumeOffset + last.Length == off;
                if (contiguous)
                {
                    extents[^1] = last with { Length = last.Length + len };
                    continue;
                }
            }

            extents.Add(new FsExtent(off, len));
        }

        return extents;
    }

    // ------------------------------------------------------------------ MFT access

    private NtfsRecord? TryMirror()
    {
        var buffer = new byte[_recordSize];
        if (Volume.ReadAtMost(_mftMirrorLcn * _clusterSize, buffer) < _recordSize)
            return null;
        return ParseRecord(buffer, 0);
    }

    internal NtfsRecord? ReadRecord(long number)
    {
        var buffer = new byte[_recordSize];
        long mftOffset = number * _recordSize;
        int done = 0;
        while (done < _recordSize)
        {
            long logical = mftOffset + done;
            long vcn = logical / _clusterSize;
            int inCluster = (int)(logical % _clusterSize);
            var run = _mftRuns.FirstOrDefault(r => vcn >= r.Vcn && vcn < r.Vcn + r.Length);
            if (run.Length == 0 || run.IsSparse)
                return null;
            long volumeOffset = ((run.Lcn + (vcn - run.Vcn)) * _clusterSize) + inCluster;
            int piece = (int)Math.Min(_recordSize - done, _clusterSize - inCluster);
            if (Volume.ReadAtMost(volumeOffset, buffer.AsSpan(done, piece)) < piece)
                return null;
            done += piece;
        }

        return ParseRecord(buffer, number);
    }

    internal static NtfsRecord? ParseRecord(byte[] buffer, long number)
    {
        var rec = buffer.AsSpan();
        if (!rec[..4].SequenceEqual("FILE"u8) || !NtfsStructures.ApplyFixups(rec))
            return null;

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(rec[22..]);
        int firstAttr = BinaryPrimitives.ReadUInt16LittleEndian(rec[20..]);
        int used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(rec[24..]), (uint)rec.Length);
        var result = new NtfsRecord
        {
            Number = number,
            InUse = (flags & 0x0001) != 0,
            IsDirectory = (flags & 0x0002) != 0,
            BaseRecord = (long)(BinaryPrimitives.ReadUInt64LittleEndian(rec[32..]) & 0x0000FFFFFFFFFFFF),
        };

        int off = firstAttr;
        while (off + 16 <= used)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(rec[off..]);
            if (type == NtfsStructures.AttrEnd)
                break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(rec[(off + 4)..]);
            if (len < 16 || off + len > rec.Length)
                break;

            var attr = rec.Slice(off, len);
            bool nonResident = attr[8] != 0;
            int nameLength = attr[9];
            ushort attrFlags = BinaryPrimitives.ReadUInt16LittleEndian(attr[12..]);

            ReadOnlySpan<byte> value = default;
            if (!nonResident && len >= 24)
            {
                int valueLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(attr[16..]);
                int valueOff = BinaryPrimitives.ReadUInt16LittleEndian(attr[20..]);
                if (valueOff + valueLen <= len)
                    value = attr.Slice(valueOff, valueLen);
            }

            switch (type)
            {
                case NtfsStructures.AttrStandardInformation when value.Length >= 16:
                    result.Created = NtfsStructures.FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(value));
                    result.Modified = NtfsStructures.FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(value[8..]));
                    break;

                case NtfsStructures.AttrAttributeList:
                    if (!nonResident)
                    {
                        result.AttributeListResident = value.ToArray();
                    }
                    else if (len >= 64)
                    {
                        int runsOff = BinaryPrimitives.ReadUInt16LittleEndian(attr[32..]);
                        result.AttributeListSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(attr[48..]);
                        result.AttributeListRuns = runsOff < len ? NtfsStructures.DecodeDataRuns(attr[runsOff..], 0) : [];
                    }

                    break;

                case NtfsStructures.AttrFileName when value.Length >= 66:
                    byte ns = value[65];
                    int chars = value[64];
                    if (66 + (chars * 2) <= value.Length && Rank(ns) < Rank(result.NameSpace))
                    {
                        result.Name = Encoding.Unicode.GetString(value.Slice(66, chars * 2));
                        result.NameSpace = ns;
                        result.ParentRecord = (long)(BinaryPrimitives.ReadUInt64LittleEndian(value) & 0x0000FFFFFFFFFFFF);
                        result.Created ??= NtfsStructures.FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(value[8..]));
                        result.Modified ??= NtfsStructures.FromFileTime(BinaryPrimitives.ReadInt64LittleEndian(value[16..]));
                    }

                    break;

                case NtfsStructures.AttrVolumeName when !nonResident:
                    result.VolumeName = Encoding.Unicode.GetString(value);
                    break;

                case NtfsStructures.AttrData when nameLength == 0:
                    result.HasUnnamedData = true;
                    result.Compressed |= (attrFlags & 0x0001) != 0;
                    result.Encrypted |= (attrFlags & 0x4000) != 0;
                    if (!nonResident)
                    {
                        result.ResidentData = value.ToArray();
                        result.DataSize = value.Length;
                    }
                    else if (len >= 64)
                    {
                        long startVcn = (long)BinaryPrimitives.ReadUInt64LittleEndian(attr[16..]);
                        int runsOff = BinaryPrimitives.ReadUInt16LittleEndian(attr[32..]);
                        if (startVcn == 0)
                            result.DataSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(attr[48..]);
                        if (runsOff < len)
                            result.Runs.AddRange(NtfsStructures.DecodeDataRuns(attr[runsOff..], startVcn));
                    }

                    break;
            }

            off += len;
        }

        return result;
    }

    /// <summary>POSIX/Win32 names beat DOS 8.3 aliases.</summary>
    private static int Rank(byte nameSpace) => nameSpace switch
    {
        1 or 3 => 0,
        0 => 1,
        2 => 2,
        _ => 3,
    };

    /// <summary>Collects $DATA runs stored in extension records referenced by an $ATTRIBUTE_LIST.</summary>
    private void ResolveAttributeList(NtfsRecord rec)
    {
        byte[] list = rec.AttributeListResident ?? ReadNonResident(rec.AttributeListRuns ?? [], rec.AttributeListSize);
        var extensionRecords = new SortedSet<long>();
        int off = 0;
        while (off + 26 <= list.Length)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(off));
            int len = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(off + 4));
            if (len < 26)
                break;
            int nameLength = list[off + 6];
            long baseRef = (long)(BinaryPrimitives.ReadUInt64LittleEndian(list.AsSpan(off + 16)) & 0x0000FFFFFFFFFFFF);
            if (type == NtfsStructures.AttrData && nameLength == 0 && baseRef != rec.Number)
                extensionRecords.Add(baseRef);
            off += len;
        }

        foreach (long n in extensionRecords)
        {
            var ext = ReadRecord(n);
            if (ext is null || !ext.HasUnnamedData)
                continue;
            rec.HasUnnamedData = true;
            if (ext.DataSize > 0 && rec.DataSize == 0)
                rec.DataSize = ext.DataSize;
            foreach (var run in ext.Runs)
            {
                if (!rec.Runs.Any(r => r.Vcn == run.Vcn))
                    rec.Runs.Add(run);
            }
        }

        rec.Runs.Sort((a, b) => a.Vcn.CompareTo(b.Vcn));
    }

    private byte[] ReadNonResident(List<DataRun> runs, long size)
    {
        size = Math.Min(size, MaxAttributeListBytes);
        var data = new byte[size];
        long written = 0;
        foreach (var run in runs.OrderBy(r => r.Vcn))
        {
            if (written >= size)
                break;
            int len = (int)Math.Min(run.Length * _clusterSize, size - written);
            if (!run.IsSparse)
                Volume.ReadAtMost(run.Lcn * _clusterSize, data.AsSpan((int)written, len));
            written += len;
        }

        return data;
    }
}
