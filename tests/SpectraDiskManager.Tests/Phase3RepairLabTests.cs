using System.Security.Cryptography;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Diagnostics;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Forensics;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Core.Smart;
using SpectraDiskManager.Platform.Windows;
using SpectraDiskManager.Repair.Imaging;
using SpectraDiskManager.Repair.IO;
using SpectraDiskManager.Repair.PartitionRepair;
using SpectraDiskManager.Repair.Safety;
using SpectraDiskManager.Repair.Testing;

namespace SpectraDiskManager.Tests;

public sealed class Phase3RepairLabTests
{
    [Fact]
    public void ReadOnlyAssemblies_NeverReferenceRepairModule()
    {
        var coreRefs = typeof(IBlockDevice).Assembly.GetReferencedAssemblies();
        var winRefs = typeof(WindowsRawDisk).Assembly.GetReferencedAssemblies();

        Assert.DoesNotContain(coreRefs, a => string.Equals(a.Name, "SpectraDiskManager.Repair", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(winRefs, a => string.Equals(a.Name, "SpectraDiskManager.Repair", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RepairSafetyGuard_BlocksSystemDiskUnconditionally_AndFormatsPhrases()
    {
        var sysDrive = new PhysicalDriveInfo { Index = 0, DevicePath = @"\\.\PhysicalDrive0", IsSystemDisk = true };
        Assert.Throws<InvalidOperationException>(() => RepairSafetyGuard.EnsureNotSystemDisk(sysDrive));

        var disguisedSysDrive = new PhysicalDriveInfo { Index = 1, DevicePath = @"\\.\PhysicalDrive1", IsSystemDisk = false };
        var fakeLocator = new StubVolumeLocator([1]);
        Assert.Throws<InvalidOperationException>(() => RepairSafetyGuard.EnsureNotSystemDisk(disguisedSysDrive, fakeLocator));

        var usbDrive = new PhysicalDriveInfo { Index = 2, DevicePath = @"\\.\PhysicalDrive2", BusType = StorageBusType.Usb, IsSystemDisk = false };
        RepairSafetyGuard.EnsureNotSystemDisk(usbDrive, fakeLocator);
        Assert.Equal("WRITE DISK 2", RepairSafetyGuard.RequiredConfirmationPhrase(usbDrive));

        var imgDrive = new PhysicalDriveInfo { Index = -1, DevicePath = @"C:\Temp\test.img", BusType = StorageBusType.ImageFile };
        RepairSafetyGuard.EnsureNotSystemDisk(imgDrive, fakeLocator);
        Assert.Equal("WRITE IMAGE", RepairSafetyGuard.RequiredConfirmationPhrase(imgDrive));
    }

    [Fact]
    public void PartitionRepairPlanner_RestoresDamagedPrimaryGptFromBackup_AndSupportsRollback()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SpectraPhase3Gpt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string imgPath = Path.Combine(tempDir, "damaged.img");
            string backupDir = Path.Combine(tempDir, "backups");
            PracticeImageBuilder.CreateDamagedGpt(imgPath);

            // Confirm primary GPT is indeed broken before repair (LBA 1..33 zeroed).
            using (var ro = new FileBlockDevice(imgPath))
            using (var s = new BlockDeviceStream(ro))
            {
                var before = PartitionTableReader.Read(s, ro.SectorSize);
                Assert.Null(before.PrimaryGpt);
                Assert.NotNull(before.BackupGpt);
                Assert.True(before.BackupGpt!.HeaderCrcValid);
            }

            // Build dry-run plan and inspect diff.
            RepairPlan plan;
            using (var ro = new FileBlockDevice(imgPath))
                plan = PartitionRepairPlanner.PlanRestorePrimaryGptFromBackup(ro);

            string diffText = plan.FormatFullPreview();
            Assert.Contains("EFI PART", diffText, StringComparison.Ordinal);
            Assert.True(plan.TotalChangedBytes > 0);

            // Execute plan with automatic pre-write CRC-32 backup.
            RepairExecutionResult exec;
            using (var rw = new FileWritableBlockDevice(imgPath))
                exec = PartitionRepairPlanner.ExecutePlan(rw, plan, backupDir);

            Assert.NotNull(exec.BackupPath);
            Assert.True(File.Exists(exec.BackupPath));
            Assert.Equal(PartitionScheme.Gpt, exec.VerifiedLayout.Scheme);
            Assert.NotNull(exec.VerifiedLayout.PrimaryGpt);
            Assert.True(exec.VerifiedLayout.PrimaryGpt!.HeaderCrcValid);
            Assert.Equal(2, exec.VerifiedLayout.Partitions.Count);

            // Rollback from .bak -> restores original damaged state byte-for-byte!
            using (var rw = new FileWritableBlockDevice(imgPath))
            {
                var rolledBack = PartitionRepairPlanner.RollbackFromBackup(rw, exec.BackupPath!);
                Assert.Null(rolledBack.PrimaryGpt);
                Assert.NotNull(rolledBack.BackupGpt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PartitionRepairPlanner_RebuildsGptAndMbrFromRecoveredPartitions()
    {
        var raw = new byte[16384 * 512]; // 8 MiB
        // Place boot code marker at bytes 0..3 to ensure MBR rebuild preserves boot code.
        raw[0] = 0xFA; raw[1] = 0x33; raw[2] = 0xC0; raw[3] = 0x8E;
        "NTFS    "u8.CopyTo(raw.AsSpan(2048 * 512 + 3));

        var part = new PartitionEntry
        {
            Number = 1,
            StartLba = 2048,
            SectorCount = 4096,
            SectorSize = 512,
            Name = "RestoredNTFS",
            FileSystem = FileSystemKind.Ntfs,
            IsActive = true,
        };

        // 1. Rebuild MBR
        using (var dev = new MemoryWritableBlockDevice((byte[])raw.Clone()))
        {
            var plan = PartitionRepairPlanner.PlanRebuildMbr(dev, [part]);
            var res = PartitionRepairPlanner.ExecutePlan(dev, plan);
            Assert.Equal(PartitionScheme.Mbr, res.VerifiedLayout.Scheme);
            Assert.Single(res.VerifiedLayout.Partitions);
            Assert.Equal(0xFA, dev.Buffer[0]); // boot code preserved!
            Assert.Equal(FileSystemKind.Ntfs, res.VerifiedLayout.Partitions[0].FileSystem);
        }

        // 2. Rebuild GPT
        using (var dev = new MemoryWritableBlockDevice((byte[])raw.Clone()))
        {
            var plan = PartitionRepairPlanner.PlanRebuildGpt(dev, [part]);
            var res = PartitionRepairPlanner.ExecutePlan(dev, plan);
            Assert.Equal(PartitionScheme.Gpt, res.VerifiedLayout.Scheme);
            Assert.True(res.VerifiedLayout.PrimaryGpt?.HeaderCrcValid);
            Assert.True(res.VerifiedLayout.BackupGpt?.HeaderCrcValid);
            Assert.Equal("RestoredNTFS", res.VerifiedLayout.Partitions[0].Name);
        }
    }

    [Fact]
    public void FakeCapacityTester_DistinguishesGenuine_WrapAroundFake_AndBlackHoleFakeDrives()
    {
        // 1. Genuine 2 MiB drive -> Genuine verdict in both QuickProbe and FullSurfaceVerify.
        using (var genuine = new MemoryWritableBlockDevice(new byte[2 * 1024 * 1024]))
        {
            var quick = FakeCapacityTester.Run(genuine, CapacityTestMode.QuickProbe);
            Assert.Equal(CapacityVerdict.Genuine, quick.Verdict);
            Assert.Equal(0, quick.WrappedSectors);
            Assert.Equal(0, quick.CorruptSectors);

            var full = FakeCapacityTester.Run(genuine, CapacityTestMode.FullSurfaceVerify);
            Assert.Equal(CapacityVerdict.Genuine, full.Verdict);
            Assert.Equal(genuine.Length, full.VerifiedGoodBytes);
        }

        // 2. Counterfeit Wrap-Around USB stick: reports 8 MiB, actually wraps every 1 MiB!
        using (var fakeWrap = new FakeWrapBlockDevice(reportedSize: 8 * 1024 * 1024, realSize: 1 * 1024 * 1024))
        {
            var res = FakeCapacityTester.Run(fakeWrap, CapacityTestMode.QuickProbe);
            Assert.Equal(CapacityVerdict.FakeCapacityDetected, res.Verdict);
            Assert.True(res.WrappedSectors > 0);
            Assert.NotNull(res.EstimatedRealBytes);
            Assert.True(res.EstimatedRealBytes <= 1 * 1024 * 1024);
        }

        // 3. Black-Hole Fake USB stick: reports 4 MiB, real NAND is a non-power-of-two 1.5 MiB -> binary search pinpoints ~1.5 MiB!
        const long realNonPow2 = 1536 * 1024;
        using (var fakeHole = new FakeBlackHoleBlockDevice(reportedSize: 4 * 1024 * 1024, realSize: realNonPow2))
        {
            var res = FakeCapacityTester.Run(fakeHole, CapacityTestMode.QuickProbe);
            Assert.Equal(CapacityVerdict.FakeCapacityDetected, res.Verdict);
            Assert.True(res.CorruptSectors > 0);
            Assert.NotNull(res.EstimatedRealBytes);
            Assert.InRange(res.EstimatedRealBytes!.Value, realNonPow2 - (16 * 1024), realNonPow2 + (16 * 1024));
        }
    }

    [Fact]
    public void ImageCloner_ClonesAndVerifiesSha256_AndDiskWiper_ResetsHeadersAndZeroVerifies()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SpectraPhase3Clone_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sourceData = new byte[5 * 1024 * 1024]; // 5 MiB
            new Random(314).NextBytes(sourceData);
            string srcPath = Path.Combine(tempDir, "source.img");
            File.WriteAllBytes(srcPath, sourceData);

            using var target = new MemoryWritableBlockDevice(new byte[5 * 1024 * 1024]);
            var clone = ImageCloner.Clone(srcPath, target, verifySha256: true);
            Assert.True(clone.Completed);
            Assert.True(clone.VerifiedMatch);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(sourceData)).ToLowerInvariant(), clone.SourceSha256);
            Assert.Equal(clone.SourceSha256, clone.TargetSha256);
            Assert.Equal(sourceData, target.Buffer);

            // Quick Header Reset: zeroes first 2 MiB and last 2 MiB, leaving middle 1 MiB intact!
            var headerWipe = DiskWiper.Wipe(target, WipeMode.QuickHeaderReset);
            Assert.True(headerWipe.Completed);
            Assert.All(target.Buffer[..(2 * 1024 * 1024)], b => Assert.Equal(0, b));
            Assert.All(target.Buffer[(3 * 1024 * 1024)..], b => Assert.Equal(0, b));
            Assert.Equal(sourceData.AsSpan(2 * 1024 * 1024, 1024 * 1024).ToArray(), target.Buffer.AsSpan(2 * 1024 * 1024, 1024 * 1024).ToArray());

            // Full Zero + Verify: zeroes everything and verifies 100% zeros.
            var fullZero = DiskWiper.Wipe(target, WipeMode.ZeroAndVerify);
            Assert.True(fullZero.Completed);
            Assert.True(fullZero.VerifiedZero);
            Assert.All(target.Buffer, b => Assert.Equal(0, b));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ReadSpeedProfiler_AndCaseReportBuilder_ProduceCompleteDiagnostics()
    {
        var data = new byte[4 * 1024 * 1024];
        using var dev = new MemoryBlockDevice(data, 512, "speed-test");

        var profile = ReadSpeedProfiler.Run(dev, sampleCount: 16, sampleSizeBytes: 64 * 1024);
        Assert.Equal(16, profile.Samples.Count);
        Assert.Equal(0, profile.ErrorZones);
        Assert.True(profile.PeakBytesPerSecond > 0);

        var input = new CaseReportInput
        {
            Drive = new PhysicalDriveInfo { Index = 2, DevicePath = @"\\.\PhysicalDrive2", Model = "BenchUSB", BusType = StorageBusType.Usb, SizeBytes = data.Length },
            Smart = SmartReport.NotAvailable("USB flash"),
            UsbDiagnostics = new UsbDeviceDiagnostics { Vid = "13FE", Pid = "4300", VendorName = "Phison Electronics", ControllerHint = "Phison controller" },
            SpeedProfile = profile,
        };

        string md = CaseReportBuilder.BuildMarkdown(input);
        Assert.Contains("SpectraDiskManager", md, StringComparison.Ordinal);
        Assert.Contains("13FE:4300", md, StringComparison.Ordinal);
        Assert.Contains("Read-Speed Profile", md, StringComparison.Ordinal);

        string json = CaseReportBuilder.BuildJson(input);
        Assert.Contains("\"VidPid\": \"13FE:4300\"", json, StringComparison.Ordinal);

        // Regression test: Hash manifest for a raw physical drive includes *PhysicalDrive1 instead of blank filename.
        using var hashMs = new MemoryStream([1, 2, 3, 4], writable: false);
        var hashRes = HashCalculator.Compute(hashMs, @"\\.\PhysicalDrive1");
        Assert.Contains("*PhysicalDrive1", hashRes.ToManifestText(), StringComparison.Ordinal);

        // VendorCo ProductCode counterfeit flash detection hint.
        string vendorCoHint = UsbVendorCatalog.InferControllerHint(null, "VendorCo ProductCode", hasMedia: true, configError: 0);
        Assert.Contains("counterfeit", vendorCoHint, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubVolumeLocator(int[] systemDisks) : IVolumeLocator
    {
        public IReadOnlyList<int> GetPhysicalDrivesForPath(string path) => systemDisks;
    }

    private sealed class FakeWrapBlockDevice(long reportedSize, long realSize) : IWritableBlockDevice
    {
        private readonly byte[] _backing = new byte[realSize];

        public string Name => "fake-wrap-usb";

        public long Length => reportedSize;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            for (int i = 0; i < buffer.Length; i += SectorSize)
            {
                long mapped = (offset + i) % realSize;
                _backing.AsSpan((int)mapped, SectorSize).CopyTo(buffer.Slice(i, SectorSize));
            }

            return BlockReadResult.Ok(buffer.Length);
        }

        public BlockWriteResult Write(long offset, ReadOnlySpan<byte> data)
        {
            BlockDeviceGuard.ValidateRead(this, offset, data.Length);
            for (int i = 0; i < data.Length; i += SectorSize)
            {
                long mapped = (offset + i) % realSize;
                data.Slice(i, SectorSize).CopyTo(_backing.AsSpan((int)mapped, SectorSize));
            }

            return BlockWriteResult.Ok(data.Length);
        }

        public void Flush()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeBlackHoleBlockDevice(long reportedSize, long realSize) : IWritableBlockDevice
    {
        private readonly byte[] _backing = new byte[realSize];

        public string Name => "fake-blackhole-usb";

        public long Length => reportedSize;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            buffer.Clear();
            if (offset < realSize)
            {
                int avail = (int)Math.Min(buffer.Length, realSize - offset);
                _backing.AsSpan((int)offset, avail).CopyTo(buffer);
            }

            return BlockReadResult.Ok(buffer.Length);
        }

        public BlockWriteResult Write(long offset, ReadOnlySpan<byte> data)
        {
            BlockDeviceGuard.ValidateRead(this, offset, data.Length);
            if (offset < realSize)
            {
                int avail = (int)Math.Min(data.Length, realSize - offset);
                data[..avail].CopyTo(_backing.AsSpan((int)offset, avail));
            }

            return BlockWriteResult.Ok(data.Length);
        }

        public void Flush()
        {
        }

        public void Dispose()
        {
        }
    }
}
