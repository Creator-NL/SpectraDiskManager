using System.Buffers.Binary;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Diagnostics;
using SpectraDiskManager.Platform.Windows.Interop;

namespace SpectraDiskManager.Platform.Windows;

/// <summary>
/// Strictly read-only Windows USB, PnP, and SCSI/storage diagnostics reader.
/// Uses query-only handles (0 access), FILE_ANY_ACCESS IOCTLs, CfgMgr32 PnP parent traversal,
/// and read-only WMI queries. Never requests GENERIC_WRITE.
/// </summary>
public sealed class WindowsUsbDiagnostics : IUsbDiagnosticsReader
{
    private const int ErrorWriteProtect = 19;

    public UsbDeviceDiagnostics ReadForDrive(PhysicalDriveInfo drive)
    {
        ArgumentNullException.ThrowIfNull(drive);

        if (drive.IsImageFile)
        {
            return new UsbDeviceDiagnostics
            {
                DevicePath = drive.DevicePath,
                FriendlyName = drive.DisplayName,
                ControllerHint = "Offline raw disk image (.img/.dd) — hardware diagnostics apply to physical drives.",
                HasMedia = drive.HasMedia,
                ConfigManagerErrorText = "Virtual image file",
            };
        }

        string pnpId = ResolveDiskPnpId(drive.Index) ?? string.Empty;
        string? usbParent = FindUsbParentPnpId(pnpId);
        UsbVendorCatalog.TryParseVidPid(usbParent ?? pnpId, out string vid, out string pid);

        var (errorCode, service, caption) = QueryPnpEntityInfo(pnpId, usbParent);
        ProbeDeviceReadOnly(drive.DevicePath, drive.IsUsb, out int turError, out bool? isWp, out string? vpd, out string? adapterInfo);

        var sense = turError != 0
            ? ScsiSenseDecoder.DiagnoseWin32Error(turError, drive.IsUsb)
            : isWp == true
                ? ScsiSenseDecoder.Decode(0x07, 0x27, 0x00)
                : ScsiSenseDecoder.Decode(0x00, 0x00, 0x00);

        return new UsbDeviceDiagnostics
        {
            PhysicalDriveIndex = drive.Index,
            DevicePath = drive.DevicePath,
            FriendlyName = string.IsNullOrWhiteSpace(caption) ? drive.DisplayName : caption,
            PnpDeviceId = pnpId,
            UsbParentPnpId = usbParent,
            Vid = vid,
            Pid = pid,
            VendorName = UsbVendorCatalog.LookupVendor(vid),
            ControllerHint = UsbVendorCatalog.InferControllerHint(vid, drive.DisplayName + " " + caption, drive.HasMedia && turError == 0, errorCode),
            Service = service,
            VpdIdentifier = vpd,
            AdapterInfo = adapterInfo,
            ConfigManagerErrorCode = errorCode,
            ConfigManagerErrorText = UsbVendorCatalog.DescribeConfigError(errorCode),
            HasMedia = drive.HasMedia && turError is 0 or ErrorWriteProtect,
            IsWriteProtected = isWp,
            TestUnitReadyErrorCode = turError,
            SenseDiagnosis = sense,
        };
    }

    public IReadOnlyList<UsbDeviceDiagnostics> EnumerateUsbBenchDevices()
    {
        var results = new List<UsbDeviceDiagnostics>();
        var pnpToDisk = MapPnpToDiskIndex();
        var seenPnp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2",
                "SELECT DeviceID, Name, Caption, Service, PNPClass, ConfigManagerErrorCode FROM Win32_PnPEntity " +
                "WHERE DeviceID LIKE 'USBSTOR\\\\%' OR DeviceID LIKE 'USB\\\\VID_%' OR PNPClass = 'DiskDrive'");
            using var items = searcher.Get();
            foreach (ManagementObject obj in items)
            {
                using (obj)
                {
                    string pnpId = obj["DeviceID"] as string ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(pnpId) || !seenPnp.Add(pnpId))
                        continue;

                    string service = obj["Service"] as string ?? string.Empty;
                    string pnpClass = obj["PNPClass"] as string ?? string.Empty;
                    string name = obj["Name"] as string ?? obj["Caption"] as string ?? pnpId;
                    int errorCode = obj["ConfigManagerErrorCode"] is uint u ? (int)u : 0;

                    bool isDisk = string.Equals(pnpClass, "DiskDrive", StringComparison.OrdinalIgnoreCase)
                                  || pnpId.StartsWith(@"USBSTOR\", StringComparison.OrdinalIgnoreCase);
                    bool isUsbStorage = string.Equals(service, "USBSTOR", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(service, "UASPStor", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(service, "WUDFRd", StringComparison.OrdinalIgnoreCase);
                    bool isErroredUsb = pnpId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) && errorCode != 0;

                    // Keep all USB mass storage, all disks, and any errored USB device (Code 10/43/descriptor fail!).
                    if (!isDisk && !isUsbStorage && !isErroredUsb)
                        continue;

                    string? usbParent = pnpId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
                        ? pnpId
                        : FindUsbParentPnpId(pnpId);
                    UsbVendorCatalog.TryParseVidPid(usbParent ?? pnpId, out string vid, out string pid);

                    int? diskIdx = pnpToDisk.TryGetValue(pnpId, out int idx) ? idx : null;
                    string? devPath = diskIdx is int n ? Core.IO.DevicePathGuard.PhysicalDrivePath(n) : null;
                    bool isUsb = usbParent is not null || isUsbStorage || isErroredUsb;

                    int turError = 0;
                    bool? isWp = null;
                    string? vpd = null;
                    string? adapterInfo = null;
                    bool hasMedia = diskIdx is not null && errorCode == 0;

                    if (devPath is not null)
                    {
                        ProbeDeviceReadOnly(devPath, isUsb, out turError, out isWp, out vpd, out adapterInfo);
                        hasMedia = turError is 0 or ErrorWriteProtect;
                    }

                    var sense = errorCode != 0
                        ? new ScsiBenchDiagnosis(
                            0x04, 0x08, 0x00, "PNP / USB ERROR",
                            string.Create(CultureInfo.InvariantCulture, $"Code {errorCode}: {UsbVendorCatalog.DescribeConfigError(errorCode)}"),
                            UsbVendorCatalog.InferControllerHint(vid, name, false, errorCode),
                            BenchSeverity.Critical)
                        : devPath is not null
                            ? (turError != 0
                                ? ScsiSenseDecoder.DiagnoseWin32Error(turError, isUsb)
                                : isWp == true ? ScsiSenseDecoder.Decode(0x07, 0x27, 0x00) : ScsiSenseDecoder.Decode(0x00, 0x00, 0x00))
                            : new ScsiBenchDiagnosis(
                                0x02, 0x3A, 0x00, "NO DISK NODE",
                                "USB controller present, no PhysicalDrive LUN attached",
                                UsbVendorCatalog.InferControllerHint(vid, name, false, errorCode),
                                BenchSeverity.Warning);

                    results.Add(new UsbDeviceDiagnostics
                    {
                        PhysicalDriveIndex = diskIdx,
                        DevicePath = devPath,
                        FriendlyName = name,
                        PnpDeviceId = pnpId,
                        UsbParentPnpId = usbParent,
                        Vid = vid,
                        Pid = pid,
                        VendorName = UsbVendorCatalog.LookupVendor(vid),
                        ControllerHint = UsbVendorCatalog.InferControllerHint(vid, name, hasMedia, errorCode),
                        Service = service,
                        VpdIdentifier = vpd,
                        AdapterInfo = adapterInfo,
                        ConfigManagerErrorCode = errorCode,
                        ConfigManagerErrorText = UsbVendorCatalog.DescribeConfigError(errorCode),
                        HasMedia = hasMedia,
                        IsWriteProtected = isWp,
                        TestUnitReadyErrorCode = turError,
                        SenseDiagnosis = sense,
                    });
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            // Return whatever we collected cleanly.
        }

        // Put errored / USB devices first so bench faults are immediately visible at the top.
        return results
            .OrderByDescending(r => r.ConfigManagerErrorCode != 0)
            .ThenByDescending(r => !string.IsNullOrEmpty(r.Vid))
            .ThenBy(r => r.PhysicalDriveIndex ?? int.MaxValue)
            .ThenBy(r => r.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ProbeDeviceReadOnly(
        string devicePath,
        bool isUsb,
        out int turError,
        out bool? isWriteProtected,
        out string? vpdIdentifier,
        out string? adapterInfo)
    {
        turError = 0;
        isWriteProtected = null;
        vpdIdentifier = null;
        adapterInfo = null;

        using var handle = NativeMethods.OpenDevice(devicePath, NativeMethods.QueryAccess);
        if (handle.IsInvalid)
        {
            turError = Marshal.GetLastWin32Error();
            return;
        }

        // 1. IOCTL_STORAGE_CHECK_VERIFY2 -> issues read-only SCSI TEST UNIT READY via storage class driver.
        int verify = NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageCheckVerify2, default, default);
        if (verify < 0)
        {
            int err = -verify;
            // Fixed NVMe/SATA drives may return ERROR_INVALID_FUNCTION (1) for removable verify; treat as ready.
            if (err is not (1 or 50))
                turError = err;
        }

        // 2. IOCTL_DISK_IS_WRITABLE -> read-only Mode Sense write-protect bit query.
        int wp = NativeMethods.Ioctl(handle, NativeMethods.IoctlDiskIsWritable, default, default);
        if (wp >= 0)
            isWriteProtected = false;
        else if (-wp == ErrorWriteProtect)
            isWriteProtected = true;

        // 3. StorageAdapterProperty -> adapter bus version & max transfer length.
        var adapterBuf = new byte[64];
        int gotAdapter = NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageQueryProperty, NativeMethods.PropertyQuery(NativeMethods.StorageAdapterProperty), adapterBuf);
        if (gotAdapter >= 28)
        {
            uint maxTransfer = BinaryPrimitives.ReadUInt32LittleEndian(adapterBuf.AsSpan(8));
            byte major = adapterBuf[24];
            byte minor = adapterBuf[25];
            bool pio = adapterBuf[20] != 0;
            adapterInfo = string.Create(
                CultureInfo.InvariantCulture,
                $"Bus v{major}.{minor}, MaxTransfer {Core.Formatting.ByteSize.Format(maxTransfer)}, {(pio ? "PIO" : "DMA")}");
        }

        // 4. StorageDeviceIdProperty (SCSI VPD Page 0x83).
        vpdIdentifier = TryReadVpd83(handle);
        _ = isUsb;
    }

    private static string? TryReadVpd83(SafeFileHandle handle)
    {
        var buf = new byte[1024];
        int got = NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageQueryProperty, NativeMethods.PropertyQuery(NativeMethods.StorageDeviceIdProperty), buf);
        if (got < 16)
            return null;

        // STORAGE_DEVICE_ID_DESCRIPTOR: Version(4), Size(4), NumberOfIdentifiers(4), Identifiers[]
        int count = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(8));
        int off = 12;
        var ids = new List<string>();
        for (int i = 0; i < count && off + 20 <= got; i++)
        {
            // STORAGE_IDENTIFIER: CodeSet(4), Type(4), IdentifierSize(2), NextOffset(2), Association(4), Identifier[]
            int codeSet = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off));
            int idType = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 4));
            int idSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 8));
            int nextOff = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 10));
            if (idSize <= 0 || off + 16 + idSize > got)
                break;

            var payload = buf.AsSpan(off + 16, idSize);
            string typeLabel = idType switch
            {
                1 => "Vendor",
                2 => "EUI-64",
                3 => "NAA",
                8 => "SCSI-Name",
                _ => $"T{idType}",
            };

            string value = codeSet is 2 or 3
                ? Encoding.ASCII.GetString(payload).Trim('\0', ' ')
                : Convert.ToHexString(payload);
            if (!string.IsNullOrWhiteSpace(value))
                ids.Add($"{typeLabel}:{value}");

            if (nextOff <= 0)
                break;
            off += nextOff;
        }

        return ids.Count == 0 ? null : string.Join(" | ", ids.Take(2));
    }

    private static string? FindUsbParentPnpId(string pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
            return null;
        if (UsbVendorCatalog.TryParseVidPid(pnpDeviceId, out _, out _))
            return pnpDeviceId;

        try
        {
            if (NativeMethods.CM_Locate_DevNodeW(out uint devInst, pnpDeviceId, 0) != 0)
                return null;

            var idBuf = new char[512];
            for (int hop = 0; hop < 6; hop++)
            {
                if (NativeMethods.CM_Get_Parent(out uint parent, devInst, 0) != 0 || parent == 0)
                    break;
                devInst = parent;

                if (NativeMethods.CM_Get_Device_IDW(devInst, idBuf, idBuf.Length, 0) != 0)
                    break;

                int nul = Array.IndexOf(idBuf, '\0');
                string candidate = nul >= 0 ? new string(idBuf, 0, nul) : new string(idBuf);
                if (UsbVendorCatalog.TryParseVidPid(candidate, out _, out _))
                    return candidate;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Ignore on non-standard environments.
        }

        return null;
    }

    private static string? ResolveDiskPnpId(int driveIndex)
    {
        try
        {
            string target = string.Create(CultureInfo.InvariantCulture, $@"\\.\PHYSICALDRIVE{driveIndex}");
            using var searcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT DeviceID, PNPDeviceID FROM Win32_DiskDrive");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    if (string.Equals(obj["DeviceID"] as string, target, StringComparison.OrdinalIgnoreCase))
                        return obj["PNPDeviceID"] as string;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
        }

        return null;
    }

    private static Dictionary<string, int> MapPnpToDiskIndex()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Index, PNPDeviceID FROM Win32_DiskDrive");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    if (obj["PNPDeviceID"] is string pnp && obj["Index"] is uint idx)
                        map[pnp] = (int)idx;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
        }

        return map;
    }

    private static (int ErrorCode, string Service, string Caption) QueryPnpEntityInfo(string pnpId, string? usbParent)
    {
        if (string.IsNullOrWhiteSpace(pnpId))
            return (0, string.Empty, string.Empty);

        try
        {
            string escaped = pnpId.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("'", @"\'", StringComparison.Ordinal);
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2",
                $"SELECT ConfigManagerErrorCode, Service, Caption FROM Win32_PnPEntity WHERE DeviceID = '{escaped}'");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    int err = obj["ConfigManagerErrorCode"] is uint u ? (int)u : 0;
                    string svc = obj["Service"] as string ?? string.Empty;
                    string cap = obj["Caption"] as string ?? string.Empty;
                    return (err, svc, cap);
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
        }

        _ = usbParent;
        return (0, string.Empty, string.Empty);
    }
}
