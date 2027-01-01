using SpectraDiskManager.Core.Imaging;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Tests;

public sealed class RescueMapAndImagerTests
{
    [Fact]
    public void RescueMap_MarkMergesNeighbors_AndRoundTripsDdrescueFormat()
    {
        var map = new RescueMap(1024 * 1024);
        map.Mark(0, 65536, BlockStatus.Finished);
        map.Mark(65536, 65536, BlockStatus.Finished); // should merge with previous
        map.Mark(131072, 4096, BlockStatus.BadSector);
        map.Mark(262144, 8192, BlockStatus.NonTrimmed);
        map.CurrentPosition = 135168;
        map.CurrentPhase = RescuePhase.Trimming;
        map.CurrentPass = 2;

        Assert.Equal(131072, map.BytesWith(BlockStatus.Finished));
        Assert.Equal(4096, map.BytesWith(BlockStatus.BadSector));
        Assert.Equal(8192, map.BytesWith(BlockStatus.NonTrimmed));
        Assert.Equal(BlockStatus.Finished, map.StatusAt(65536));

        string serialized = map.Serialize("SpectraDiskManager test");
        var parsed = RescueMap.Parse(serialized, 1024 * 1024);

        Assert.Equal(map.CurrentPosition, parsed.CurrentPosition);
        Assert.Equal(map.CurrentPhase, parsed.CurrentPhase);
        Assert.Equal(map.CurrentPass, parsed.CurrentPass);
        Assert.Equal(map.Snapshot(), parsed.Snapshot());

        // Heatmap summary must conserve total bytes and surface bad sectors as dominant.
        var cells = parsed.Summarize(64);
        Assert.Equal(1024 * 1024, cells.Sum(c => c.Length));
        Assert.Contains(cells, c => c.Dominant == BlockStatus.BadSector);
    }

    [Fact]
    public void RescueImager_MultiPass_IsolatesPermanentBadSectorsAndRecoversIntermittentSectors()
    {
        const int sector = 512;
        const int totalSectors = 256; // 128 KiB
        var data = new byte[totalSectors * sector];
        new Random(42).NextBytes(data);

        // Sector 50 is permanently unreadable; sector 52 fails on Trim + Retry 1, then recovers on Retry 2 (reverse pass).
        using var source = new SimulatedFaultyDevice(
            data,
            permanentBadSectors: [50],
            transientFailuresBySector: new Dictionary<int, int> { [52] = 2 });

        var target = new MemoryImageTarget(data.Length);
        var map = new RescueMap(data.Length);
        var options = new ImagingOptions
        {
            CopyBlockSize = 8 * sector,
            MinSkipSize = 8 * sector,
            MaxSkipSize = 16 * sector,
            SkipOnError = true,
            Trim = true,
            Scrape = true,
            RetryPasses = 2,
        };

        var imager = new RescueImager(source, target, map, options);
        var result = imager.Run(CancellationToken.None);

        Assert.True(result.Completed);
        Assert.False(result.Cancelled);
        Assert.Null(result.Error);

        // Only sector 50 should remain bad; sector 52 must have been recovered on retry!
        Assert.Equal(sector, result.Final.Bad);
        Assert.Equal(1, result.Final.BadAreas);
        Assert.Equal(data.Length - sector, result.Final.Rescued);
        Assert.Equal(BlockStatus.BadSector, map.StatusAt(50 * sector));
        Assert.Equal(BlockStatus.Finished, map.StatusAt(52 * sector));

        // Verify every healthy + recovered sector matches the source byte-for-byte.
        for (int s = 0; s < totalSectors; s++)
        {
            if (s == 50)
                continue;
            Assert.Equal(
                data.AsSpan(s * sector, sector).ToArray(),
                target.Bytes.AsSpan(s * sector, sector).ToArray());
        }
    }

    [Fact]
    public void RescueImager_PauseAndResumeFromSavedMapFile_CompletesWithoutDataLoss()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SpectraDiskManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const int sector = 512;
            var data = new byte[128 * sector]; // 64 KiB
            new Random(99).NextBytes(data);

            string imgPath = Path.Combine(tempDir, "disk.img");
            string mapPath = Path.Combine(tempDir, "disk.map");

            // Run 1: cancel after 3 reads -> saves map atomically.
            using var cts1 = new CancellationTokenSource();
            using (var source1 = new CancelAfterReadsDevice(data, cancelAfter: 3, cts1))
            using (var target1 = new FileImageTarget(imgPath, data.Length))
            {
                var map1 = new RescueMap(data.Length);
                var opts = new ImagingOptions { CopyBlockSize = 4 * sector, RetryPasses = 0 };
                var res1 = new RescueImager(source1, target1, map1, opts, mapPath).Run(cts1.Token);
                Assert.True(res1.Cancelled);
                Assert.True(res1.Final.Rescued > 0);
                Assert.True(res1.Final.Rescued < data.Length);
            }

            Assert.True(File.Exists(mapPath));

            // Run 2: reload mapfile and resume to 100%.
            var resumedMap = RescueMap.Load(mapPath, data.Length);
            long rescuedBefore = resumedMap.BytesWith(BlockStatus.Finished);
            Assert.True(rescuedBefore > 0);

            using (var source2 = new MemoryBlockDevice(data))
            using (var target2 = new FileImageTarget(imgPath, data.Length))
            {
                var opts = new ImagingOptions { CopyBlockSize = 4 * sector, RetryPasses = 0 };
                var res2 = new RescueImager(source2, target2, resumedMap, opts, mapPath).Run(CancellationToken.None);
                Assert.True(res2.Completed);
                Assert.Equal(data.Length, res2.Final.Rescued);
                // SessionBytesRead must only cover what was left to read!
                Assert.Equal(data.Length - rescuedBefore, res2.Final.SessionBytesRead);
            }

            Assert.Equal(data, File.ReadAllBytes(imgPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class MemoryImageTarget(long size) : IImageTarget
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

    private sealed class SimulatedFaultyDevice(byte[] data, HashSet<int> permanentBadSectors, Dictionary<int, int> transientFailuresBySector) : IBlockDevice
    {
        private readonly Dictionary<int, int> _remainingFailures = new(transientFailuresBySector);

        public string Name => "simulated-faulty";

        public long Length => data.Length;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            int firstSector = (int)(offset / SectorSize);
            int count = buffer.Length / SectorSize;
            for (int s = firstSector; s < firstSector + count; s++)
            {
                if (permanentBadSectors.Contains(s))
                    return BlockReadResult.Fail(23, "Permanent bad sector.");
                if (_remainingFailures.TryGetValue(s, out int rem) && rem > 0)
                {
                    _remainingFailures[s] = rem - 1;
                    return BlockReadResult.Fail(23, "Transient read error.");
                }
            }

            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            return BlockReadResult.Ok(buffer.Length);
        }

        public void Dispose()
        {
        }
    }

    private sealed class CancelAfterReadsDevice(byte[] data, int cancelAfter, CancellationTokenSource cts) : IBlockDevice
    {
        private int _reads;

        public string Name => "cancel-test";

        public long Length => data.Length;

        public int SectorSize => 512;

        public BlockReadResult Read(long offset, Span<byte> buffer)
        {
            BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            if (++_reads >= cancelAfter)
                cts.Cancel();
            return BlockReadResult.Ok(buffer.Length);
        }

        public void Dispose()
        {
        }
    }
}
