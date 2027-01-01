using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Repair.IO;

namespace SpectraDiskManager.Repair.Imaging;

public sealed record WriteOperationProgress(string Phase, long BytesProcessed, long TotalBytes, double RateBytesPerSecond)
{
    public double Percent => TotalBytes <= 0 ? 0 : Math.Min(100.0, BytesProcessed * 100.0 / TotalBytes);
}

public sealed record CloneResult(
    bool Completed,
    bool Cancelled,
    bool VerifiedMatch,
    long BytesWritten,
    string SourceSha256,
    string? TargetSha256,
    TimeSpan Elapsed,
    string Summary);

/// <summary>Clones a raw disk image (.img / .dd) onto a replacement disk/image with optional SHA-256 read-back verification.</summary>
public static class ImageCloner
{
    private const int ChunkBytes = 1024 * 1024;

    public static CloneResult Clone(
        string sourceImagePath,
        IWritableBlockDevice target,
        bool verifySha256 = true,
        bool allowTruncate = false,
        IProgress<WriteOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceImagePath);
        ArgumentNullException.ThrowIfNull(target);
        if (DevicePathGuard.LooksLikeDevicePath(sourceImagePath))
            throw new ArgumentException("Source must be a regular image file.", nameof(sourceImagePath));

        using var src = new FileStream(sourceImagePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, FileOptions.SequentialScan);
        long srcLen = src.Length;
        if (srcLen <= 0)
            throw new InvalidOperationException("Source image file is empty.");
        if (srcLen > target.Length && !allowTruncate)
            throw new InvalidOperationException($"Source image ({ByteSize.Format(srcLen)}) is larger than target ({ByteSize.Format(target.Length)}). Choose a larger replacement drive.");

        long bytesToCopy = Math.Min(srcLen, target.Length);
        int sector = target.SectorSize;
        var buffer = new byte[ChunkBytes];
        long totalWork = verifySha256 ? bytesToCopy * 2 : bytesToCopy;
        long done = 0;

        using var srcHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;

        // Pass 1: Write image to target while hashing the source stream.
        while (done < bytesToCopy)
        {
            if (cancellationToken.IsCancellationRequested)
                return new CloneResult(false, true, false, done, string.Empty, null, sw.Elapsed, "Clone cancelled during write pass.");

            int want = (int)Math.Min(ChunkBytes, bytesToCopy - done);
            int read = src.ReadAtLeast(buffer.AsSpan(0, want), want, throwOnEndOfStream: false);
            if (read <= 0)
                break;

            srcHasher.AppendData(buffer, 0, read);

            int alignedWrite = (int)BlockDeviceGuard.AlignUp(read, sector);
            if (alignedWrite > read)
                buffer.AsSpan(read, alignedWrite - read).Clear();

            var wr = target.Write(done, buffer.AsSpan(0, alignedWrite));
            if (!wr.IsSuccess)
                throw new IOException($"Clone write failed at byte 0x{done:X}: {wr.ErrorMessage} [code {wr.ErrorCode}]");

            done += read;
            if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
            {
                lastReport = sw.Elapsed;
                progress?.Report(new WriteOperationProgress("Writing image to target", done, totalWork, done / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
            }
        }

        target.Flush();
        string srcSha = Convert.ToHexString(srcHasher.GetHashAndReset()).ToLowerInvariant();

        if (!verifySha256)
        {
            sw.Stop();
            progress?.Report(new WriteOperationProgress("Clone complete", totalWork, totalWork, done / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
            return new CloneResult(true, false, true, done, srcSha, null, sw.Elapsed, $"Cloned {ByteSize.Format(done)} in {sw.Elapsed.TotalSeconds:0.0}s (SHA-256: {srcSha}).");
        }

        // Pass 2: Read back written sectors from target and compare SHA-256.
        using var dstHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long verified = 0;
        var swVerify = Stopwatch.StartNew();
        while (verified < done)
        {
            if (cancellationToken.IsCancellationRequested)
                return new CloneResult(false, true, false, done, srcSha, null, sw.Elapsed, "Clone written, but verification pass was cancelled.");

            int want = (int)Math.Min(ChunkBytes, done - verified);
            int alignedRead = (int)BlockDeviceGuard.AlignUp(want, sector);
            var rd = target.Read(verified, buffer.AsSpan(0, alignedRead));
            if (!rd.IsSuccess)
                throw new IOException($"Verification read failed at byte 0x{verified:X}: {rd.ErrorMessage} [code {rd.ErrorCode}]");

            dstHasher.AppendData(buffer, 0, want);
            verified += want;

            if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
            {
                lastReport = sw.Elapsed;
                progress?.Report(new WriteOperationProgress("Verifying SHA-256 read-back", done + verified, totalWork, verified / Math.Max(0.001, swVerify.Elapsed.TotalSeconds)));
            }
        }

        sw.Stop();
        string dstSha = Convert.ToHexString(dstHasher.GetHashAndReset()).ToLowerInvariant();
        bool match = string.Equals(srcSha, dstSha, StringComparison.OrdinalIgnoreCase);
        progress?.Report(new WriteOperationProgress(match ? "Clone verified (SHA-256 match)" : "SHA-256 MISMATCH!", totalWork, totalWork, done / Math.Max(0.001, sw.Elapsed.TotalSeconds)));

        string msg = match
            ? $"CLONE VERIFIED 100% — {ByteSize.Format(done)} written & SHA-256 matched ({srcSha[..16]}...) in {sw.Elapsed.TotalSeconds:0.0}s."
            : $"VERIFICATION MISMATCH! Source SHA-256 ({srcSha}) != Target SHA-256 ({dstSha}). Target drive may have bad flash or fake capacity!";
        return new CloneResult(match, false, match, done, srcSha, dstSha, sw.Elapsed, msg);
    }
}

public enum WipeMode
{
    /// <summary>Zeroes the first 2 MiB and last 2 MiB (clears MBR, Primary GPT, Backup GPT, and early boot sectors).</summary>
    QuickHeaderReset,

    /// <summary>Overwrites every sector on the device with 0x00.</summary>
    FullZeroFill,

    /// <summary>Overwrites every sector on the device with cryptographically strong random bytes.</summary>
    FullRandomFill,

    /// <summary>Full 0x00 zero-fill followed by a complete read-back check confirming every byte is 0x00.</summary>
    ZeroAndVerify,
}

public sealed record WipeResult(bool Completed, bool Cancelled, bool VerifiedZero, long BytesWiped, TimeSpan Elapsed, string Summary);

/// <summary>Secure disk/image wiper and partition-header reset engine.</summary>
public static class DiskWiper
{
    private const int ChunkBytes = 1024 * 1024;

    public static WipeResult Wipe(
        IWritableBlockDevice target,
        WipeMode mode,
        IProgress<WriteOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        int sector = target.SectorSize;
        long alignedLen = BlockDeviceGuard.AlignDown(target.Length, sector);
        if (alignedLen <= 0)
            throw new InvalidOperationException("Target device has zero usable sectors.");

        var ranges = new List<(long Offset, long Length)>();
        if (mode == WipeMode.QuickHeaderReset)
        {
            long edge = Math.Min(2L * 1024 * 1024, alignedLen);
            edge = BlockDeviceGuard.AlignDown(edge, sector);
            ranges.Add((0, edge));
            if (alignedLen > edge * 2)
                ranges.Add((alignedLen - edge, edge));
            else if (alignedLen > edge)
                ranges.Add((edge, alignedLen - edge));
        }
        else
        {
            ranges.Add((0, alignedLen));
        }

        long totalWrite = ranges.Sum(r => r.Length);
        long totalWork = mode == WipeMode.ZeroAndVerify ? totalWrite * 2 : totalWrite;
        var buffer = new byte[ChunkBytes];
        long done = 0;
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;

        foreach (var (start, length) in ranges)
        {
            long pos = start;
            long end = start + length;
            while (pos < end)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new WipeResult(false, true, false, done, sw.Elapsed, "Wipe cancelled.");

                int chunk = (int)Math.Min(ChunkBytes, end - pos);
                if (mode == WipeMode.FullRandomFill)
                    RandomNumberGenerator.Fill(buffer.AsSpan(0, chunk));
                else
                    buffer.AsSpan(0, chunk).Clear();

                var wr = target.Write(pos, buffer.AsSpan(0, chunk));
                if (!wr.IsSuccess)
                    throw new IOException($"Wipe write failed at byte 0x{pos:X}: {wr.ErrorMessage} [code {wr.ErrorCode}]");

                pos += chunk;
                done += chunk;
                if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
                {
                    lastReport = sw.Elapsed;
                    progress?.Report(new WriteOperationProgress($"Wiping ({mode})", done, totalWork, done / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
                }
            }
        }

        target.Flush();

        if (mode != WipeMode.ZeroAndVerify)
        {
            sw.Stop();
            progress?.Report(new WriteOperationProgress("Wipe complete", totalWork, totalWork, done / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
            return new WipeResult(true, false, false, done, sw.Elapsed, $"Wiped {ByteSize.Format(done)} ({mode}) in {sw.Elapsed.TotalSeconds:0.0}s.");
        }

        long verified = 0;
        long nonZeroBytes = 0;
        foreach (var (start, length) in ranges)
        {
            long pos = start;
            long end = start + length;
            while (pos < end)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new WipeResult(false, true, false, done, sw.Elapsed, "Zero-fill completed, but verification was cancelled.");

                int chunk = (int)Math.Min(ChunkBytes, end - pos);
                var rd = target.Read(pos, buffer.AsSpan(0, chunk));
                if (!rd.IsSuccess)
                    throw new IOException($"Zero verify read failed at byte 0x{pos:X}: {rd.ErrorMessage} [code {rd.ErrorCode}]");

                for (int i = 0; i < chunk; i++)
                {
                    if (buffer[i] != 0)
                        nonZeroBytes++;
                }

                pos += chunk;
                verified += chunk;
                if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
                {
                    lastReport = sw.Elapsed;
                    progress?.Report(new WriteOperationProgress("Verifying zero-fill", done + verified, totalWork, verified / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
                }
            }
        }

        sw.Stop();
        bool allZero = nonZeroBytes == 0;
        progress?.Report(new WriteOperationProgress(allZero ? "Zero-fill verified" : "Non-zero bytes detected!", totalWork, totalWork, done / Math.Max(0.001, sw.Elapsed.TotalSeconds)));
        string msg = allZero
            ? $"ZERO-FILL VERIFIED 100% — {ByteSize.Format(done)} confirmed all 0x00 in {sw.Elapsed.TotalSeconds:0.0}s."
            : string.Create(CultureInfo.InvariantCulture, $"WARNING: {nonZeroBytes:N0} non-zero byte(s) remained after zero-fill (drive may be write-protected or failing)!");
        return new WipeResult(allZero, false, allZero, done, sw.Elapsed, msg);
    }
}
