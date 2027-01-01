using System.Buffers.Binary;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Smart;
using SpectraDiskManager.Platform.Windows.Interop;

namespace SpectraDiskManager.Platform.Windows;

/// <summary>
/// Strictly read-only S.M.A.R.T. &amp; NVMe Health reader for Windows.
/// Order of probes (all read-only):
/// 1. NVMe Log Page 02h via IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceProtocolSpecificProperty).
/// 2. ATA S.M.A.R.T. via IOCTL_STORAGE_PREDICT_FAILURE (+ WMI threshold enrichment when available).
/// 3. WMI root\wmi MSStorageDriver_FailurePredictData / Thresholds / Status matched by PNPDeviceID.
/// </summary>
public sealed class WindowsSmartReader : ISmartReader
{
    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const uint NvmeLogPageHealthInfo = 2;
    private const int ProtocolSpecificDataSize = 40;
    private const int NvmeHealthLogSize = 512;

    public SmartReport ReadSmart(PhysicalDriveInfo drive)
    {
        ArgumentNullException.ThrowIfNull(drive);

        if (drive.IsImageFile)
            return SmartReport.NotAvailable("S.M.A.R.T. telemetry is not applicable to disk image files.");
        if (!drive.HasMedia)
            return SmartReport.NotAvailable("No media is present in this device.");

        bool accessDenied = false;

        // 1. NVMe drives (also try on SCSI/RAID controllers that wrap NVMe via StorNVMe).
        if (drive.BusType is StorageBusType.Nvme or StorageBusType.Raid or StorageBusType.Scsi)
        {
            var nvme = TryReadNvmeHealth(drive.DevicePath, out bool denied);
            accessDenied |= denied;
            if (nvme is not null)
            {
                return new SmartReport
                {
                    Source = "NVMe Health Log (02h)",
                    IsAvailable = true,
                    PredictFailure = nvme.CriticalWarning != 0,
                    Nvme = nvme,
                    Health = SmartHealthEvaluator.EvaluateNvme(nvme),
                };
            }
        }

        // Resolve WMI thresholds / fallback data matched strictly by PNPDeviceID.
        var wmi = TryReadWmiSmart(drive.Index);

        // 2. IOCTL_STORAGE_PREDICT_FAILURE (standard Windows storage class driver S.M.A.R.T. query).
        if (TryReadPredictFailure(drive.DevicePath, out bool predictFailure, out byte[]? ioctlData, out bool ioctlDenied))
        {
            var attrs = ioctlData is not null
                ? SmartParser.ParseAttributes(ioctlData, wmi.Thresholds ?? default)
                : [];

            if (SmartParser.LooksValid(attrs))
            {
                return new SmartReport
                {
                    Source = wmi.Thresholds is not null
                        ? "IOCTL_STORAGE_PREDICT_FAILURE + WMI thresholds"
                        : "IOCTL_STORAGE_PREDICT_FAILURE",
                    IsAvailable = true,
                    PredictFailure = predictFailure || wmi.PredictFailure == true,
                    Attributes = attrs,
                    Health = SmartHealthEvaluator.EvaluateAta(attrs, predictFailure || wmi.PredictFailure == true),
                    Note = wmi.Thresholds is null
                        ? "Thresholds were not reported by WMI; failure evaluation uses critical raw counters and firmware predict-failure status."
                        : null,
                };
            }

            // If WMI had valid attributes, prefer those while keeping the IOCTL predict flag.
            if (wmi.Attributes.Count > 0)
            {
                bool pf = predictFailure || wmi.PredictFailure == true;
                return new SmartReport
                {
                    Source = "WMI MSStorageDriver_FailurePredictData",
                    IsAvailable = true,
                    PredictFailure = pf,
                    Attributes = wmi.Attributes,
                    Health = SmartHealthEvaluator.EvaluateAta(wmi.Attributes, pf),
                };
            }

            // Drive responded with predict status only (common on NVMe-over-USB or simplified controllers).
            return new SmartReport
            {
                Source = "IOCTL_STORAGE_PREDICT_FAILURE (status only)",
                IsAvailable = true,
                PredictFailure = predictFailure,
                Health = SmartHealthEvaluator.EvaluateAta([], predictFailure),
                Note = "The drive reported overall failure-prediction status only; per-attribute S.M.A.R.T. table was not exposed by the controller.",
            };
        }

        accessDenied |= ioctlDenied;

        // 3. Pure WMI fallback.
        if (wmi.Attributes.Count > 0 || wmi.PredictFailure is not null)
        {
            return new SmartReport
            {
                Source = "WMI MSStorageDriver",
                IsAvailable = true,
                PredictFailure = wmi.PredictFailure,
                Attributes = wmi.Attributes,
                Health = SmartHealthEvaluator.EvaluateAta(wmi.Attributes, wmi.PredictFailure),
            };
        }

        // 4. Explain cleanly why S.M.A.R.T. could not be read.
        if (accessDenied)
            return SmartReport.NotAvailable("Access denied querying S.M.A.R.T. Run SpectraDiskManager as Administrator.");
        if (drive.BusType is StorageBusType.Virtual or StorageBusType.FileBackedVirtual or StorageBusType.Spaces)
            return SmartReport.NotAvailable($"Virtual / software storage ({drive.BusLabel}) does not expose physical S.M.A.R.T. attributes.");
        if (drive.BusType is StorageBusType.Usb or StorageBusType.Sd or StorageBusType.Mmc)
            return SmartReport.NotAvailable($"S.M.A.R.T. is not exposed by this {drive.BusLabel} device or USB bridge (many flash sticks and USB enclosures do not pass S.M.A.R.T. through).");

        return SmartReport.NotAvailable("Drive or storage controller did not expose S.M.A.R.T. data via read-only Windows APIs.");
    }

    private static NvmeHealthInfo? TryReadNvmeHealth(string devicePath, out bool accessDenied)
    {
        accessDenied = false;
        using var handle = OpenReadOrQuery(devicePath, out accessDenied);
        if (handle is null)
            return null;

        // STORAGE_PROPERTY_QUERY header (8 bytes) + STORAGE_PROTOCOL_SPECIFIC_DATA (40 bytes) + 512-byte log page.
        const int bufferSize = 8 + ProtocolSpecificDataSize + NvmeHealthLogSize;
        var input = new byte[bufferSize];
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(0), NativeMethods.StorageDeviceProtocolSpecificProperty);
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(4), 0); // PropertyStandardQuery
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(8), ProtocolTypeNvme);
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(12), NvmeDataTypeLogPage);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(16), NvmeLogPageHealthInfo);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(20), 0); // SubValue
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(24), ProtocolSpecificDataSize);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(28), NvmeHealthLogSize);

        var output = new byte[bufferSize];
        int got = NativeMethods.Ioctl(handle, NativeMethods.IoctlStorageQueryProperty, input, output);
        if (got < 8 + ProtocolSpecificDataSize + NvmeHealthLogSize)
            return null;

        // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version(4) + Size(4) + STORAGE_PROTOCOL_SPECIFIC_DATA(40) + payload
        int outProtocol = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8));
        int dataOffset = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8 + 16));
        int dataLength = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8 + 20));
        if (outProtocol != ProtocolTypeNvme || dataOffset < ProtocolSpecificDataSize || dataLength < NvmeHealthLogSize)
            return null;

        int payloadStart = 8 + dataOffset;
        if (payloadStart + NvmeHealthLogSize > got)
            return null;

        return NvmeHealthInfo.Parse(output.AsSpan(payloadStart, NvmeHealthLogSize));
    }

    private static bool TryReadPredictFailure(string devicePath, out bool predictFailure, out byte[]? vendorData, out bool accessDenied)
    {
        predictFailure = false;
        vendorData = null;
        accessDenied = false;

        using var handle = OpenReadOrQuery(devicePath, out accessDenied);
        if (handle is null)
            return false;

        // STORAGE_PREDICT_FAILURE: ULONG PredictFailure (4) + UCHAR VendorSpecific[512]
        var output = new byte[516];
        int got = NativeMethods.Ioctl(handle, NativeMethods.IoctlStoragePredictFailure, default, output);
        if (got < 4)
            return false;

        predictFailure = BinaryPrimitives.ReadUInt32LittleEndian(output) != 0;
        if (got >= 516)
        {
            vendorData = new byte[512];
            Buffer.BlockCopy(output, 4, vendorData, 0, 512);
        }

        return true;
    }

    private static SafeFileHandle? OpenReadOrQuery(string devicePath, out bool accessDenied)
    {
        accessDenied = false;
        var handle = NativeMethods.OpenDevice(devicePath, NativeMethods.GenericRead);
        if (!handle.IsInvalid)
            return handle;

        int err = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (err == NativeMethods.ErrorAccessDenied)
            accessDenied = true;

        // Fall back to query-only (0) access which can still satisfy FILE_ANY_ACCESS IOCTLs.
        handle = NativeMethods.OpenDevice(devicePath, NativeMethods.QueryAccess);
        if (!handle.IsInvalid)
            return handle;

        handle.Dispose();
        return null;
    }

    private readonly record struct WmiSmartData(bool? PredictFailure, byte[]? Thresholds, IReadOnlyList<SmartAttribute> Attributes);

    private static WmiSmartData TryReadWmiSmart(int driveIndex)
    {
        try
        {
            string? pnpId = ResolvePnpDeviceId(driveIndex);
            if (string.IsNullOrWhiteSpace(pnpId))
                return default;

            byte[]? vendorData = QueryWmiBytes("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData", pnpId);
            byte[]? thresholds = QueryWmiBytes("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds", pnpId);
            bool? predict = QueryWmiPredictStatus(pnpId);

            IReadOnlyList<SmartAttribute> attrs = vendorData is not null
                ? SmartParser.ParseAttributes(vendorData, thresholds ?? default)
                : [];
            if (!SmartParser.LooksValid(attrs))
                attrs = [];

            return new WmiSmartData(predict, thresholds, attrs);
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException or PlatformNotSupportedException)
        {
            return default;
        }
    }

    private static string? ResolvePnpDeviceId(int driveIndex)
    {
        string target = string.Create(CultureInfo.InvariantCulture, $@"\\.\PHYSICALDRIVE{driveIndex}");
        using var searcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT DeviceID, PNPDeviceID FROM Win32_DiskDrive");
        using var results = searcher.Get();
        foreach (ManagementObject obj in results)
        {
            using (obj)
            {
                string? deviceId = obj["DeviceID"] as string;
                if (string.Equals(deviceId, target, StringComparison.OrdinalIgnoreCase))
                    return obj["PNPDeviceID"] as string;
            }
        }

        return null;
    }

    private static byte[]? QueryWmiBytes(string wql, string pnpId)
    {
        using var searcher = new ManagementObjectSearcher(@"root\wmi", wql);
        using var results = searcher.Get();
        foreach (ManagementObject obj in results)
        {
            using (obj)
            {
                if (!MatchesPnp(obj["InstanceName"] as string, pnpId))
                    continue;
                if (obj["VendorSpecific"] is byte[] bytes && bytes.Length >= 362)
                    return bytes;
            }
        }

        return null;
    }

    private static bool? QueryWmiPredictStatus(string pnpId)
    {
        using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus");
        using var results = searcher.Get();
        foreach (ManagementObject obj in results)
        {
            using (obj)
            {
                if (!MatchesPnp(obj["InstanceName"] as string, pnpId))
                    continue;
                if (obj["PredictFailure"] is bool flag)
                    return flag;
            }
        }

        return null;
    }

    internal static bool MatchesPnp(string? instanceName, string pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(instanceName) || string.IsNullOrWhiteSpace(pnpDeviceId))
            return false;

        // WMI root\wmi InstanceName is typically "<PNPDeviceID>_0".
        if (instanceName.Equals(pnpDeviceId, StringComparison.OrdinalIgnoreCase))
            return true;

        return instanceName.StartsWith(pnpDeviceId, StringComparison.OrdinalIgnoreCase)
            && instanceName.Length > pnpDeviceId.Length
            && instanceName[pnpDeviceId.Length] is '_' or '\\';
    }
}
