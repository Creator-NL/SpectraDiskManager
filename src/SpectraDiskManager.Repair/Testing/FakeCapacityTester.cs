using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Repair.IO;

namespace SpectraDiskManager.Repair.Testing;

public enum CapacityTestMode
{
    /// <summary>Fast checkpoint probe across powers-of-two &amp; evenly distributed LBAs (seconds even on "2 TB" fake sticks).</summary>
    QuickProbe,

    /// <summary>Exhaustive H2testw/f3-style write + read-back verification of every sector on the device.</summary>
    FullSurfaceVerify,
}

public enum CapacityVerdict
{
    Genuine,
    FakeCapacityDetected,
    CorruptOrFailing,
    Cancelled,
}

public sealed record CapacityTestProgress(
    string Phase,
    long BytesProcessed,
    long TotalBytes,
    double WriteRateBps,
    double ReadRateBps,
    long VerifiedBytes,
    long WrappedSectors,
    long CorruptSectors,
    long IoErrors)
{
    public double Percent => TotalBytes <= 0 ? 0 : Math.Min(100.0, BytesProcessed * 100.0 / TotalBytes);
}

public sealed record CapacityTestResult(
    CapacityTestMode Mode,
    CapacityVerdict Verdict,
    long ReportedBytes,
    long? EstimatedRealBytes,
    long VerifiedGoodBytes,
    long WrappedSectors,
    long CorruptSectors,
    long IoErrors,
    double WriteRateBps,
    double ReadRateBps,
    TimeSpan Elapsed,
    string Summary);

/// <summary>
/// Destructive counterfeit USB / SD capacity tester (H2testw / f3 style).
/// Writes unique session-tagged deterministic sector signatures, flushes, and verifies them back
/// to detect silent address wrap-around (fake NAND firmware) and silent black-hole/corrupt flash.
/// </summary>
public static class FakeCapacityTester
{
    private static ReadOnlySpan<byte> TagMagic => "SPDMFAKE"u8;

    public static CapacityTestResult Run(
        IWritableBlockDevice target,
        CapacityTestMode mode,
        IProgress<CapacityTestProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        int sector = target.SectorSize;
        long totalSectors = target.Length / sector;
        if (totalSectors < 4)
            throw new InvalidOperationException("Target device is too small for capacity verification.");

        ulong nonce = BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8));
        var ranges = mode == CapacityTestMode.QuickProbe
            ? BuildQuickProbeRanges(totalSectors, sector)
            : BuildFullRanges(totalSectors, sector);

        long totalBytes = ranges.Sum(r => r.SectorCount * sector);
        long writtenBytes = 0;
        long readBytes = 0;
        long verifiedBytes = 0;
        long wrappedSectors = 0;
        long corruptSectors = 0;
        long ioErrors = 0;
        long? firstWrapOffset = null;
        long? firstBadOffset = null;
        long highestVerifiedOffset = 0;

        int maxChunkBytes = (int)ranges.Max(r => r.SectorCount * sector);
        var buf = new byte[maxChunkBytes];
        var swTotal = Stopwatch.StartNew();
        var swWrite = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;

        // ----------------------------------------------------------- PHASE 1: WRITE TAGGED PATTERNS
        foreach (var range in ranges)
        {
            if (cancellationToken.IsCancellationRequested)
                return BuildResult(mode, CapacityVerdict.Cancelled, target.Length, null, verifiedBytes, wrappedSectors, corruptSectors, ioErrors, Rate(writtenBytes, swWrite), 0, swTotal.Elapsed);

            int len = (int)(range.SectorCount * sector);
            for (long i = 0; i < range.SectorCount; i++)
                FillTaggedSector(buf.AsSpan((int)(i * sector), sector), nonce, range.StartLba + i);

            var wr = target.Write(range.StartLba * sector, buf.AsSpan(0, len));
            if (!wr.IsSuccess)
                ioErrors++;
            writtenBytes += len;

            if (swTotal.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
            {
                lastReport = swTotal.Elapsed;
                progress?.Report(new CapacityTestProgress("Writing unique tagged blocks", writtenBytes, totalBytes * 2, Rate(writtenBytes, swWrite), 0, 0, 0, 0, ioErrors));
            }
        }

        target.Flush();
        swWrite.Stop();
        double writeRate = Rate(writtenBytes, swWrite);

        // ----------------------------------------------------------- PHASE 2: READ BACK & VERIFY
        var swRead = Stopwatch.StartNew();
        foreach (var range in ranges)
        {
            if (cancellationToken.IsCancellationRequested)
                return BuildResult(mode, CapacityVerdict.Cancelled, target.Length, firstWrapOffset, verifiedBytes, wrappedSectors, corruptSectors, ioErrors, writeRate, Rate(readBytes, swRead), swTotal.Elapsed);

            int len = (int)(range.SectorCount * sector);
            var rd = target.Read(range.StartLba * sector, buf.AsSpan(0, len));
            if (!rd.IsSuccess)
            {
                ioErrors++;
                corruptSectors += range.SectorCount;
            }
            else
            {
                for (long i = 0; i < range.SectorCount; i++)
                {
                    long expectedLba = range.StartLba + i;
                    var sec = buf.AsSpan((int)(i * sector), sector);
                    var status = VerifyTaggedSector(sec, nonce, expectedLba, out long foundLba);
                    if (status == SectorCheck.Ok)
                    {
                        verifiedBytes += sector;
                        highestVerifiedOffset = Math.Max(highestVerifiedOffset, (expectedLba + 1) * sector);
                    }
                    else if (status == SectorCheck.Wrapped)
                    {
                        wrappedSectors++;
                        // When writing higher LBA 'foundLba' overwrote 'expectedLba', the real capacity is (foundLba - expectedLba) * sector!
                        long wrapSpan = Math.Abs(foundLba - expectedLba) * sector;
                        if (wrapSpan > 0 && (firstWrapOffset is null || wrapSpan < firstWrapOffset))
                            firstWrapOffset = wrapSpan;
                    }
                    else
                    {
                        corruptSectors++;
                        firstBadOffset ??= expectedLba * sector;
                    }
                }
            }

            readBytes += len;
            if (swTotal.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
            {
                lastReport = swTotal.Elapsed;
                progress?.Report(new CapacityTestProgress("Verifying written blocks", totalBytes + readBytes, totalBytes * 2, writeRate, Rate(readBytes, swRead), verifiedBytes, wrappedSectors, corruptSectors, ioErrors));
            }
        }

        // In QuickProbe, if we saw a black-hole cutoff (good data below, failing data above),
        // run a fast 12-step binary search between highestVerifiedOffset and firstBadOffset
        // so we pinpoint the true NAND boundary tightly (e.g. 58.6 GiB instead of a coarse 62 GiB jump).
        if (mode == CapacityTestMode.QuickProbe && wrappedSectors == 0 && firstBadOffset is long hiBad && highestVerifiedOffset > 0 && hiBad > highestVerifiedOffset)
        {
            firstBadOffset = RefineCutoffBinarySearch(target, nonce, highestVerifiedOffset, hiBad, sector, cancellationToken);
        }

        swRead.Stop();
        swTotal.Stop();
        double readRate = Rate(readBytes, swRead);
        progress?.Report(new CapacityTestProgress("Completed", totalBytes * 2, totalBytes * 2, writeRate, readRate, verifiedBytes, wrappedSectors, corruptSectors, ioErrors));

        CapacityVerdict verdict;
        long? estReal = null;
        if (wrappedSectors > 0)
        {
            verdict = CapacityVerdict.FakeCapacityDetected;
            estReal = firstWrapOffset ?? highestVerifiedOffset;
        }
        else if (corruptSectors > 0 || ioErrors > 0)
        {
            // Black-hole fake drives often return all-0x00 / all-0xFF beyond real NAND capacity without wrapping.
            if (firstBadOffset is long cut && cut > 0 && verifiedBytes > 0)
            {
                verdict = CapacityVerdict.FakeCapacityDetected;
                estReal = cut;
            }
            else
            {
                verdict = CapacityVerdict.CorruptOrFailing;
                estReal = verifiedBytes;
            }
        }
        else
        {
            verdict = CapacityVerdict.Genuine;
            estReal = target.Length;
        }

        return BuildResult(mode, verdict, target.Length, estReal, verifiedBytes, wrappedSectors, corruptSectors, ioErrors, writeRate, readRate, swTotal.Elapsed);
    }

    private static long RefineCutoffBinarySearch(IWritableBlockDevice target, ulong nonce, long loGoodBytes, long hiBadBytes, int sector, CancellationToken ct)
    {
        int blockBytes = Math.Max(sector, 4096);
        long lo = BlockDeviceGuard.AlignDown(loGoodBytes, blockBytes);
        long hi = BlockDeviceGuard.AlignDown(hiBadBytes, blockBytes);
        var buf = new byte[blockBytes];
        long probeNonce = unchecked((long)nonce) ^ 0x55AA55AA55AA55AA;

        for (int step = 0; step < 12 && hi - lo > blockBytes * 2L && !ct.IsCancellationRequested; step++)
        {
            long mid = BlockDeviceGuard.AlignDown(lo + ((hi - lo) / 2), blockBytes);
            if (mid <= lo || mid >= hi)
                break;

            long startLba = mid / sector;
            int secCount = blockBytes / sector;
            for (int i = 0; i < secCount; i++)
                FillTaggedSector(buf.AsSpan(i * sector, sector), unchecked((ulong)probeNonce), startLba + i);

            var wr = target.Write(mid, buf);
            target.Flush();
            bool ok = wr.IsSuccess;
            if (ok)
            {
                buf.AsSpan().Clear();
                var rd = target.Read(mid, buf);
                ok = rd.IsSuccess;
                for (int i = 0; ok && i < secCount; i++)
                    ok = VerifyTaggedSector(buf.AsSpan(i * sector, sector), unchecked((ulong)probeNonce), startLba + i, out _) == SectorCheck.Ok;
            }

            if (ok)
                lo = mid + blockBytes;
            else
                hi = mid;
        }

        return hi;
    }

    private enum SectorCheck
    {
        Ok,
        Wrapped,
        Corrupt,
    }

    private static void FillTaggedSector(Span<byte> sec, ulong nonce, long lba)
    {
        TagMagic.CopyTo(sec[0..8]);
        BinaryPrimitives.WriteUInt64LittleEndian(sec[8..16], nonce);
        BinaryPrimitives.WriteInt64LittleEndian(sec[16..24], lba);

        ulong state = nonce ^ ((ulong)lba * 0x9E3779B97F4A7C15UL) ^ 0xA5A5A5A55A5A5A5AUL;
        if (state == 0)
            state = 0x123456789ABCDEF0UL;

        for (int off = 28; off + 8 <= sec.Length; off += 8)
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            BinaryPrimitives.WriteUInt64LittleEndian(sec[off..], state);
        }

        // Store CRC-32 over header + payload (skipping bytes 24..27).
        sec[24..28].Clear();
        uint crc = Crc32.Compute(sec);
        BinaryPrimitives.WriteUInt32LittleEndian(sec[24..28], crc);
    }

    private static SectorCheck VerifyTaggedSector(ReadOnlySpan<byte> sec, ulong nonce, long expectedLba, out long foundLba)
    {
        foundLba = -1;
        if (sec.Length < 32 || !sec[0..8].SequenceEqual(TagMagic))
            return SectorCheck.Corrupt;

        ulong readNonce = BinaryPrimitives.ReadUInt64LittleEndian(sec[8..16]);
        if (readNonce != nonce)
            return SectorCheck.Corrupt;

        foundLba = BinaryPrimitives.ReadInt64LittleEndian(sec[16..24]);
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sec[24..28]);

        // Verify payload integrity using a stack/small copy with CRC slot zeroed.
        byte[] copy = sec.ToArray();
        copy.AsSpan(24, 4).Clear();
        if (Crc32.Compute(copy) != storedCrc)
            return SectorCheck.Corrupt;

        return foundLba == expectedLba ? SectorCheck.Ok : SectorCheck.Wrapped;
    }

    private static List<(long StartLba, long SectorCount)> BuildQuickProbeRanges(long totalSectors, int sectorSize)
    {
        // Write 8-sector (4 KiB on 512B disks) checkpoints at LBA 0, powers of two, and 64 linear points across the disk.
        long blockSectors = Math.Max(1, 4096 / sectorSize);
        var starts = new SortedSet<long> { 0 };

        for (long lba = blockSectors; lba + blockSectors <= totalSectors; lba *= 2)
        {
            starts.Add(lba);
            if (lba > blockSectors)
                starts.Add(lba - blockSectors);
        }

        const int linearPoints = 64;
        for (int i = 0; i < linearPoints; i++)
        {
            long lba = (long)((Int128)(totalSectors - blockSectors) * i / Math.Max(1, linearPoints - 1));
            lba = (lba / blockSectors) * blockSectors;
            if (lba >= 0 && lba + blockSectors <= totalSectors)
                starts.Add(lba);
        }

        starts.Add(Math.Max(0, totalSectors - blockSectors));

        // Ensure non-overlapping ranges.
        var list = new List<(long, long)>(starts.Count);
        long prevEnd = 0;
        foreach (long s in starts)
        {
            if (s < prevEnd)
                continue;
            long count = Math.Min(blockSectors, totalSectors - s);
            if (count > 0)
            {
                list.Add((s, count));
                prevEnd = s + count;
            }
        }

        return list;
    }

    private static List<(long StartLba, long SectorCount)> BuildFullRanges(long totalSectors, int sectorSize)
    {
        long chunkSectors = Math.Max(1, (1024 * 1024) / sectorSize);
        var list = new List<(long, long)>((int)((totalSectors + chunkSectors - 1) / chunkSectors));
        for (long lba = 0; lba < totalSectors; lba += chunkSectors)
            list.Add((lba, Math.Min(chunkSectors, totalSectors - lba)));
        return list;
    }

    private static double Rate(long bytes, Stopwatch sw) => sw.Elapsed.TotalSeconds <= 0 ? 0 : bytes / sw.Elapsed.TotalSeconds;

    private static CapacityTestResult BuildResult(
        CapacityTestMode mode,
        CapacityVerdict verdict,
        long reportedBytes,
        long? estReal,
        long verifiedBytes,
        long wrappedSectors,
        long corruptSectors,
        long ioErrors,
        double writeRate,
        double readRate,
        TimeSpan elapsed)
    {
        string summary = verdict switch
        {
            CapacityVerdict.Genuine => $"GENUINE CAPACITY VERIFIED ({ByteSize.Format(reportedBytes)}): {ByteSize.Format(verifiedBytes)} checked with 0 wrap-around or corruption errors. Write {ByteSize.FormatRate(writeRate)}, Read {ByteSize.FormatRate(readRate)}.",
            CapacityVerdict.FakeCapacityDetected => string.Create(
                CultureInfo.InvariantCulture,
                $"COUNTERFEIT / FAKE CAPACITY DETECTED! Device claims {ByteSize.Format(reportedBytes)}, but real usable flash is approximately {ByteSize.Format(estReal ?? 0)} ({wrappedSectors:N0} wrapped sector(s), {corruptSectors:N0} black-hole/corrupt sector(s))."),
            CapacityVerdict.CorruptOrFailing => string.Create(
                CultureInfo.InvariantCulture,
                $"MEDIA CORRUPTION / FAILING FLASH: {corruptSectors:N0} corrupt sector(s), {ioErrors:N0} I/O error(s). Do not trust this drive with data."),
            _ => "Capacity verification cancelled by user.",
        };

        return new CapacityTestResult(mode, verdict, reportedBytes, estReal, verifiedBytes, wrappedSectors, corruptSectors, ioErrors, writeRate, readRate, elapsed, summary);
    }
}
