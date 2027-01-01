using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.IO;
using SpectraDiskManager.Platform.Windows;
using SpectraDiskManager.Repair.Safety;

namespace SpectraDiskManager.Repair.IO;

/// <summary>
/// Strictly isolated Phase 3 Windows raw physical-disk writer.
/// Enforces OS system-disk hard blocks, locks/dismounts mounted volumes on the target disk before
/// writing, uses 4 KiB-aligned unbuffered write-through I/O, and notifies Windows to refresh
/// partition geometry via IOCTL_DISK_UPDATE_PROPERTIES upon completion.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsWritableDisk : IWritableBlockDevice
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FileFlagWriteThrough = 0x80000000;

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlDismountVolume = 0x00090020;
    private const uint FsctlUnlockVolume = 0x0009001C;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    private const int BounceSize = 1024 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly List<SafeFileHandle> _lockedVolumes;
    private readonly object _gate = new();
    private byte* _bounce;

    private WindowsWritableDisk(SafeFileHandle handle, List<SafeFileHandle> lockedVolumes, string name, long length, int sectorSize)
    {
        _handle = handle;
        _lockedVolumes = lockedVolumes;
        Name = name;
        Length = length;
        SectorSize = sectorSize;
        _bounce = (byte*)NativeMemory.AlignedAlloc(BounceSize, 4096);
    }

    public string Name { get; }

    public long Length { get; }

    public int SectorSize { get; }

    public static WindowsWritableDisk Open(PhysicalDriveInfo drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        var locator = new WindowsVolumeLocator();
        RepairSafetyGuard.EnsureNotSystemDisk(drive, locator);

        if (drive.IsImageFile || drive.Index < 0)
            throw new ArgumentException("Use FileWritableBlockDevice for image files.", nameof(drive));

        string path = DevicePathGuard.PhysicalDrivePath(drive.Index);
        var lockedVolumes = LockAndDismountVolumes(drive.Index, locator);

        var handle = CreateFileW(
            path,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagNoBuffering | FileFlagWriteThrough,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            ReleaseVolumes(lockedVolumes);
            throw new IOException($"Cannot open {path} for writing: {new Win32Exception(err).Message} [code {err}]. Close any Explorer windows or handles on this drive and run as Administrator.");
        }

        try
        {
            Span<byte> lenBuf = stackalloc byte[8];
            long length = Ioctl(handle, IoctlDiskGetLengthInfo, lenBuf) >= 8
                ? BinaryPrimitives.ReadInt64LittleEndian(lenBuf)
                : drive.SizeBytes;

            int sector = drive.LogicalSectorSize;
            Span<byte> geom = stackalloc byte[256];
            if (Ioctl(handle, IoctlDiskGetDriveGeometryEx, geom) >= 32)
            {
                int bps = BinaryPrimitives.ReadInt32LittleEndian(geom[20..]);
                if (bps is 512 or 1024 or 2048 or 4096)
                    sector = bps;
                if (length <= 0)
                    length = BinaryPrimitives.ReadInt64LittleEndian(geom[24..]);
            }

            if (length <= 0)
                throw new IOException($"{path} reports zero capacity / no media.");

            return new WindowsWritableDisk(handle, lockedVolumes, path, length, sector);
        }
        catch
        {
            handle.Dispose();
            ReleaseVolumes(lockedVolumes);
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
                long pos = offset + done;
                int chunk = Math.Min(BounceSize, buffer.Length - done);
                var ov = new NativeOverlapped
                {
                    OffsetLow = unchecked((int)(pos & 0xFFFFFFFF)),
                    OffsetHigh = unchecked((int)(pos >> 32)),
                };
                if (!ReadFile(_handle, _bounce, (uint)chunk, out uint read, &ov))
                {
                    int err = Marshal.GetLastWin32Error();
                    return BlockReadResult.Fail(err, new Win32Exception(err).Message, done);
                }

                if (read == 0)
                    return BlockReadResult.Fail(38, "Unexpected end of device.", done);

                new ReadOnlySpan<byte>(_bounce, (int)read).CopyTo(buffer[done..]);
                done += (int)read;
            }

            return BlockReadResult.Ok(buffer.Length);
        }
    }

    public BlockWriteResult Write(long offset, ReadOnlySpan<byte> data)
    {
        BlockDeviceGuard.ValidateRead(this, offset, data.Length);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_bounce == null, this);
            int done = 0;
            while (done < data.Length)
            {
                long pos = offset + done;
                int chunk = Math.Min(BounceSize, data.Length - done);
                data.Slice(done, chunk).CopyTo(new Span<byte>(_bounce, chunk));

                var ov = new NativeOverlapped
                {
                    OffsetLow = unchecked((int)(pos & 0xFFFFFFFF)),
                    OffsetHigh = unchecked((int)(pos >> 32)),
                };
                if (!WriteFile(_handle, _bounce, (uint)chunk, out uint written, &ov))
                {
                    int err = Marshal.GetLastWin32Error();
                    return BlockWriteResult.Fail(err, new Win32Exception(err).Message, done);
                }

                done += (int)written;
            }

            return BlockWriteResult.Ok(done);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_handle.IsClosed && !_handle.IsInvalid)
            {
                _ = FlushFileBuffers(_handle);
                _ = Ioctl(_handle, IoctlDiskUpdateProperties, default);
            }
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

            if (!_handle.IsClosed && !_handle.IsInvalid)
                _ = Ioctl(_handle, IoctlDiskUpdateProperties, default);

            _handle.Dispose();
            ReleaseVolumes(_lockedVolumes);
        }
    }

    private static List<SafeFileHandle> LockAndDismountVolumes(int diskIndex, WindowsVolumeLocator locator)
    {
        var locked = new List<SafeFileHandle>();
        var map = locator.MapDriveLettersToDisks();
        foreach (var (letter, disks) in map)
        {
            if (!disks.Contains(diskIndex))
                continue;

            var vh = CreateFileW(@"\\.\" + letter, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (vh.IsInvalid)
            {
                vh.Dispose();
                continue;
            }

            _ = Ioctl(vh, FsctlLockVolume, default);
            _ = Ioctl(vh, FsctlDismountVolume, default);
            locked.Add(vh);
        }

        return locked;
    }

    private static void ReleaseVolumes(List<SafeFileHandle> handles)
    {
        foreach (var h in handles)
        {
            if (!h.IsClosed && !h.IsInvalid)
                _ = Ioctl(h, FsctlUnlockVolume, default);
            h.Dispose();
        }

        handles.Clear();
    }

    private static int Ioctl(SafeFileHandle handle, uint code, Span<byte> output)
    {
        fixed (byte* outPtr = output)
        {
            bool ok = DeviceIoControl(handle, code, null, 0, outPtr, (uint)output.Length, out uint ret, IntPtr.Zero);
            return ok ? (int)ret : -Marshal.GetLastWin32Error();
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        void* inBuffer,
        uint inBufferSize,
        void* outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle file, byte* buffer, uint count, out uint read, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle file, byte* buffer, uint count, out uint written, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);
}
