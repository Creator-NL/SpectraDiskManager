using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Imaging;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;

namespace SpectraDiskManager.Core.Forensics;

/// <summary>
/// Builds a compact (16 MiB) synthetic forensic practice disk image (.img + optional .map) so users
/// can safely test GPT, FAT16/exFAT, Lost NTFS Partition Recovery, Deep MFT Carving, Deleted Files,
/// Live Image/Text Preview, Signature Carving, Heatmap, Bad-Sector Impact, and SHA-256/MD5 Hashing
/// without touching any real physical disk.
/// </summary>
public static class PracticeImageBuilder
{
    public const int SectorSize = 512;
    public const int TotalSectors = 32768; // 16 MiB

    public static void Create(string imagePath, string? rescueMapPath = null)
    {
        string safeImg = DevicePathGuard.EnsureSafeOutputPath(imagePath);
        string? dir = Path.GetDirectoryName(safeImg);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var disk = BuildBytes();
        File.WriteAllBytes(safeImg, disk);

        if (!string.IsNullOrWhiteSpace(rescueMapPath))
        {
            string safeMap = DevicePathGuard.EnsureSafeOutputPath(rescueMapPath);
            var map = new RescueMap(disk.Length);
            map.Mark(0, disk.Length, BlockStatus.Finished);
            // Simulate a few bad sectors + unscraped zone for testing Heatmap & Bad-Sector Impact.
            map.Mark(1024 * SectorSize, 8 * SectorSize, BlockStatus.BadSector);
            map.Mark(14000 * SectorSize, 16 * SectorSize, BlockStatus.BadSector);
            map.Mark(22000 * SectorSize, 24 * SectorSize, BlockStatus.NonScraped);
            map.CurrentPhase = RescuePhase.Finished;
            map.SaveAtomic(safeMap, "Synthetic practice rescue map (SpectraDiskManager Phase 2)");
        }
    }

    /// <summary>
    /// Creates a safe 16 MiB practice image whose Primary GPT header (LBA 1) and entry array (LBA 2..33)
    /// are deliberately corrupted while the Backup GPT at the end of the image remains 100% intact.
    /// Ideal for safely testing Phase 3 Primary GPT Restore, Hex Diff Preview, and Rollback!
    /// </summary>
    public static void CreateDamagedGpt(string imagePath)
    {
        string safeImg = DevicePathGuard.EnsureSafeOutputPath(imagePath);
        string? dir = Path.GetDirectoryName(safeImg);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var disk = BuildBytes();
        // Corrupt primary GPT header at LBA 1 and primary partition entries at LBA 2..33
        disk.AsSpan(1 * SectorSize, 33 * SectorSize).Clear();
        File.WriteAllBytes(safeImg, disk);
    }

    public static byte[] BuildBytes()
    {
        var disk = new byte[TotalSectors * SectorSize];

        // 1. Protective MBR at LBA 0
        WriteMbrEntry(disk, 0, 0x00, 0xEE, 1, TotalSectors - 1);
        disk[510] = 0x55;
        disk[511] = 0xAA;

        // 2. Partition 1 (FAT16): LBA 2048 .. 12547 (10500 sectors = ~5.1 MiB)
        const long p1Start = 2048;
        const int p1Count = 10500;
        BuildFat16Volume().CopyTo(disk, (int)(p1Start * SectorSize));

        // 3. Partition 2 (exFAT): LBA 13000 .. 15047 (2048 sectors = 1 MiB)
        const long p2Start = 13000;
        const int p2Count = 2048;
        BuildExFatVolume().CopyTo(disk, (int)(p2Start * SectorSize));

        // 4. Unallocated gap (LBA 15048 .. 32700):
        //    Plant a LOST / ORPHANED NTFS volume at LBA 16384 (2048 sectors = 1 MiB) — NOT in the GPT!
        //    Includes BOTH primary AND backup NTFS boot sectors so Lost Partition Scanner & MFT Carver find it!
        const long lostNtfsStart = 16384;
        byte[] ntfsVol = BuildLostNtfsVolume();
        ntfsVol.CopyTo(disk, (int)(lostNtfsStart * SectorSize));

        //    Plant carvable raw files in unallocated space starting at LBA 20480:
        PlantCarvableFile(disk, 20480, BuildCyberpunkPng(96, 64));
        PlantCarvableFile(disk, 20600, BuildSamplePdf());
        PlantCarvableFile(disk, 20700, BuildSampleDocx());
        PlantCarvableFile(disk, 20800, BuildSampleWav());
        PlantCarvableFile(disk, 20900, BuildSampleSqlite());

        // 5. Primary & Backup GPT (only lists Partition 1 and Partition 2 — leaving NTFS + carved files in unallocated space!)
        var diskGuid = new Guid("5B7C9D10-B10A-4F00-8001-5EC7A0D15C01");
        var entries = new byte[128 * 128];
        WriteGptEntry(entries, 0, PartitionTypeCatalog.MicrosoftBasicData, new Guid("5B7C9D10-B10A-4F00-8001-000000000001"), p1Start, p1Start + p1Count - 1, "SpectraFAT16");
        WriteGptEntry(entries, 1, PartitionTypeCatalog.MicrosoftBasicData, new Guid("5B7C9D10-B10A-4F00-8001-000000000002"), p2Start, p2Start + p2Count - 1, "SpectraExFAT");
        uint entriesCrc = Crc32.Compute(entries);

        long backupEntriesLba = TotalSectors - 33;
        entries.CopyTo(disk, 2 * SectorSize);
        entries.CopyTo(disk, (int)(backupEntriesLba * SectorSize));

        WriteGptHeader(disk.AsSpan(1 * SectorSize, SectorSize), 1, TotalSectors - 1, 34, TotalSectors - 34, diskGuid, 2, entriesCrc);
        WriteGptHeader(disk.AsSpan((TotalSectors - 1) * SectorSize, SectorSize), TotalSectors - 1, 1, 34, TotalSectors - 34, diskGuid, backupEntriesLba, entriesCrc);

        return disk;
    }

    private static byte[] BuildFat16Volume()
    {
        const int bps = 512, spc = 2, clusterSize = 1024, reserved = 1, rootEntries = 64, fatSectors = 24, totalSectors = 10500;
        var vol = new byte[totalSectors * bps];

        vol[0] = 0xEB; vol[1] = 0x3C; vol[2] = 0x90;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(11), bps);
        vol[13] = spc;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(14), reserved);
        vol[16] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(17), rootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(19), totalSectors);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(22), fatSectors);
        Encoding.ASCII.GetBytes("SPECTRAFAT ").CopyTo(vol, 43);
        Encoding.ASCII.GetBytes("FAT16   ").CopyTo(vol, 54);
        vol[510] = 0x55; vol[511] = 0xAA;

        int fatOff = reserved * bps;
        int rootOff = (reserved + fatSectors) * bps;
        int dataOff = rootOff + (rootEntries * 32);
        int ClOff(int c) => dataOff + ((c - 2) * clusterSize);

        // Volume label
        Encoding.ASCII.GetBytes("SPECTRA_LAB").CopyTo(vol, rootOff);
        vol[rootOff + 11] = 0x08;

        // Live text file
        byte[] readme = Encoding.UTF8.GetBytes("Welcome to SpectraDiskManager Phase 2 Practice Lab!\r\nBiohazard Corp — Strictly Read-Only Forensics.\r\nTry previewing images, scanning for lost partitions, and carving unallocated space!\r\n");
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(fatOff + (2 * 2)), 0xFFFF);
        readme.CopyTo(vol.AsSpan(ClOff(2)));
        WriteFatShortEntry(vol.AsSpan(rootOff + 32, 32), "README  TXT", false, 2, readme.Length);

        // Live cyberpunk PNG image (spans multiple clusters!)
        byte[] png = BuildCyberpunkPng(64, 48);
        int pngClusters = (png.Length + clusterSize - 1) / clusterSize;
        for (int i = 0; i < pngClusters; i++)
        {
            int cur = 4 + i;
            ushort next = i == pngClusters - 1 ? (ushort)0xFFFF : (ushort)(cur + 1);
            BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(fatOff + (cur * 2)), next);
            int copyLen = Math.Min(clusterSize, png.Length - (i * clusterSize));
            png.AsSpan(i * clusterSize, copyLen).CopyTo(vol.AsSpan(ClOff(cur)));
        }

        WriteFatShortEntry(vol.AsSpan(rootOff + 64, 32), "LOGO    PNG", false, 4, png.Length);

        // Deleted secret note
        byte[] deleted = Encoding.UTF8.GetBytes("DELETED FILE RECOVERED FROM FAT16!\r\nBench Note: Check 3.3V LDO and NAND CE# pin under microscope.\r\n");
        deleted.CopyTo(vol.AsSpan(ClOff(30)));
        WriteFatShortEntry(vol.AsSpan(rootOff + 96, 32), "BENCH   TXT", true, 30, deleted.Length);

        return vol;
    }

    private static byte[] BuildExFatVolume()
    {
        const int bpsShift = 9, spcShift = 2, clusterSize = 2048, fatSector = 24, heapSector = 40;
        var vol = new byte[2048 * 512];

        "EXFAT   "u8.CopyTo(vol.AsSpan(3));
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(72), 2048);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(80), fatSector);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(88), heapSector);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(92), 480);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(96), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan(100), 0xB104A2AD);
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(104), 0x0100);
        vol[108] = bpsShift;
        vol[109] = spcShift;
        vol[510] = 0x55; vol[511] = 0xAA;

        int ClOff(uint c) => (heapSector * 512) + ((int)(c - 2) * clusterSize);
        BinaryPrimitives.WriteUInt32LittleEndian(vol.AsSpan((fatSector * 512) + (2 * 4)), 0xFFFFFFFF);

        int root = ClOff(2);
        vol[root] = 0x83;
        vol[root + 1] = 7;
        Encoding.Unicode.GetBytes("EXFAT01").CopyTo(vol, root + 2);

        byte[] live = Encoding.UTF8.GetBytes("exFAT live telemetry log:\r\nUSB VID:13FE PID:4300 — Phison controller healthy.\r\n");
        live.CopyTo(vol.AsSpan(ClOff(3)));
        WriteExFatFileSet(vol.AsSpan(root + 32, 96), false, "telemetry.log", 3, live.Length);

        byte[] del = Encoding.UTF8.GetBytes("Deleted exFAT file recovered cleanly without modifying the disk!\r\n");
        del.CopyTo(vol.AsSpan(ClOff(5)));
        WriteExFatFileSet(vol.AsSpan(root + 128, 96), true, "deleted_usb.txt", 5, del.Length);

        return vol;
    }

    private static byte[] BuildLostNtfsVolume()
    {
        const int bps = 512, spc = 8, clusterSize = 4096, recordSize = 1024, mftCluster = 4;
        const int volSectors = 2048; // 1 MiB = 256 clusters
        var vol = new byte[volSectors * bps];

        // Primary boot sector at sector 0
        vol[0] = 0xEB; vol[1] = 0x52; vol[2] = 0x90;
        "NTFS    "u8.CopyTo(vol.AsSpan(3));
        BinaryPrimitives.WriteUInt16LittleEndian(vol.AsSpan(11), bps);
        vol[13] = spc;
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(40), volSectors - 1);
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(48), mftCluster);
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(56), mftCluster);
        vol[64] = unchecked((byte)(sbyte)-10); // 1024-byte MFT records
        BinaryPrimitives.WriteUInt64LittleEndian(vol.AsSpan(72), 0x5EC7A00000002026);
        vol[510] = 0x55; vol[511] = 0xAA;

        // Mirror NTFS backup boot sector in the very last sector of the volume!
        vol.AsSpan(0, 512).CopyTo(vol.AsSpan((volSectors - 1) * bps, 512));

        int mftBase = mftCluster * clusterSize;
        WriteMftRecord(vol.AsSpan(mftBase + (0 * recordSize), recordSize), 0, true, false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(5, "$MFT"));
            attrs.Add(BuildNonResidentDataAttr(24 * recordSize, 6, mftCluster));
        });
        WriteMftRecord(vol.AsSpan(mftBase + (3 * recordSize), recordSize), 3, true, false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(5, "$Volume"));
            attrs.Add(BuildResidentAttr(NtfsStructures.AttrVolumeName, Encoding.Unicode.GetBytes("LOST_NTFS")));
        });
        WriteMftRecord(vol.AsSpan(mftBase + (5 * recordSize), recordSize), 5, true, true, attrs =>
        {
            attrs.Add(BuildFileNameAttr(5, "."));
        });
        WriteMftRecord(vol.AsSpan(mftBase + (16 * recordSize), recordSize), 16, true, true, attrs =>
        {
            attrs.Add(BuildFileNameAttr(5, "RecoveredFolder"));
        });
        WriteMftRecord(vol.AsSpan(mftBase + (17 * recordSize), recordSize), 17, true, false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(16, "found_via_lost_scan.txt"));
            attrs.Add(BuildResidentAttr(NtfsStructures.AttrData, Encoding.UTF8.GetBytes("This file lived inside a LOST NTFS partition removed from the GPT!\r\nFound by SpectraDiskManager Phase 2.\r\n")));
        });
        WriteMftRecord(vol.AsSpan(mftBase + (18 * recordSize), recordSize), 18, false, false, attrs =>
        {
            attrs.Add(BuildFileNameAttr(16, "deleted_mft_secret.txt"));
            attrs.Add(BuildResidentAttr(NtfsStructures.AttrData, Encoding.UTF8.GetBytes("Deleted resident NTFS MFT record recovered cleanly!\r\n")));
        });

        return vol;
    }

    /// <summary>Builds a valid, uncompressed zlib-wrapped RGB PNG with a cyberpunk cyan/purple gradient.</summary>
    private static byte[] BuildCyberpunkPng(int width, int height)
    {
        using var raw = new MemoryStream();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0); // Filter None
            for (int x = 0; x < width; x++)
            {
                bool border = x < 2 || y < 2 || x >= width - 2 || y >= height - 2;
                if (border)
                {
                    raw.Write([0x00, 0xE5, 0xFF]);
                }
                else
                {
                    byte r = (byte)(9 + (171 * x / Math.Max(1, width - 1)));
                    byte g = (byte)(229 * (height - 1 - y) / Math.Max(1, height - 1));
                    byte b = (byte)(255 - (40 * y / Math.Max(1, height - 1)));
                    raw.Write([r, g, b]);
                }
            }
        }

        byte[] idatPayload;
        using (var z = new MemoryStream())
        {
            using (var zlib = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw.ToArray());
            idatPayload = z.ToArray();
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8; // 8-bit
        ihdr[9] = 2; // RGB

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(png, "IHDR", ihdr);
        WritePngChunk(png, "IDAT", idatPayload);
        WritePngChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        s.Write(len);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        var crcInput = new byte[4 + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, 4);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32.Compute(crcInput));
        s.Write(crc);
    }

    private static byte[] BuildSamplePdf()
        => Encoding.ASCII.GetBytes("%PDF-1.7\n% Biohazard Corp SpectraDiskManager Practice PDF\n1 0 obj << /Type /Catalog >> endobj\n%%EOF\n");

    private static byte[] BuildSampleDocx()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry("word/document.xml");
            using var sw = new StreamWriter(e.Open());
            sw.Write("<w:document><w:body><w:p>SpectraDiskManager Carved DOCX Sample</w:p></w:body></w:document>");
        }

        return ms.ToArray();
    }

    private static byte[] BuildSampleWav()
    {
        var wav = new byte[128];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), (uint)(wav.Length - 8));
        "WAVE"u8.CopyTo(wav.AsSpan(8));
        return wav;
    }

    private static byte[] BuildSampleSqlite()
    {
        var db = new byte[8192];
        "SQLite format 3\0"u8.CopyTo(db);
        BinaryPrimitives.WriteUInt16BigEndian(db.AsSpan(16), 4096);
        BinaryPrimitives.WriteUInt32BigEndian(db.AsSpan(28), 2);
        return db;
    }

    private static void PlantCarvableFile(byte[] disk, int lba, byte[] data) => data.CopyTo(disk, lba * SectorSize);

    private static void WriteMbrEntry(Span<byte> sector, int slot, byte status, byte type, uint start, uint count)
    {
        var e = sector.Slice(446 + (slot * 16), 16);
        e[0] = status;
        e[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], start);
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], count);
    }

    private static void WriteGptEntry(byte[] entries, int index, Guid type, Guid unique, long firstLba, long lastLba, string name)
    {
        var e = entries.AsSpan(index * 128, 128);
        type.TryWriteBytes(e[..16]);
        unique.TryWriteBytes(e.Slice(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(e[32..], (ulong)firstLba);
        BinaryPrimitives.WriteUInt64LittleEndian(e[40..], (ulong)lastLba);
        Encoding.Unicode.GetBytes(name).CopyTo(e[56..]);
    }

    private static void WriteGptHeader(Span<byte> s, long cur, long bak, long firstUsable, long lastUsable, Guid diskGuid, long entryLba, uint entriesCrc)
    {
        "EFI PART"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], 92);
        BinaryPrimitives.WriteUInt64LittleEndian(s[24..], (ulong)cur);
        BinaryPrimitives.WriteUInt64LittleEndian(s[32..], (ulong)bak);
        BinaryPrimitives.WriteUInt64LittleEndian(s[40..], (ulong)firstUsable);
        BinaryPrimitives.WriteUInt64LittleEndian(s[48..], (ulong)lastUsable);
        diskGuid.TryWriteBytes(s.Slice(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(s[72..], (ulong)entryLba);
        BinaryPrimitives.WriteUInt32LittleEndian(s[80..], 128);
        BinaryPrimitives.WriteUInt32LittleEndian(s[84..], 128);
        BinaryPrimitives.WriteUInt32LittleEndian(s[88..], entriesCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], Crc32.Compute(s[..92]));
    }

    private static void WriteFatShortEntry(Span<byte> e, string name11, bool deleted, ushort cluster, int length)
    {
        Encoding.ASCII.GetBytes(name11).CopyTo(e);
        if (deleted)
            e[0] = 0xE5;
        e[11] = 0x20;
        BinaryPrimitives.WriteUInt16LittleEndian(e[26..], cluster);
        BinaryPrimitives.WriteUInt32LittleEndian(e[28..], (uint)length);
    }

    private static void WriteExFatFileSet(Span<byte> dst, bool deleted, string name, uint cluster, int length)
    {
        byte mask = deleted ? (byte)0x00 : (byte)0x80;
        dst[0] = (byte)(mask | 0x05);
        dst[1] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[4..], 0x0020);
        var stream = dst.Slice(32, 32);
        stream[0] = (byte)(mask | 0x40);
        stream[1] = 0x03;
        stream[3] = (byte)name.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(stream[20..], cluster);
        BinaryPrimitives.WriteUInt64LittleEndian(stream[24..], (ulong)length);
        var nm = dst.Slice(64, 32);
        nm[0] = (byte)(mask | 0x41);
        for (int i = 0; i < name.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(nm[(2 + (i * 2))..], name[i]);
    }

    private static void WriteMftRecord(Span<byte> rec, uint id, bool inUse, bool isDir, Action<List<byte[]>> addAttrs)
    {
        rec.Clear();
        "FILE"u8.CopyTo(rec);
        const ushort usaOff = 48, usaCount = 3, firstAttr = 56;
        BinaryPrimitives.WriteUInt16LittleEndian(rec[4..], usaOff);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[6..], usaCount);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[20..], firstAttr);
        BinaryPrimitives.WriteUInt16LittleEndian(rec[22..], (ushort)((inUse ? 1 : 0) | (isDir ? 2 : 0)));
        BinaryPrimitives.WriteUInt32LittleEndian(rec[28..], (uint)rec.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(rec[44..], id);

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

        const ushort usn = 0x2026;
        BinaryPrimitives.WriteUInt16LittleEndian(rec[usaOff..], usn);
        for (int i = 1; i < usaCount; i++)
        {
            int pos = (i * 512) - 2;
            rec.Slice(pos, 2).CopyTo(rec.Slice(usaOff + (i * 2), 2));
            BinaryPrimitives.WriteUInt16LittleEndian(rec[pos..], usn);
        }
    }

    private static byte[] BuildResidentAttr(uint type, byte[] value)
    {
        int total = (24 + value.Length + 7) & ~7;
        var a = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(0), type);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(4), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(16), (uint)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(20), 24);
        value.CopyTo(a, 24);
        return a;
    }

    private static byte[] BuildFileNameAttr(long parent, string name)
    {
        byte[] nb = Encoding.Unicode.GetBytes(name);
        var val = new byte[66 + nb.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(val.AsSpan(0), (ulong)parent);
        val[64] = (byte)name.Length;
        val[65] = 3;
        nb.CopyTo(val, 66);
        return BuildResidentAttr(NtfsStructures.AttrFileName, val);
    }

    private static byte[] BuildNonResidentDataAttr(long size, byte len, byte lcn)
    {
        byte[] runs = [0x11, len, lcn, 0x00];
        int total = (64 + runs.Length + 7) & ~7;
        var a = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(0), NtfsStructures.AttrData);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(4), (uint)total);
        a[8] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(a.AsSpan(48), (ulong)size);
        runs.CopyTo(a, 64);
        return a;
    }
}
