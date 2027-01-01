using Microsoft.Win32.SafeHandles;

namespace SpectraDiskManager.Core.IO;

/// <summary>
/// Read-only block device backed by a disk image file (.img / .dd / .raw).
/// The file is opened with <see cref="FileAccess.Read"/> only.
/// </summary>
public sealed class FileBlockDevice : IBlockDevice
{
    private readonly SafeFileHandle _handle;

    public FileBlockDevice(string filePath, int sectorSize = 512)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        BlockDeviceGuard.ValidateSectorSize(sectorSize);
        if (DevicePathGuard.LooksLikeDevicePath(filePath))
            throw new ArgumentException("Device paths must be opened through the platform raw-disk provider.", nameof(filePath));

        FilePath = Path.GetFullPath(filePath);
        _handle = File.OpenHandle(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_handle);
        SectorSize = sectorSize;
        Name = Path.GetFileName(FilePath);
    }

    public string FilePath { get; }

    public string Name { get; }

    public long Length { get; }

    public int SectorSize { get; }

    public BlockReadResult Read(long offset, Span<byte> buffer)
    {
        BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
        int total = 0;
        try
        {
            while (total < buffer.Length)
            {
                long position = offset + total;
                if (position >= Length)
                    break;
                int n = RandomAccess.Read(_handle, buffer[total..], position);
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
        catch (UnauthorizedAccessException ex)
        {
            return BlockReadResult.Fail(5, ex.Message, total);
        }
    }

    public void Dispose() => _handle.Dispose();
}
