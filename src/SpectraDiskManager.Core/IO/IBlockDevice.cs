namespace SpectraDiskManager.Core.IO;

/// <summary>
/// A strictly read-only, random-access block device (physical disk, image file, memory buffer).
/// </summary>
/// <remarks>
/// SAFETY CONTRACT: this interface intentionally exposes <b>no write members whatsoever</b>.
/// Every analysis feature in SpectraDiskManager (sector viewer, imager source, partition and
/// file-system parsers, carver) consumes devices exclusively through this interface, so the
/// type system itself guarantees that source media is never modified. A unit test enforces
/// that no member containing "Write" is ever added here.
/// </remarks>
public interface IBlockDevice : IDisposable
{
    /// <summary>Human readable name (e.g. <c>\\.\PhysicalDrive1</c> or an image file name).</summary>
    string Name { get; }

    /// <summary>Total addressable size in bytes.</summary>
    long Length { get; }

    /// <summary>Logical sector size in bytes (512 or 4096 in practice).</summary>
    int SectorSize { get; }

    /// <summary>
    /// Reads exactly <c>buffer.Length</c> bytes starting at <paramref name="offset"/>.
    /// Both values must be multiples of <see cref="SectorSize"/>. Reading the final partial
    /// sector of a device whose length is not sector aligned zero-fills the remainder.
    /// Media errors are reported through the result and never thrown.
    /// </summary>
    BlockReadResult Read(long offset, Span<byte> buffer);
}

/// <summary>Outcome of a single <see cref="IBlockDevice.Read"/> call.</summary>
public readonly record struct BlockReadResult(int BytesRead, int ErrorCode, string? ErrorMessage)
{
    public bool IsSuccess => ErrorCode == 0;

    public static BlockReadResult Ok(int bytesRead) => new(bytesRead, 0, null);

    public static BlockReadResult Fail(int errorCode, string message, int bytesRead = 0)
        => new(bytesRead, errorCode == 0 ? -1 : errorCode, message);
}

/// <summary>Argument validation shared by all <see cref="IBlockDevice"/> implementations.</summary>
public static class BlockDeviceGuard
{
    public static long AlignUp(long value, int alignment) => (value + alignment - 1) / alignment * alignment;

    public static long AlignDown(long value, int alignment) => value / alignment * alignment;

    public static void ValidateRead(IBlockDevice device, long offset, int length)
    {
        ArgumentNullException.ThrowIfNull(device);
        int sector = device.SectorSize;
        if (offset < 0 || offset % sector != 0)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, $"Offset must be a non-negative multiple of the {sector}-byte sector size.");
        if (length < 0 || length % sector != 0)
            throw new ArgumentOutOfRangeException(nameof(length), length, $"Length must be a multiple of the {sector}-byte sector size.");
        if (offset + length > AlignUp(device.Length, sector))
            throw new ArgumentOutOfRangeException(nameof(length), length, "Read extends beyond the end of the device.");
    }

    public static void ValidateSectorSize(int sectorSize)
    {
        if (sectorSize < 512 || sectorSize > 65536 || (sectorSize & (sectorSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(sectorSize), sectorSize, "Sector size must be a power of two between 512 and 65536.");
    }
}
