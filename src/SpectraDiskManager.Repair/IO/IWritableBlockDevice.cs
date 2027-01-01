using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Repair.IO;

public readonly record struct BlockWriteResult(int BytesWritten, int ErrorCode, string? ErrorMessage)
{
    public bool IsSuccess => ErrorCode == 0;

    public static BlockWriteResult Ok(int bytesWritten) => new(bytesWritten, 0, null);

    public static BlockWriteResult Fail(int errorCode, string message, int bytesWritten = 0)
        => new(bytesWritten, errorCode == 0 ? -1 : errorCode, message);
}

/// <summary>
/// Strictly isolated writable block device interface living ONLY in <c>SpectraDiskManager.Repair</c>.
/// Never referenced by read-only Core or Platform.Windows forensic engines.
/// </summary>
public interface IWritableBlockDevice : IBlockDevice
{
    BlockWriteResult Write(long offset, ReadOnlySpan<byte> data);

    void Flush();
}

/// <summary>In-memory writable block device for deterministic unit testing and dry runs.</summary>
public sealed class MemoryWritableBlockDevice : IWritableBlockDevice
{
    private readonly byte[] _data;

    public MemoryWritableBlockDevice(byte[] data, int sectorSize = 512, string name = "memory-rw")
    {
        ArgumentNullException.ThrowIfNull(data);
        BlockDeviceGuard.ValidateSectorSize(sectorSize);
        _data = data;
        SectorSize = sectorSize;
        Name = name;
    }

    public byte[] Buffer => _data;

    public string Name { get; }

    public long Length => _data.Length;

    public int SectorSize { get; }

    public BlockReadResult Read(long offset, Span<byte> buffer)
    {
        BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
        int avail = (int)Math.Clamp(_data.Length - offset, 0, buffer.Length);
        _data.AsSpan((int)offset, avail).CopyTo(buffer);
        buffer[avail..].Clear();
        return BlockReadResult.Ok(buffer.Length);
    }

    public BlockWriteResult Write(long offset, ReadOnlySpan<byte> data)
    {
        BlockDeviceGuard.ValidateRead(this, offset, data.Length);
        if (offset + data.Length > _data.Length)
            return BlockWriteResult.Fail(112, "Write exceeds memory buffer.");
        data.CopyTo(_data.AsSpan((int)offset, data.Length));
        return BlockWriteResult.Ok(data.Length);
    }

    public void Flush()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>Writable regular image file (.img / .dd). Refuses raw device namespace paths.</summary>
public sealed class FileWritableBlockDevice : IWritableBlockDevice
{
    private readonly FileStream _stream;

    public FileWritableBlockDevice(string filePath, int sectorSize = 512)
    {
        string safe = DevicePathGuard.EnsureSafeOutputPath(filePath);
        BlockDeviceGuard.ValidateSectorSize(sectorSize);
        FilePath = safe;
        Name = Path.GetFileName(safe);
        SectorSize = sectorSize;
        _stream = new FileStream(safe, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.RandomAccess);
    }

    public string FilePath { get; }

    public string Name { get; }

    public long Length => _stream.Length;

    public int SectorSize { get; }

    public BlockReadResult Read(long offset, Span<byte> buffer)
    {
        BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
        int total = 0;
        try
        {
            _stream.Position = offset;
            while (total < buffer.Length)
            {
                int n = _stream.Read(buffer[total..]);
                if (n <= 0)
                    break;
                total += n;
            }

            buffer[total..].Clear();
            return BlockReadResult.Ok(buffer.Length);
        }
        catch (IOException ex)
        {
            return BlockReadResult.Fail(ex.HResult & 0xFFFF, ex.Message, total);
        }
    }

    public BlockWriteResult Write(long offset, ReadOnlySpan<byte> data)
    {
        BlockDeviceGuard.ValidateRead(this, offset, data.Length);
        try
        {
            _stream.Position = offset;
            _stream.Write(data);
            return BlockWriteResult.Ok(data.Length);
        }
        catch (IOException ex)
        {
            return BlockWriteResult.Fail(ex.HResult & 0xFFFF, ex.Message);
        }
    }

    public void Flush() => _stream.Flush(flushToDisk: true);

    public void Dispose() => _stream.Dispose();
}
