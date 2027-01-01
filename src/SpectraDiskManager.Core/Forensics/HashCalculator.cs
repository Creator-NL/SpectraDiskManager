using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Forensics;

public sealed record HashProgress(long BytesHashed, long TotalBytes)
{
    public double Percent => TotalBytes <= 0 ? 0 : BytesHashed * 100.0 / TotalBytes;
}

public sealed record HashResult(
    string TargetName,
    long BytesHashed,
    string Sha256Hex,
    string Md5Hex,
    TimeSpan Elapsed,
    long ReadErrors)
{
    public double RateBytesPerSecond => Elapsed.TotalSeconds <= 0 ? 0 : BytesHashed / Elapsed.TotalSeconds;

    public string ToManifestText()
    {
        string displayName = DevicePathGuard.SafeDisplayFileName(TargetName);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"# SpectraDiskManager Forensic Hash Manifest (Biohazard Corp)\n" +
            $"# Target: {TargetName}\n" +
            $"# Bytes:  {BytesHashed:N0}\n" +
            $"# Time:   {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
            $"# Errors: {ReadErrors}\n" +
            $"SHA256  {Sha256Hex}  *{displayName}\n" +
            $"MD5     {Md5Hex}  *{displayName}\n");
    }
}

/// <summary>Single-pass streaming SHA-256 + MD5 forensic hasher (read-only).</summary>
public static class HashCalculator
{
    private const int BufferSize = 1024 * 1024;

    public static HashResult Compute(
        Stream source,
        string targetName,
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(source));

        if (source.CanSeek)
            source.Position = 0;

        long total = source.CanSeek ? source.Length : 0;
        long done = 0;
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        var buffer = new byte[BufferSize];

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = source.Read(buffer, 0, buffer.Length);
            if (n <= 0)
                break;

            sha256.AppendData(buffer, 0, n);
            md5.AppendData(buffer, 0, n);
            done += n;

            if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(150))
            {
                progress?.Report(new HashProgress(done, total));
                lastReport = sw.Elapsed;
            }
        }

        sw.Stop();
        progress?.Report(new HashProgress(done, total > 0 ? total : done));

        long errors = source is BlockDeviceStream bds ? bds.ReadErrorCount : 0;
        string shaHex = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
        string md5Hex = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        return new HashResult(targetName, done, shaHex, md5Hex, sw.Elapsed, errors);
    }
}
