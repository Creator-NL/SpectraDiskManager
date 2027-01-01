namespace SpectraDiskManager.Core.IO;

/// <summary>
/// A read-only, seekable <see cref="Stream"/> view over (a byte range of) an <see cref="IBlockDevice"/>.
/// Handles unaligned access by caching sector-aligned chunks. <see cref="CanWrite"/> is always false.
/// </summary>
public sealed class BlockDeviceStream : Stream
{
    public const int DefaultCacheSize = 64 * 1024;

    private readonly IBlockDevice _device;
    private readonly long _start;
    private readonly long _length;
    private readonly bool _leaveOpen;
    private readonly byte[] _cache;
    private long _cacheOffset = -1;
    private int _cacheValid;
    private long _position;
    private bool _disposed;

    public BlockDeviceStream(IBlockDevice device, long start = 0, long length = -1, bool leaveOpen = true, int cacheSize = DefaultCacheSize)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (start < 0 || start > device.Length)
            throw new ArgumentOutOfRangeException(nameof(start));

        _device = device;
        _start = start;
        long max = device.Length - start;
        _length = length < 0 ? max : Math.Min(length, max);
        _leaveOpen = leaveOpen;
        int sector = device.SectorSize;
        long aligned = BlockDeviceGuard.AlignUp(Math.Max(cacheSize, sector), sector);
        _cache = new byte[(int)Math.Min(aligned, 16L * 1024 * 1024)];
    }

    /// <summary>The device this stream reads from.</summary>
    public IBlockDevice Device => _device;

    /// <summary>Absolute device offset of stream position 0.</summary>
    public long StartOffset => _start;

    /// <summary>When true, unreadable sectors are returned as zeros instead of throwing <see cref="IOException"/>.</summary>
    public bool ZeroFillOnError { get; set; }

    /// <summary>Number of unreadable sectors encountered (only meaningful with <see cref="ZeroFillOnError"/>).</summary>
    public long ReadErrorCount { get; private set; }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => !_disposed;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_position >= _length || buffer.IsEmpty)
            return 0;

        int toRead = (int)Math.Min(buffer.Length, _length - _position);
        int done = 0;
        while (done < toRead)
        {
            long absolute = _start + _position;
            long chunkStart = absolute - (absolute % _cache.Length);
            EnsureCache(chunkStart);
            int inChunk = (int)(absolute - chunkStart);
            int n = Math.Min(toRead - done, _cacheValid - inChunk);
            if (n <= 0)
                break;
            _cache.AsSpan(inChunk, n).CopyTo(buffer.Slice(done, n));
            done += n;
            _position += n;
        }

        return done;
    }

    private void EnsureCache(long chunkStart)
    {
        if (_cacheOffset == chunkStart)
            return;

        int sector = _device.SectorSize;
        long deviceAligned = BlockDeviceGuard.AlignUp(_device.Length, sector);
        int len = (int)Math.Min(_cache.Length, deviceAligned - chunkStart);
        var result = _device.Read(chunkStart, _cache.AsSpan(0, len));
        if (!result.IsSuccess)
        {
            // Fall back to sector-granular reads so a single bad sector only costs 512/4096 bytes.
            for (int off = 0; off < len; off += sector)
            {
                var single = _device.Read(chunkStart + off, _cache.AsSpan(off, sector));
                if (single.IsSuccess)
                    continue;

                ReadErrorCount++;
                if (!ZeroFillOnError)
                {
                    _cacheOffset = -1;
                    long bad = chunkStart + off;
                    throw new IOException($"Unreadable sector at byte offset {bad} (LBA {bad / sector}): {single.ErrorMessage}");
                }

                _cache.AsSpan(off, sector).Clear();
            }
        }

        _cacheOffset = chunkStart;
        _cacheValid = (int)Math.Min(len, _device.Length - chunkStart);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        Position = target;
        return _position;
    }

    public override void Flush()
    {
        // Read-only stream: nothing to flush.
    }

    public override void SetLength(long value) => throw new NotSupportedException("BlockDeviceStream is strictly read-only.");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("BlockDeviceStream is strictly read-only.");

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing && !_leaveOpen)
            _device.Dispose();
        _disposed = true;
        base.Dispose(disposing);
    }
}
