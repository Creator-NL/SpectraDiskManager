using System.Diagnostics;
using System.Globalization;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Forensics;

public sealed record ReadSpeedSample(
    int ZoneIndex,
    double PercentPosition,
    long StartLba,
    int BytesRead,
    double BytesPerSecond,
    double LatencyMs,
    bool HadError,
    string? ErrorMessage);

public sealed record ReadSpeedProfile(
    string DeviceName,
    long DeviceSize,
    IReadOnlyList<ReadSpeedSample> Samples,
    TimeSpan TotalElapsed)
{
    public double AverageBytesPerSecond
    {
        get
        {
            var good = Samples.Where(s => !s.HadError && s.BytesPerSecond > 0).ToArray();
            return good.Length == 0 ? 0 : good.Average(s => s.BytesPerSecond);
        }
    }

    public double PeakBytesPerSecond
        => Samples.Where(s => !s.HadError).Select(s => s.BytesPerSecond).DefaultIfEmpty(0).Max();

    public double MinBytesPerSecond
        => Samples.Where(s => !s.HadError && s.BytesPerSecond > 0).Select(s => s.BytesPerSecond).DefaultIfEmpty(0).Min();

    public int ErrorZones => Samples.Count(s => s.HadError);

    public string Diagnosis
    {
        get
        {
            if (Samples.Count == 0)
                return "No samples collected.";
            if (ErrorZones > 0)
                return string.Create(CultureInfo.InvariantCulture, $"{ErrorZones} of {Samples.Count} sampled zone(s) failed to read — media has damaged areas. Use Bad-Sector Imager immediately.");
            double peak = PeakBytesPerSecond;
            double min = MinBytesPerSecond;
            if (peak > 0 && min > 0 && min < peak * 0.25)
                return $"Steep speed drop detected ({ByteSize.FormatRate(peak)} peak down to {ByteSize.FormatRate(min)} min) — possible weak NAND cells, thermal throttling, or degraded HDD tracks.";
            return $"Consistent read performance across all {Samples.Count} zones (avg {ByteSize.FormatRate(AverageBytesPerSecond)}, peak {ByteSize.FormatRate(PeakBytesPerSecond)}).";
        }
    }
}

/// <summary>
/// Strictly read-only sequential read-speed curve profiler across 0%..100% of a drive or image.
/// Helps spot degraded NAND zones or dying HDD tracks before starting a full rescue image.
/// </summary>
public static class ReadSpeedProfiler
{
    public static ReadSpeedProfile Run(
        IBlockDevice device,
        int sampleCount = 32,
        int sampleSizeBytes = 512 * 1024,
        IProgress<ReadSpeedSample>? onSample = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleCount, 2);

        int sector = device.SectorSize;
        long totalSectors = device.Length / sector;
        if (totalSectors <= 0)
            return new ReadSpeedProfile(device.Name, device.Length, [], TimeSpan.Zero);

        int actualSamples = (int)Math.Min(sampleCount, totalSectors);
        int chunkBytes = (int)Math.Max(sector, BlockDeviceGuard.AlignDown(Math.Min(sampleSizeBytes, device.Length / actualSamples), sector));
        chunkBytes = Math.Max(sector, chunkBytes);
        var buffer = new byte[chunkBytes];

        var samples = new List<ReadSpeedSample>(actualSamples);
        var totalSw = Stopwatch.StartNew();

        long maxStartOffset = Math.Max(0, BlockDeviceGuard.AlignDown(device.Length - chunkBytes, sector));
        for (int i = 0; i < actualSamples; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double pct = actualSamples == 1 ? 0 : (double)i / (actualSamples - 1);
            long offset = BlockDeviceGuard.AlignDown((long)(maxStartOffset * pct), sector);
            long len = Math.Min(chunkBytes, BlockDeviceGuard.AlignUp(device.Length, sector) - offset);
            len = BlockDeviceGuard.AlignDown(len, sector);
            if (len <= 0)
                continue;

            long t0 = Stopwatch.GetTimestamp();
            var res = device.Read(offset, buffer.AsSpan(0, (int)len));
            var elapsed = Stopwatch.GetElapsedTime(t0);

            double secs = Math.Max(elapsed.TotalSeconds, 0.00001);
            double rate = res.IsSuccess ? len / secs : 0;
            var sample = new ReadSpeedSample(
                i,
                pct * 100.0,
                offset / sector,
                res.IsSuccess ? (int)len : 0,
                rate,
                elapsed.TotalMilliseconds,
                !res.IsSuccess,
                res.ErrorMessage);
            samples.Add(sample);
            onSample?.Report(sample);
        }

        totalSw.Stop();
        return new ReadSpeedProfile(device.Name, device.Length, samples, totalSw.Elapsed);
    }
}
