using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SpectraDiskManager.Core.Carving;
using SpectraDiskManager.Core.Diagnostics;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Forensics;
using SpectraDiskManager.Core.Imaging;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;

namespace SpectraDiskManager.Tests;

public sealed class Phase2DiagnosticsAndRecoveryTests
{
    [Fact]
    public void UsbVendorCatalog_ParsesVidPidAndInfersHardwareBenchHints()
    {
        Assert.True(UsbVendorCatalog.TryParseVidPid(@"USB\VID_13FE&PID_4300\070812345678", out string vid, out string pid));
        Assert.Equal("13FE", vid);
        Assert.Equal("4300", pid);
        Assert.Contains("Phison", UsbVendorCatalog.LookupVendor(vid), StringComparison.OrdinalIgnoreCase);

        string pramHint = UsbVendorCatalog.InferControllerHint("13FE", "2307 PRAM", hasMedia: false, configError: 0);
        Assert.Contains("PRAM", pramHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NAND", pramHint, StringComparison.OrdinalIgnoreCase);

        string code43Hint = UsbVendorCatalog.InferControllerHint("0000", "Unknown USB Device", hasMedia: false, configError: 43);
        Assert.Contains("Code 43", code43Hint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("D+/D-", code43Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScsiSenseDecoder_DecodesFixedDescriptorAndWin32Errors()
    {
        // Fixed format (0x70): SK=02 (Not Ready), ASC=3A, ASCQ=00 (Medium Not Present)
        var fixedSense = new byte[18];
        fixedSense[0] = 0x70;
        fixedSense[2] = 0x02;
        fixedSense[12] = 0x3A;
        fixedSense[13] = 0x00;

        var d1 = ScsiSenseDecoder.DecodeSenseBuffer(fixedSense);
        Assert.NotNull(d1);
        Assert.Equal("SK 02 / ASC 3A / ASCQ 00", d1!.SenseCode);
        Assert.Contains("Medium not present", d1.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BenchSeverity.Critical, d1.Severity);

        // Descriptor format (0x72): SK=07 (Data Protect), ASC=27, ASCQ=00 (Write Protected)
        byte[] descSense = [0x72, 0x07, 0x27, 0x00];
        var d2 = ScsiSenseDecoder.DecodeSenseBuffer(descSense);
        Assert.NotNull(d2);
        Assert.Contains("Write protected", d2!.Summary, StringComparison.OrdinalIgnoreCase);

        // Win32 mappings
        Assert.Equal("SK 03 / ASC 11 / ASCQ 00", ScsiSenseDecoder.DiagnoseWin32Error(23, isUsb: true).SenseCode);
        Assert.Equal("SK 02 / ASC 3A / ASCQ 00", ScsiSenseDecoder.DiagnoseWin32Error(1112, isUsb: true).SenseCode);
        Assert.True(ScsiSenseDecoder.IsDisconnectWin32Error(1167));
        Assert.False(ScsiSenseDecoder.IsDisconnectWin32Error(23));
    }

    [Fact]
    public void LostPartitionScanner_FindsOrphanedNtfsAndBackupBootSectorAndExt4()
    {
        byte[] img = PracticeImageBuilder.BuildBytes();
        using var ms = new MemoryStream(img, writable: false);
        var layout = PartitionTableReader.Read(ms, PracticeImageBuilder.SectorSize);

        var candidates = LostPartitionScanner.Scan(ms, PracticeImageBuilder.SectorSize, 0, layout);
        var lostNtfs = candidates.Single(c => c.FileSystem == FileSystemKind.Ntfs && !c.AlreadyInPartitionTable);
        Assert.Equal(16384, lostNtfs.StartLba);
        Assert.Contains("backup boot sector", lostNtfs.Detail, StringComparison.OrdinalIgnoreCase);

        // Now destroy the primary NTFS boot sector at LBA 16384 -> scanner MUST still recover it via the backup boot sector!
        var damaged = (byte[])img.Clone();
        damaged.AsSpan(16384 * 512, 512).Clear();
        using var damagedMs = new MemoryStream(damaged, writable: false);
        var recovered = LostPartitionScanner.Scan(damagedMs, 512, 0, layout);
        var fromBackup = recovered.Single(c => c.FileSystem == FileSystemKind.Ntfs && !c.AlreadyInPartitionTable);
        Assert.Equal(16384, fromBackup.StartLba);
        Assert.Contains("Backup", fromBackup.Source, StringComparison.OrdinalIgnoreCase);

        // Also test ext4 superblock recognition at offset +1024 inside an unallocated region.
        var extDisk = new byte[4096 * 512];
        int extStart = 100 * 512;
        BinaryPrimitives.WriteUInt32LittleEndian(extDisk.AsSpan(extStart + 1024 + 0), 1024);   // inodes
        BinaryPrimitives.WriteUInt32LittleEndian(extDisk.AsSpan(extStart + 1024 + 4), 256);    // blocks (256 * 4 KiB = 1 MiB)
        BinaryPrimitives.WriteUInt32LittleEndian(extDisk.AsSpan(extStart + 1024 + 24), 2);     // log_block_size = 2 -> 4096 B
        BinaryPrimitives.WriteUInt32LittleEndian(extDisk.AsSpan(extStart + 1024 + 32), 256);   // blocks_per_group
        BinaryPrimitives.WriteUInt16LittleEndian(extDisk.AsSpan(extStart + 1024 + 56), 0xEF53);
        Encoding.UTF8.GetBytes("LINUX_DATA").CopyTo(extDisk, extStart + 1024 + 120);

        using var extMs = new MemoryStream(extDisk, writable: false);
        var extFound = LostPartitionScanner.Scan(extMs, 512);
        var extCandidate = Assert.Single(extFound);
        Assert.Equal(FileSystemKind.ExtFs, extCandidate.FileSystem);
        Assert.Equal(100, extCandidate.StartLba);
        Assert.Equal("LINUX_DATA", extCandidate.VolumeLabel);
    }

    [Fact]
    public void NtfsMftCarver_RecoversLiveAndDeletedFilesWhenBootSectorAndMft0AreWiped()
    {
        byte[] img = PracticeImageBuilder.BuildBytes();
        // Slice out the lost NTFS partition at LBA 16384 (2048 sectors = 1 MiB)
        byte[] ntfsSlice = img.AsSpan(16384 * 512, 2048 * 512).ToArray();

        // Wipe the NTFS boot sector (sector 0) AND wipe $MFT record 0 (cluster 4 = offset 16384)!
        ntfsSlice.AsSpan(0, 512).Clear();
        ntfsSlice.AsSpan(4 * 4096, 1024).Clear();

        using var ms = new MemoryStream(ntfsSlice, writable: false);
        // Normal NtfsReader must refuse because boot sector is gone.
        Assert.Null(FileSystemOpener.TryOpen(ms));

        // Deep MFT carver still finds live + deleted records and rebuilds paths!
        var carver = new NtfsMftCarver(ms, clusterSize: 4096);
        var entries = carver.ReadEntries(new FsScanOptions { IncludeDeleted = true }, null, CancellationToken.None);

        var live = entries.Single(e => e.Name == "found_via_lost_scan.txt");
        Assert.False(live.IsDeleted);
        Assert.Equal(@"\RecoveredFolder\found_via_lost_scan.txt", live.Path);
        using (var outMs = new MemoryStream())
        {
            carver.Extract(live, outMs, CancellationToken.None);
            Assert.Contains("LOST NTFS", Encoding.UTF8.GetString(outMs.ToArray()), StringComparison.Ordinal);
        }

        var deleted = entries.Single(e => e.Name == "deleted_mft_secret.txt");
        Assert.True(deleted.IsDeleted);
        using (var outMs = new MemoryStream())
        {
            carver.Extract(deleted, outMs, CancellationToken.None);
            Assert.Contains("Deleted resident NTFS", Encoding.UTF8.GetString(outMs.ToArray()), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RescueImager_SupportsReversePass1_SlowReadSkip_AndDisconnectAutoPause()
    {
        const int sector = 512;
        var data = new byte[64 * sector]; // 32 KiB
        new Random(123).NextBytes(data);

        // 1. Reverse Pass 1 with a simulated slow block -> skips slow block in Pass 1, completes 100% in Pass 2!
        using (var slowSource = new SlowBlockDevice(data, slowOffset: 48 * sector, delayMs: 35))
        {
            var target = new ByteArrayTarget(data.Length);
            var map = new RescueMap(data.Length);
            var opts = new ImagingOptions
            {
                CopyBlockSize = 8 * sector,
                MinSkipSize = 8 * sector,
                MaxSkipSize = 8 * sector,
                SkipOnError = true,
                ReversePass1 = true,
                SlowReadThreshold = TimeSpan.FromMilliseconds(15),
                RetryPasses = 0,
            };

            var res = new RescueImager(slowSource, target, map, opts).Run(CancellationToken.None);
            Assert.True(res.Completed);
            Assert.Equal(data.Length, res.Final.Rescued);
            Assert.True(res.Final.SlowReadSkips >= 1);
            Assert.Equal(data, target.Bytes);
        }

        // 2. USB disconnect error (Win32 1167) -> auto-pauses cleanly instead of hammering remaining sectors!
        using (var dropSource = new DisconnectAfterDevice(data, disconnectAfterReads: 2))
        {
            var target = new ByteArrayTarget(data.Length);
            var map = new RescueMap(data.Length);
            var opts = new ImagingOptions { CopyBlockSize = 4 * sector, RetryPasses = 0 };

            var res = new RescueImager(dropSource, target, map, opts).Run(CancellationToken.None);
            Assert.True(res.Cancelled);
            Assert.Equal(2 * 4 * sector, res.Final.Rescued);
            Assert.True(dropSource.TotalReadCalls <= 4); // Halted immediately on disconnect!
        }
    }

    [Fact]
    public void BadSectorAnalyzer_ExportsCsvJson_AndMapsDamagedVsCleanFiles()
    {
        var map = new RescueMap(1024 * 1024);
        map.Mark(0, 1024 * 1024, BlockStatus.Finished);
        // Mark 4096 bytes bad starting at offset 200 * 512 = 102400 (LBA 200..207)
        map.Mark(200 * 512, 8 * 512, BlockStatus.BadSector);

        string csv = BadSectorAnalyzer.ExportCsv(map, 512);
        Assert.Contains("200,207,8,0x19000,4096,BadSector", csv, StringComparison.Ordinal);

        string json = BadSectorAnalyzer.ExportJson(map, 512);
        Assert.Contains("\"StartLba\": 200", json, StringComparison.Ordinal);

        var partition = new PartitionEntry { Number = 1, StartLba = 100, SectorCount = 1000, SectorSize = 512 };
        // File A spans volume offset 50*512..120*512 => disk LBA 150..219 (overlaps bad LBA 200..207 = 4096 B!)
        var fileA = new FsEntry
        {
            Name = "damaged.bin",
            Path = @"\damaged.bin",
            Size = 70 * 512,
            Extents = [new FsExtent(50 * 512, 70 * 512)],
        };
        // File B sits at volume offset 200*512..210*512 => disk LBA 300..309 (completely clean!)
        var fileB = new FsEntry
        {
            Name = "clean.bin",
            Path = @"\clean.bin",
            Size = 10 * 512,
            Extents = [new FsExtent(200 * 512, 10 * 512)],
        };

        var impact = BadSectorAnalyzer.AnalyzeFileImpact(map, partition, [fileA, fileB]);
        var impA = impact.Single(i => i.Entry.Name == "damaged.bin");
        var impB = impact.Single(i => i.Entry.Name == "clean.bin");

        Assert.Equal(FileImpactStatus.Damaged, impA.Status);
        Assert.Equal(4096, impA.DamagedBytes);
        Assert.Equal(FileImpactStatus.Clean, impB.Status);
        Assert.Equal(0, impB.DamagedBytes);
        Assert.Contains("damaged.bin", BadSectorAnalyzer.ExportFileImpactCsv(impact), StringComparison.Ordinal);
    }

    [Fact]
    public void HashCalculator_AndPracticeImageBuilder_EndToEnd()
    {
        byte[] img = PracticeImageBuilder.BuildBytes();
        using var ms = new MemoryStream(img, writable: false);

        var hash = HashCalculator.Compute(ms, "SpectraPracticeLab.img");
        Assert.Equal(img.Length, hash.BytesHashed);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(img)).ToLowerInvariant(), hash.Sha256Hex);
        Assert.Equal(Convert.ToHexString(MD5.HashData(img)).ToLowerInvariant(), hash.Md5Hex);
        Assert.Contains("SHA256", hash.ToManifestText(), StringComparison.Ordinal);

        // Verify carved files in the unallocated region of the practice image!
        ms.Position = 0;
        var carved = SignatureCarver.Scan(ms, new CarveOptions
        {
            Signatures = SignatureCatalog.CreateAll(),
            SectorAligned = true,
            Alignment = 512,
            SkipCarvedData = true,
        }, null, null, CancellationToken.None);

        Assert.Contains(carved, c => c.Extension == "png");
        Assert.Contains(carved, c => c.Extension == "pdf");
        Assert.Contains(carved, c => c.Extension == "docx");
        Assert.Contains(carved, c => c.Extension == "wav");
        Assert.Contains(carved, c => c.Extension == "sqlite");
    }

    private sealed class ByteArrayTarget(long size) : IImageTarget
    {
        public byte[] Bytes { get; } = new byte[size];

        public void WriteAt(long offset, ReadOnlySpan<byte> data) => data.CopyTo(Bytes.AsSpan((int)offset));

        public void Flush()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class SlowBlockDevice(byte[] data, long slowOffset, int delayMs) : IBlockDevice
    {
        private bool _delayedOnce;

        public string Name => "slow-dev";

        public long Length => data.Length;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            if (!_delayedOnce && slowOffset >= offset && slowOffset < offset + buffer.Length)
            {
                _delayedOnce = true;
                Thread.Sleep(delayMs);
            }

            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            return BlockReadResult.Ok(buffer.Length);
        }

        public void Dispose()
        {
        }
    }

    private sealed class DisconnectAfterDevice(byte[] data, int disconnectAfterReads) : IBlockDevice
    {
        public int TotalReadCalls { get; private set; }

        public string Name => "disconnect-dev";

        public long Length => data.Length;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            TotalReadCalls++;
            if (TotalReadCalls > disconnectAfterReads)
                return BlockReadResult.Fail(1167, "The device is not connected.");

            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            return BlockReadResult.Ok(buffer.Length);
        }

        public void Dispose()
        {
        }
    }
}
