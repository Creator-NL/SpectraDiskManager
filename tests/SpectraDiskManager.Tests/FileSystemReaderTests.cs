using System.Buffers.Binary;
using System.Text;
using SpectraDiskManager.Core.FileSystems;

namespace SpectraDiskManager.Tests;

public sealed class FileSystemReaderTests
{
    [Fact]
    public void FatReader_ReadsFat16_Lfn_FragmentedAndDeletedFiles()
    {
        // Build a synthetic FAT16 volume (cluster size = 1024 B, 5000 clusters -> FAT16).
        const int bps = 512;
        const int spc = 2;
        const int clusterSize = bps * spc;
        const int reserved = 1;
        const int numFats = 1;
        const int rootEntries = 64; // 4 sectors
        const int fatSectors = 24;
        const int totalSectors = 10500;
        var vol = new byte[totalSectors * bps];

        // Boot sector
        vol[0] = 0xEB; vol[1] = 0x3C; vol[2] = 0x90;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(11), bps);
        vol[13] = spc;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(14), reserved);
        vol[16] = numFats;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(17), rootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(19), totalSectors);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(22), fatSectors);
        Encoding.ASCII.GetBytes("SPECTRAFAT ").CopyTo(vol, 43);
        Encoding.ASCII.GetBytes("FAT16   ").CopyTo(vol, 54);
        vol[510] = 0x55; vol[511] = 0xAA;

        int fatOffset = reserved * bps;
        int rootOffset = (reserved + fatSectors) * bps;
        int dataOffset = rootOffset + (rootEntries * 32);
        int ClusterOff(int c) => dataOffset + ((c - 2) * clusterSize);

        // FAT chain: cluster 2 -> cluster 5 -> EOF (fragmented!)
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(fatOffset + (2 * 2)), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(fatOffset + (5 * 2)), 0xFFFF);

        // Payload spanning 2 clusters (1500 bytes)
        var payload = new byte[1500];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 7) & 0xFF);
        payload.AsSpan(0, clusterSize).CopyTo(vol.AsSpan(ClusterOff(2)));
        payload.AsSpan(clusterSize, 1500 - clusterSize).CopyTo(vol.AsSpan(ClusterOff(5)));

        // Deleted file payload at cluster 8 (300 bytes)
        byte[] deletedPayload = Encoding.UTF8.GetBytes("Recovered from deleted FAT entry!");
        deletedPayload.CopyTo(vol.AsSpan(ClusterOff(8)));

        // Root entry 0: Volume label
        Encoding.ASCII.GetBytes("BIOHAZARD  ").CopyTo(vol, rootOffset);
        vol[rootOffset + 11] = 0x08;

        // Root entry 1 + 2: LFN + short entry for "Quarterly Report.bin"
        byte[] shortName = Encoding.ASCII.GetBytes("QUARTE~1BIN");
        byte csum = FatReader.ShortNameChecksum(shortName);
        WriteFatLfn(vol.AsSpan(rootOffset + 32, 32), order: 0x42, "ort.bin\0\uFFFF\uFFFF\uFFFF\uFFFF\uFFFF", csum);
        WriteFatLfn(vol.AsSpan(rootOffset + 64, 32), order: 0x01, "Quarterly Rep", csum);
        var e1 = vol.AsSpan(rootOffset + 96, 32);
        shortName.CopyTo(e1);
        e1[11] = 0x20;
        BinaryPrimitives.WriteUInt16LittleEndian(e1[26..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(e1[28..], (uint)payload.Length);

        // Root entry 4: Deleted file (0xE5)
        var eDel = vol.AsSpan(rootOffset + 128, 32);
        Encoding.ASCII.GetBytes("SECRET  TXT").CopyTo(eDel);
        eDel[0] = 0xE5;
        eDel[11] = 0x20;
        BinaryPrimitives.WriteUInt16LittleEndian(eDel[26..], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(eDel[28..], (uint)deletedPayload.Length);

        using var ms = new MemoryStream(vol, writable: false);
        var reader = FileSystemOpener.TryOpen(ms);
        Assert.NotNull(reader);
        Assert.Equal(FileSystemKind.Fat16, reader!.Kind);

        var entries = reader.ReadEntries(new FsScanOptions { IncludeDeleted = true }, null, CancellationToken.None);
        Assert.Equal("BIOHAZARD", reader.VolumeLabel);
        Assert.Equal(2, entries.Count);

        var live = entries.Single(x => !x.IsDeleted);
        Assert.Equal("Quarterly Report.bin", live.Name);
        using (var outMs = new MemoryStream())
        {
            reader.Extract(live, outMs, CancellationToken.None);
            Assert.Equal(payload, outMs.ToArray());
        }

        var del = entries.Single(x => x.IsDeleted);
        Assert.Equal("_ECRET.TXT", del.Name);
        using (var outMs = new MemoryStream())
        {
            reader.Extract(del, outMs, CancellationToken.None);
            Assert.Equal(deletedPayload, outMs.ToArray());
        }
    }

    [Fact]
    public void FatReader_ReadsFat32_RootChainAndSubdirectory()
    {
        // FAT32 requires >= 65525 clusters. Using 1 sector/cluster (512 B) -> 66000 sectors (~33 MiB) is fast in memory.
        const int bps = 512;
        const int spc = 1;
        const int reserved = 32;
        const int fatSectors = 520; // 520 * 128 = 66560 FAT32 entries
        const int dataStart = reserved + fatSectors;
        const int totalSectors = dataStart + 65600;
        var vol = new byte[totalSectors * bps];

        vol[0] = 0xEB; vol[1] = 0x58; vol[2] = 0x90;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(11), bps);
        vol[13] = spc;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(14), reserved);
        vol[16] = 1; // 1 FAT copy
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(32), totalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(36), fatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(44), 2); // root cluster = 2
        Encoding.ASCII.GetBytes("SPECTRAFAT3").CopyTo(vol, 71);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(vol, 82);
        vol[510] = 0x55; vol[511] = 0xAA;

        int fatOff = reserved * bps;
        int ClusterOff(uint c) => (dataStart + (int)(c - 2)) * bps;

        // FAT32 cluster chains: root (2 -> EOF), subdir (3 -> EOF), file at high cluster 0x10002 (65538 -> EOF)
        const uint fileCluster = 65538; // exercises the upper 16-bit cluster field (e[20..22])!
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(fatOff + (2 * 4)), 0x0FFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(fatOff + (3 * 4)), 0x0FFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(fatOff + (int)(fileCluster * 4)), 0x0FFFFFFF);

        // Root directory at cluster 2: subdirectory "DOCS" at cluster 3
        var dirEntry = vol.AsSpan(ClusterOff(2), 32);
        Encoding.ASCII.GetBytes("DOCS       ").CopyTo(dirEntry);
        dirEntry[11] = 0x10;
        BinaryPrimitives.WriteUInt16LittleEndian(dirEntry[26..], 3);

        // Subdirectory "DOCS" at cluster 3: file "DATA.TXT" at cluster 65538
        byte[] content = Encoding.UTF8.GetBytes("FAT32 high-cluster recovery verified!");
        content.CopyTo(vol.AsSpan(ClusterOff(fileCluster)));

        var fileEntry = vol.AsSpan(ClusterOff(3), 32);
        Encoding.ASCII.GetBytes("DATA    TXT").CopyTo(fileEntry);
        fileEntry[11] = 0x20;
        BinaryPrimitives.WriteUInt16LittleEndian(fileEntry[20..], (ushort)(fileCluster >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(fileEntry[26..], (ushort)(fileCluster & 0xFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(fileEntry[28..], (uint)content.Length);

        using var ms = new MemoryStream(vol, writable: false);
        var reader = FileSystemOpener.TryOpen(ms);
        Assert.NotNull(reader);
        Assert.Equal(FileSystemKind.Fat32, reader!.Kind);

        var entries = reader.ReadEntries(new FsScanOptions { IncludeDeleted = true }, null, CancellationToken.None);
        var file = entries.Single(e => e.Name == "DATA.TXT");
        Assert.Equal(@"\DOCS\DATA.TXT", file.Path);
        Assert.Equal(fileCluster, file.Id);

        using var outMs = new MemoryStream();
        reader.Extract(file, outMs, CancellationToken.None);
        Assert.Equal(content, outMs.ToArray());
    }

    [Fact]
    public void ExFatReader_ReadsLiveAndDeletedFiles()
    {
        const int bpsShift = 9; // 512 B
        const int spcShift = 2; // 2048 B clusters
        const int clusterSize = 1 << (bpsShift + spcShift);
        const int fatSector = 24;
        const int heapSector = 40;
        var vol = new byte[256 * 512];

        "EXFAT   "u8.CopyTo(vol.AsSpan(3));
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(80), fatSector);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(88), heapSector);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(92), 50); // ClusterCount
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(96), 2);  // RootCluster = 2
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(100), 0x12345678);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(104), 0x0100);
        vol[108] = bpsShift;
        vol[109] = spcShift;

        int ClusterOff(uint c) => (heapSector * 512) + ((int)(c - 2) * clusterSize);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan((fatSector * 512) + (2 * 4)), 0xFFFFFFFF);

        byte[] liveData = Encoding.UTF8.GetBytes("Biohazard Corp exFAT live payload!");
        byte[] delData = Encoding.UTF8.GetBytes("Biohazard Corp exFAT deleted payload!");
        liveData.CopyTo(vol.AsSpan(ClusterOff(3)));
        delData.CopyTo(vol.AsSpan(ClusterOff(5)));

        int root = ClusterOff(2);
        // Volume label entry (0x83)
        vol[root] = 0x83;
        vol[root + 1] = 5;
        Encoding.Unicode.GetBytes("EXVOL").CopyTo(vol, root + 2);

        // Live file set at root + 32
        WriteExFatFileSet(vol.AsSpan(root + 32, 96), deleted: false, name: "alpha.txt", firstCluster: 3, length: liveData.Length);
        // Deleted file set at root + 128
        WriteExFatFileSet(vol.AsSpan(root + 128, 96), deleted: true, name: "gone.txt", firstCluster: 5, length: delData.Length);

        using var ms = new MemoryStream(vol, writable: false);
        var reader = FileSystemOpener.TryOpen(ms);
        Assert.NotNull(reader);
        Assert.Equal(FileSystemKind.ExFat, reader!.Kind);

        var entries = reader.ReadEntries(new FsScanOptions { IncludeDeleted = true }, null, CancellationToken.None);
        Assert.Equal("EXVOL", reader.VolumeLabel);
        Assert.Equal(2, entries.Count);

        var live = entries.Single(e => e.Name == "alpha.txt");
        Assert.False(live.IsDeleted);
        using (var outMs = new MemoryStream())
        {
            reader.Extract(live, outMs, CancellationToken.None);
            Assert.Equal(liveData, outMs.ToArray());
        }

        var del = entries.Single(e => e.Name == "gone.txt");
        Assert.True(del.IsDeleted);
        using (var outMs = new MemoryStream())
        {
            reader.Extract(del, outMs, CancellationToken.None);
            Assert.Equal(delData, outMs.ToArray());
        }
    }

    [Fact]
    public void NtfsReader_ReadsResident_Fragmented_Sparse_AndDeletedFiles()
    {
        const int bps = 512;
        const int spc = 8; // 4096 B clusters
        const int clusterSize = bps * spc;
        const int recordSize = 1024;
        const int mftCluster = 4;
        var vol = new byte[64 * clusterSize];

        // NTFS boot sector
        vol[0] = 0xEB; vol[1] = 0x52; vol[2] = 0x90;
        "NTFS    "u8.CopyTo(vol.AsSpan(3));
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(11), bps);
        vol[13] = spc;
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(40), (ulong)(vol.Length / bps));
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(48), mftCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(56), mftCluster);
        vol[64] = unchecked((byte)(sbyte)-10); // 1 << 10 = 1024 bytes per MFT record
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(72), 0xABCDEF0123456789);

        int mftBase = mftCluster * clusterSize; // holds 24 records (6 clusters = 24 KiB)

        // Record 0: $MFT (non-resident data run: 6 clusters at LCN 4)
        WriteMftRecord(vol.AsSpan(mftBase + (0 * recordSize), recordSize), inUse: true, isDir: false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 5, "$MFT"));
            attrs.Add(BuildNonResidentDataAttr(size: 24 * recordSize, runs: [(6, mftCluster)]));
        });

        // Record 3: $Volume with $VOLUME_NAME = "SPECTRA_NTFS"
        WriteMftRecord(vol.AsSpan(mftBase + (3 * recordSize), recordSize), inUse: true, isDir: false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 5, "$Volume"));
            attrs.Add(BuildResidentAttr(NtfsStructures.AttrVolumeName, Encoding.Unicode.GetBytes("SPECTRA_NTFS")));
        });

        // Record 5: Root directory "."
        WriteMftRecord(vol.AsSpan(mftBase + (5 * recordSize), recordSize), inUse: true, isDir: true, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 5, "."));
        });

        // Record 16: Subdirectory "Reports" under root (5)
        WriteMftRecord(vol.AsSpan(mftBase + (16 * recordSize), recordSize), inUse: true, isDir: true, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 5, "Reports"));
        });

        // Record 17: Small resident file inside \Reports
        byte[] residentBytes = Encoding.UTF8.GetBytes("Small resident NTFS note");
        WriteMftRecord(vol.AsSpan(mftBase + (17 * recordSize), recordSize), inUse: true, isDir: false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 16, "note.txt"));
            attrs.Add(BuildResidentAttr(NtfsStructures.AttrData, residentBytes));
        });

        // Record 18: Non-resident fragmented + sparse file: 1 cluster @ LCN 20, 1 sparse cluster, 1 cluster @ LCN 15 (negative delta!)
        var chunk1 = new byte[clusterSize];
        var chunk3 = new byte[clusterSize];
        Array.Fill(chunk1, (byte)0xAA);
        Array.Fill(chunk3, (byte)0x55);
        chunk1.CopyTo(vol.AsSpan(20 * clusterSize));
        chunk3.CopyTo(vol.AsSpan(15 * clusterSize));

        WriteMftRecord(vol.AsSpan(mftBase + (18 * recordSize), recordSize), inUse: true, isDir: false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 16, "sparse.bin"));
            // LCN 20 (len 1), sparse (len 1), LCN 15 = delta -5 (len 1)
            attrs.Add(BuildNonResidentDataAttr(size: (2 * clusterSize) + 100, runs: [(1, 20), (1, null), (1, -5)]));
        });

        // Record 19: Deleted resident file
        byte[] deletedBytes = Encoding.UTF8.GetBytes("Deleted NTFS secret");
        WriteMftRecord(vol.AsSpan(mftBase + (19 * recordSize), recordSize), inUse: false, isDir: false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(parentRecord: 5, "erased.txt"));
            attrs.Add(BuildResidentAttr(NtfsStructures.AttrData, deletedBytes));
        });

        using var ms = new MemoryStream(vol, writable: false);
        var reader = FileSystemOpener.TryOpen(ms);
        Assert.NotNull(reader);
        Assert.Equal(FileSystemKind.Ntfs, reader!.Kind);
        Assert.Equal("SPECTRA_NTFS", reader.VolumeLabel);

        var entries = reader.ReadEntries(new FsScanOptions { IncludeDeleted = true }, null, CancellationToken.None);
        var note = entries.Single(e => e.Name == "note.txt");
        Assert.Equal(@"\Reports\note.txt", note.Path);
        Assert.False(note.IsDeleted);
        using (var outMs = new MemoryStream())
        {
            reader.Extract(note, outMs, CancellationToken.None);
            Assert.Equal(residentBytes, outMs.ToArray());
        }

        var sparse = entries.Single(e => e.Name == "sparse.bin");
        using (var outMs = new MemoryStream())
        {
            reader.Extract(sparse, outMs, CancellationToken.None);
            var extracted = outMs.ToArray();
            Assert.Equal((2 * clusterSize) + 100, extracted.Length);
            Assert.All(extracted[..clusterSize], b => Assert.Equal(0xAA, b));
            Assert.All(extracted[clusterSize..(2 * clusterSize)], b => Assert.Equal(0x00, b));
            Assert.All(extracted[(2 * clusterSize)..], b => Assert.Equal(0x55, b));
        }

        var erased = entries.Single(e => e.Name == "erased.txt");
        Assert.True(erased.IsDeleted);
        using (var outMs = new MemoryStream())
        {
            reader.Extract(erased, outMs, CancellationToken.None);
            Assert.Equal(deletedBytes, outMs.ToArray());
        }
    }

    private static void WriteFatLfn(Span<byte> slot, byte order, string chars13, byte checksum)
    {
        slot[0] = order;
        slot[11] = 0x0F;
        slot[13] = checksum;
        ReadOnlySpan<int> offsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        for (int i = 0; i < 13 && i < chars13.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(slot[offsets[i]..], chars13[i]);
    }

    private static void WriteExFatFileSet(Span<byte> dst, bool deleted, string name, uint firstCluster, long length)
    {
        byte mask = deleted ? (byte)0x00 : (byte)0x80;
        dst[0] = (byte)(mask | 0x05);
        dst[1] = 2; // secondary count (stream + 1 name entry)
        BinaryPrimitives.WriteUInt16LittleEndian(dst[4..], 0x0020);

        var stream = dst.Slice(32, 32);
        stream[0] = (byte)(mask | 0x40);
        stream[1] = 0x03; // AllocationPossible | NoFatChain
        stream[3] = (byte)name.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(stream[20..], firstCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(stream[24..], (ulong)length);

        var nameEntry = dst.Slice(64, 32);
        nameEntry[0] = (byte)(mask | 0x41);
        for (int i = 0; i < name.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(nameEntry[(2 + (i * 2))..], name[i]);
    }

    private static void WriteMftRecord(Span<byte> rec, bool inUse, bool isDir, Action<List<byte[]>> addAttrs)
    {
        rec.Clear();
        "FILE"u8.CopyTo(rec);
        const ushort usaOffset = 48;
        const ushort usaCount = 3; // USN + 2 sectors (1024 B)
        const ushort firstAttr = 56;
        BinaryPrimitives.WriteUInt16LittleEndian(rec[4..], usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[6..], usaCount);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[20..], firstAttr);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[22..], (ushort)((inUse ? 1 : 0) | (isDir ? 2 : 0)));
        BinaryPrimitives.WriteUInt32LittleEndian(rec[28..], (uint)rec.Length);

        var attrs = new List<byte[]>();
        addAttrs(attrs);
        int off = firstAttr;
        foreach (var a in attrs)
        {
            a.CopyTo(rec[off..]);
            off += a.Length;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(rec[off..], NtfsStructures.AttrEnd);
        BinaryPrimitives.WriteUInt32LittleEndian(rec[24..], (uint)(off + 4));

        // Stamp USA update sequence number into the last 2 bytes of each 512-byte sector.
        const ushort usn = 0x1337;
        BinaryPrimitives.WriteUInt16LittleEndian(rec[usaOffset..], usn);
        for (int i = 1; i < usaCount; i++)
        {
            int pos = (i * 512) - 2;
            rec.Slice(pos, 2).CopyTo(rec.Slice(usaOffset + (i * 2), 2));
            BinaryPrimitives.WriteUInt16LittleEndian(rec[pos..], usn);
        }
    }

    private static byte[] BuildResidentAttr(uint type, byte[] value)
    {
        int total = (24 + value.Length + 7) & ~7;
        var a = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(0), type);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(4), (uint)total);
        a[8] = 0; // resident
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(16), (uint)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(20), 24);
        value.CopyTo(a, 24);
        return a;
    }

    private static byte[] BuildFileNameAttr(long parentRecord, string name)
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        var val = new byte[66 + nameBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(val.AsSpan(0), (ulong)parentRecord);
        val[64] = (byte)name.Length;
        val[65] = 3; // Win32 & DOS
        nameBytes.CopyTo(val, 66);
        return BuildResidentAttr(NtfsStructures.AttrFileName, val);
    }

    private static byte[] BuildNonResidentDataAttr(long size, (byte Length, sbyte? DeltaLcn)[] runs)
    {
        using var runStream = new MemoryStream();
        foreach (var (len, delta) in runs)
        {
            if (delta is null)
            {
                runStream.WriteByte(0x01); // 1-byte length, 0-byte offset (sparse)
                runStream.WriteByte(len);
            }
            else
            {
                runStream.WriteByte(0x11); // 1-byte length, 1-byte signed delta
                runStream.WriteByte(len);
                runStream.WriteByte(unchecked((byte)delta.Value));
            }
        }

        runStream.WriteByte(0);
        byte[] runBytes = runStream.ToArray();
        int total = (64 + runBytes.Length + 7) & ~7;
        var a = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(0), NtfsStructures.AttrData);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(4), (uint)total);
        a[8] = 1; // non-resident
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(32), 64); // data runs offset
        BinaryPrimitives.WriteUInt64LittleEndian(a.AsSpan(48), (ulong)size);
        runBytes.CopyTo(a, 64);
        return a;
    }
}
