using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpectraDiskManager.Platform.Windows.Interop;

/// <summary>
/// Win32 surface used by SpectraDiskManager.
/// </summary>
/// <remarks>
/// READ-ONLY GUARANTEE: this class deliberately does not import WriteFile, WriteFileEx, SetFilePointer-style
/// write helpers, or any IOCTL that changes device state (no FSCTL_LOCK_VOLUME, no IOCTL_DISK_SET_*,
/// no SMART_SEND_DRIVE_COMMAND, no IOCTL_ATA_PASS_THROUGH). Handles are opened with
/// <see cref="GenericRead"/> or with zero access (query-only). Unit tests assert both facts by reflection.
/// </remarks>
internal static class NativeMethods
{
    /// <summary>The only data access right ever requested for raw devices.</summary>
    public const uint GenericRead = 0x80000000;

    /// <summary>Query-only access: device attributes / IOCTLs declared FILE_ANY_ACCESS, no data access.</summary>
    public const uint QueryAccess = 0;

    public const uint FileShareRead = 0x00000001;
    public const uint FileShareWrite = 0x00000002;
    public const uint OpenExisting = 3;
    public const uint FileFlagNoBuffering = 0x20000000;

    public const int ErrorFileNotFound = 2;
    public const int ErrorAccessDenied = 5;
    public const int ErrorNotReady = 21;
    public const int ErrorInsufficientBuffer = 122;
    public const int ErrorMoreData = 234;

    // IOCTLs (all read / query only).
    public const uint IoctlStorageQueryProperty = 0x002D1400;       // FILE_ANY_ACCESS
    public const uint IoctlStorageGetDeviceNumber = 0x002D1080;     // FILE_ANY_ACCESS
    public const uint IoctlStoragePredictFailure = 0x002D1100;      // FILE_ANY_ACCESS
    public const uint IoctlStorageCheckVerify2 = 0x002D0800;        // FILE_ANY_ACCESS
    public const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;     // FILE_ANY_ACCESS
    public const uint IoctlDiskGetLengthInfo = 0x0007405C;          // FILE_READ_ACCESS
    public const uint IoctlDiskIsWritable = 0x00070024;             // FILE_ANY_ACCESS (read-only WP bit check)
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000; // FILE_ANY_ACCESS

    // STORAGE_PROPERTY_ID
    public const int StorageDeviceProperty = 0;
    public const int StorageAdapterProperty = 1;
    public const int StorageDeviceIdProperty = 2;
    public const int StorageAccessAlignmentProperty = 6;
    public const int StorageDeviceSeekPenaltyProperty = 7;
    public const int StorageDeviceProtocolSpecificProperty = 50;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool DeviceIoControl(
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
    public static extern unsafe bool ReadFile(
        SafeFileHandle file,
        byte* buffer,
        uint numberOfBytesToRead,
        out uint numberOfBytesRead,
        NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetLogicalDrives();

    // Read-only PnP device tree inspection (used to resolve USB VID/PID parents of USBSTOR/UAS disks).
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    public static extern int CM_Get_Parent(out uint parentDevInst, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_IDW(uint devInst, [Out] char[] buffer, int bufferLen, uint flags);

    public static string Win32Message(int error) => new Win32Exception(error).Message;

    /// <summary>Opens a device for query-only (0) or read-only (<see cref="GenericRead"/>) access.</summary>
    public static SafeFileHandle OpenDevice(string path, uint access, bool noBuffering = false)
    {
        if (access is not (QueryAccess or GenericRead))
            throw new ArgumentOutOfRangeException(nameof(access), "Only query or read access is permitted.");
        return CreateFile(path, access, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, noBuffering ? FileFlagNoBuffering : 0, IntPtr.Zero);
    }

    /// <summary>DeviceIoControl wrapper using managed buffers. Returns bytes returned, or -win32Error on failure.</summary>
    public static unsafe int Ioctl(SafeFileHandle handle, uint code, ReadOnlySpan<byte> input, Span<byte> output)
    {
        fixed (byte* inPtr = input)
        fixed (byte* outPtr = output)
        {
            bool ok = DeviceIoControl(handle, code, inPtr, (uint)input.Length, outPtr, (uint)output.Length, out uint returned, IntPtr.Zero);
            return ok ? (int)returned : -Marshal.GetLastWin32Error();
        }
    }

    public static byte[] PropertyQuery(int propertyId)
    {
        var query = new byte[12];
        BitConverter.TryWriteBytes(query.AsSpan(0), propertyId);
        BitConverter.TryWriteBytes(query.AsSpan(4), 0); // PropertyStandardQuery
        return query;
    }
}
