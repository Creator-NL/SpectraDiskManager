using System.Globalization;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Carving;

public sealed class CarveOptions
{
    public required IReadOnlyList<FileSignature> Signatures { get; init; }

    /// <summary>Only test headers at multiples of <see cref="Alignment"/> (files on FAT/NTFS/exFAT start at cluster boundaries).</summary>
    public bool SectorAligned { get; init; } = true;

    public int Alignment { get; init; } = 512;

    /// <summary>Do not look for headers inside data that was already carved (avoids thumbnails inside JPEGs, files inside ZIPs).</summary>
    public bool SkipCarvedData { get; init; } = true;

    /// <summary>Absolute device offset of stream position 0, used for reporting and naming.</summary>
    public long BaseOffset { get; init; }

    public int MaxResults { get; init; } = 250_000;
}

public sealed record CarvedFile(int Index, long Offset, long AbsoluteOffset, long Length, string Extension, string TypeName, string Category, bool Estimated)
{
    public string SuggestedFileName(int sectorSize)
        => string.Create(CultureInfo.InvariantCulture, $"f{AbsoluteOffset / Math.Max(1, sectorSize):D10}.{Extension}");
}

public sealed record CarveProgress(long Scanned, long Total, int Found)
{
    public double Percent => Total <= 0 ? 0 : Scanned * 100.0 / Total;
}

/// <summary>
/// Raw file-signature carver (PhotoRec / Scalpel style). Reads the source stream strictly read-only,
/// recognises file headers, parses each format to find its true length and reports carved candidates.
/// </summary>
public static class SignatureCarver
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private const int WindowSize = 4096;

    public static IReadOnlyList<CarvedFile> Scan(Stream source, CarveOptions options, IProgress<CarveProgress>? progress, Action<CarvedFile>? onFound, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        if (!source.CanRead || !source.CanSeek)
            throw new ArgumentException("Source must be a readable, seekable stream.", nameof(source));

        var byFirst = new Dictionary<byte, List<FileSignature>>();
        var anyFirst = new List<FileSignature>();
        foreach (var sig in options.Signatures)
        {
            if (sig.FirstByte is byte b)
            {
                if (!byFirst.TryGetValue(b, out var list))
                    byFirst[b] = list = [];
                list.Add(sig);
            }
            else
            {
                anyFirst.Add(sig);
            }
        }

        var reader = new CarveReader(source);
        var results = new List<CarvedFile>();
        long total = source.Length;
        int step = options.SectorAligned ? Math.Max(1, options.Alignment) : 1;
        var buffer = new byte[ChunkSize + WindowSize];
        long chunkStart = 0;
        long skipUntil = 0;
        var lastReport = DateTime.UtcNow;

        while (chunkStart < total && results.Count < options.MaxResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = source.ReadAtMost(chunkStart, buffer);
            if (n <= 0)
                break;
            int scanLimit = Math.Min(ChunkSize, n);
            long nextChunk = chunkStart + ChunkSize;

            int p = (int)Math.Max(0, skipUntil - chunkStart);
            if (step > 1 && p % step != 0)
                p += step - (p % step);

            for (; p < scanLimit; p += step)
            {
                var candidates = byFirst.TryGetValue(buffer[p], out var list) ? list : null;
                if (candidates is null && anyFirst.Count == 0)
                    continue;

                var window = buffer.AsSpan(p, Math.Min(WindowSize, n - p));
                long absolute = chunkStart + p;
                CarvedFile? hit = TryMatch(candidates, window, reader, absolute, options, results.Count)
                                  ?? TryMatch(anyFirst, window, reader, absolute, options, results.Count);
                if (hit is null)
                    continue;

                results.Add(hit);
                onFound?.Invoke(hit);
                if (results.Count >= options.MaxResults)
                    break;

                if (options.SkipCarvedData)
                {
                    skipUntil = absolute + hit.Length;
                    long next = skipUntil - chunkStart;
                    if (next >= scanLimit)
                    {
                        nextChunk = Math.Max(nextChunk, BlockDeviceGuard.AlignDown(skipUntil, step));
                        break;
                    }

                    p = (int)BlockDeviceGuard.AlignUp(next, step) - step;
                }
            }

            chunkStart = nextChunk;
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(200))
            {
                progress?.Report(new CarveProgress(Math.Min(chunkStart, total), total, results.Count));
                lastReport = DateTime.UtcNow;
            }
        }

        progress?.Report(new CarveProgress(total, total, results.Count));
        return results;
    }

    private static CarvedFile? TryMatch(List<FileSignature>? signatures, ReadOnlySpan<byte> window, CarveReader reader, long absolute, CarveOptions options, int index)
    {
        if (signatures is null)
            return null;
        foreach (var sig in signatures)
        {
            if (window.Length < sig.HeaderLength && absolute + sig.HeaderLength <= reader.Length)
                continue;
            if (!sig.IsMatch(window))
                continue;

            CarveSize? size;
            try
            {
                size = sig.DetermineSize(reader, absolute);
            }
            catch (IOException)
            {
                size = null;
            }

            if (size is not { } s || s.Length < sig.MinSize || s.Length > sig.MaxSize || absolute + s.Length > reader.Length)
                continue;

            return new CarvedFile(index + 1, absolute, options.BaseOffset + absolute, s.Length, s.Extension ?? sig.Extension, sig.Name, sig.Category, s.Estimated);
        }

        return null;
    }

    /// <summary>Copies a carved file from the read-only source to <paramref name="destination"/>.</summary>
    public static long Extract(Stream source, CarvedFile file, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(destination);
        var buffer = new byte[1024 * 1024];
        long remaining = file.Length;
        long pos = file.Offset;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, remaining);
            int got = source.ReadAtMost(pos, buffer.AsSpan(0, want));
            if (got < want)
                Array.Clear(buffer, got, want - got);
            destination.Write(buffer, 0, want);
            remaining -= want;
            pos += want;
        }

        return file.Length;
    }
}
