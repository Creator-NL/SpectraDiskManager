using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Platform.Windows.Interop;

namespace SpectraDiskManager.Platform.Windows;

/// <summary>
/// Strictly read-only raw access to <c>\\.\PhysicalDriveN</c>. Opened with GENERIC_READ and
/// FILE_FLAG_NO_BUFFERING so every read goes to the media (the OS cache cannot mask bad sectors).
/// </summary>
public sealed unsafe class WindowsRawDisk : IBlockDevice
{
    private const int BounceSize = 1024 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly object _gate = new();
    private byte* _bounce;

    private WindowsRawDisk(SafeFileHandle handle, string name, long length, int sectorSize)
    {
        _handle = handle;
        Name = name;
        Length = length;
        SectorSize = sectorSize;
        _bounce = (byte*)NativeMemory.AlignedAlloc(BounceSize, 4096);
    }

    public string Name { get; }

    public long Length { get; }

    public int SectorSize { get; }

    public static WindowsRawDisk Open(int driveIndex)
    {
        string path = DevicePathGuard.PhysicalDrivePath(driveIndex);
        var handle = NativeMethods.OpenDevice(path, NativeMethods.GenericRead, noBuffering: true);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            string hint = error == NativeMethods.ErrorAccessDenied ? " Run SpectraDiskManager as Administrator." : string.Empty;
            throw new IOException($"Cannot open {path} for reading: {NativeMethods.Win32Message(error)}.{hint}");
        }

        try
        {
            Span<byte> lengthInfo = stackalloc byte[8];
            int got = NativeMethods.Ioctl(handle, NativeMethods.IoctlDiskGetLengthInfo, default, lengthInfo);
            long length = got >= 8 ? BinaryPrimitives.ReadInt64LittleEndian(lengthInfo) : 0;

            int sector = 512;
            Span<byte> geometry = stackalloc byte[256];
            got = NativeMethods.Ioctl(handle, NativeMethods.IoctlDiskGetDriveGeometryEx, default, geometry);
            if (got >= 32)
            {
                int bps = BinaryPrimitives.ReadInt32LittleEndian(geometry[20..]);
                if (bps is 512 or 1024 or 2048 or 4096)
                    sector = bps;
                if (length <= 0)
                    length = BinaryPrimitives.ReadInt64LittleEndian(geometry[24..]);
            }

            if (length <= 0)
                throw new IOException($"{path} reports no media / zero length.");

            return new WindowsRawDisk(handle, path, length, sector);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public BlockReadResult Read(long offset, Span<byte> buffer)
    {
        BlockDeviceGuard.ValidateRead(this, offset, buffer.Length);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_bounce == null, this);
            int done = 0;
            while (done < buffer.Length)
            {
                long position = offset + done;
                int chunk = Math.Min(BounceSize, buffer.Length - done);
                long available = BlockDeviceGuard.AlignUp(Length, SectorSize) - position;
                if (available <= 0)
                {
                    buffer[done..].Clear();
                    break;
                }

                chunk = (int)Math.Min(chunk, available);
                var overlapped = new NativeOverlapped
                {
                    OffsetLow = unchecked((int)(position & 0xFFFFFFFF)),
                    OffsetHigh = unchecked((int)(position >> 32)),
                };

                bool ok = NativeMethods.ReadFile(_handle, _bounce, (uint)chunk, out uint read, &overlapped);
                if (!ok)
                {
                    int error = Marshal.GetLastWin32Error();
                    return BlockReadResult.Fail(error, NativeMethods.Win32Message(error), done);
                }

                if (read == 0)
                    return BlockReadResult.Fail(38, "Unexpected end of device.", done);

                new ReadOnlySpan<byte>(_bounce, (int)read).CopyTo(buffer[done..]);
                done += (int)read;
            }

            return BlockReadResult.Ok(buffer.Length);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_bounce != null)
            {
                NativeMemory.AlignedFree(_bounce);
                _bounce = null;
            }

            _handle.Dispose();
        }
    }
}

public sealed class WindowsRawDiskProvider : Core.Devices.IRawDiskProvider
{
    public IBlockDevice OpenPhysicalDrive(int index) => WindowsRawDisk.Open(index);
}
