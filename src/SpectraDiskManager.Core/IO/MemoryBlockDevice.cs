namespace SpectraDiskManager.Core.IO;

/// <summary>In-memory read-only block device. Used by tests and for analysing small buffers.</summary>
public sealed class MemoryBlockDevice : IBlockDevice
{
    private readonly ReadOnlyMemory<byte> _data;

    public MemoryBlockDevice(ReadOnlyMemory<byte> data, int sectorSize = 512, string name = "memory")
    {
        BlockDeviceGuard.ValidateSectorSize(sectorSize);
        _data = data;
        SectorSize = sectorSize;
        Name = name;
    }

    public string Name { get; }

    public long Length => _data.Length;

    public int SectorSize { get; }

    public BlockReadResult Read(long offset, Span<byte> buffer)
    {
        BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
        int available = (int)Math.Clamp(_data.Length - offset, 0, buffer.Length);
        _data.Span.Slice((int)offset, available).CopyTo(buffer);
        buffer[available..].Clear();
        return BlockReadResult.Ok(buffer.Length);
    }

    public void Dispose()
    {
        // Nothing to release.
    }
}
