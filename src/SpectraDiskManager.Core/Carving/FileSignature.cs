using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.Carving;

/// <summary>Result of size determination. <see cref="Extension"/> overrides the signature default when set.</summary>
public readonly record struct CarveSize(long Length, bool Estimated, string? Extension = null);

/// <summary>Random-access helper over the (read-only) source stream used by signatures to parse structures.</summary>
public sealed class CarveReader(Stream source)
{
    private readonly Stream _source = source ?? throw new ArgumentNullException(nameof(source));
    private readonly byte[] _scan = new byte[64 * 1024];

    public long Length => _source.Length;

    public int Read(long offset, Span<byte> destination) => offset < 0 ? 0 : _source.ReadAtMost(offset, destination);

    public bool TryReadExact(long offset, Span<byte> destination) => Read(offset, destination) == destination.Length;

    public int ReadByte(long offset)
    {
        Span<byte> one = stackalloc byte[1];
        return Read(offset, one) == 1 ? one[0] : -1;
    }

    /// <summary>Absolute position of the first occurrence of <paramref name="pattern"/> in [from, limit), or -1.</summary>
    public long IndexOf(ReadOnlySpan<byte> pattern, long from, long limit)
    {
        limit = Math.Min(limit, Length);
        long pos = Math.Max(0, from);
        while (pos + pattern.Length <= limit)
        {
            int want = (int)Math.Min(_scan.Length, limit - pos);
            int n = Read(pos, _scan.AsSpan(0, want));
            if (n < pattern.Length)
                return -1;
            int idx = _scan.AsSpan(0, n).IndexOf(pattern);
            if (idx >= 0)
                return pos + idx;
            pos += n - (pattern.Length - 1);
        }

        return -1;
    }
}

/// <summary>A file type the carver can recognise by its header and whose length it can determine.</summary>
public abstract class FileSignature
{
    /// <summary>Unique short id, e.g. "jpg".</summary>
    public abstract string Id { get; }

    public abstract string Name { get; }

    public abstract string Extension { get; }

    public abstract string Category { get; }

    /// <summary>First byte of every match, or null if the header does not start at offset 0 (e.g. MP4 'ftyp').</summary>
    public abstract byte? FirstByte { get; }

    /// <summary>Bytes needed in the header window for <see cref="IsMatch"/>.</summary>
    public virtual int HeaderLength => 16;

    public virtual long MinSize => 32;

    public long MaxSize { get; set; } = 512L * 1024 * 1024;

    /// <summary>Cheap header test on a window starting at the candidate file start.</summary>
    public abstract bool IsMatch(ReadOnlySpan<byte> window);

    /// <summary>Parses the file structure to find its length. Return null to reject a false positive.</summary>
    public abstract CarveSize? DetermineSize(CarveReader reader, long start);

    public override string ToString() => Name;
}
