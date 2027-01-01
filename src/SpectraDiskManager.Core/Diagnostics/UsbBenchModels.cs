using System.Globalization;
using System.Text.RegularExpressions;
using SpectraDiskManager.Core.Devices;

namespace SpectraDiskManager.Core.Diagnostics;

/// <summary>Hardware &amp; USB controller diagnostic snapshot for a storage device or USB node.</summary>
public sealed record UsbDeviceDiagnostics
{
    public int? PhysicalDriveIndex { get; init; }

    public string? DevicePath { get; init; }

    public string FriendlyName { get; init; } = string.Empty;

    public string PnpDeviceId { get; init; } = string.Empty;

    public string? UsbParentPnpId { get; init; }

    public string? Vid { get; init; }

    public string? Pid { get; init; }

    public string VendorName { get; init; } = string.Empty;

    public string ControllerHint { get; init; } = string.Empty;

    public string Service { get; init; } = string.Empty;

    public string LocationInfo { get; init; } = string.Empty;

    public string? VpdIdentifier { get; init; }

    public string? AdapterInfo { get; init; }

    public int ConfigManagerErrorCode { get; init; }

    public string ConfigManagerErrorText { get; init; } = "OK (Working properly)";

    public bool HasMedia { get; init; }

    public bool? IsWriteProtected { get; init; }

    public int TestUnitReadyErrorCode { get; init; }

    public ScsiBenchDiagnosis? SenseDiagnosis { get; init; }

    public string VidPid => !string.IsNullOrEmpty(Vid) && !string.IsNullOrEmpty(Pid) ? $"{Vid}:{Pid}" : "-";

    public bool HasHardwareProblem => ConfigManagerErrorCode != 0 || TestUnitReadyErrorCode != 0 || IsWriteProtected == true;

    public string StatusSummary
    {
        get
        {
            if (ConfigManagerErrorCode != 0)
                return string.Create(CultureInfo.InvariantCulture, $"Code {ConfigManagerErrorCode}: {ConfigManagerErrorText}");
            if (IsWriteProtected == true)
                return "READ-ONLY / WRITE-PROTECTED (NAND wear lock or WP switch)";
            if (TestUnitReadyErrorCode != 0 && SenseDiagnosis is not null)
                return $"{SenseDiagnosis.SenseCode} — {SenseDiagnosis.Summary}";
            return HasMedia ? "Ready" : "No Media";
        }
    }
}

/// <summary>Read-only USB/controller diagnostics provider.</summary>
public interface IUsbDiagnosticsReader
{
    UsbDeviceDiagnostics ReadForDrive(PhysicalDriveInfo drive);

    /// <summary>
    /// Enumerates all USB mass-storage / disk / errored USB PnP nodes on the machine,
    /// including failed sticks (Code 10 / Code 43 / ROM mode) that never receive a PhysicalDriveN.
    /// </summary>
    IReadOnlyList<UsbDeviceDiagnostics> EnumerateUsbBenchDevices();
}

public static partial class UsbVendorCatalog
{
    [GeneratedRegex(@"VID_(?<vid>[0-9A-Fa-f]{4}).*?PID_(?<pid>[0-9A-Fa-f]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VidPidRegex();

    private static readonly Dictionary<string, (string Vendor, string DefaultHint)> Vendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["13FE"] = ("Phison Electronics", "Phison flash controller (PS2251/PS2307/PS2309 family). If reporting 'PRAM' or 'No Media', check NAND power rail / CE# / cold joints."),
        ["090C"] = ("Silicon Motion (SMI)", "Silicon Motion controller (SM3257/SM3267/SM3281). Often enters ISP/ROM mode on NAND failure."),
        ["058F"] = ("Alcor Micro", "Alcor Micro controller (AU6989/AU6998) or SD card reader."),
        ["0781"] = ("SanDisk / Western Digital", "SanDisk monolith or discrete controller. Monoliths require pinout tap if controller dies."),
        ["0951"] = ("Kingston Technology", "Kingston USB (typically Phison, SMI, or Skymedi controller inside)."),
        ["04E8"] = ("Samsung Electronics", "Samsung USB / SSD / bridge."),
        ["0BC2"] = ("Seagate Technology", "Seagate external USB-SATA/NVMe bridge."),
        ["1058"] = ("Western Digital", "WD external enclosure (note: some My Passport USB-SATA boards use hardware encryption)."),
        ["0930"] = ("Toshiba / Kioxia", "Toshiba / Kioxia USB storage."),
        ["8564"] = ("Transcend Information", "Transcend USB flash or card reader (often SMI/Alcor/Phison)."),
        ["05DC"] = ("Lexar Media", "Lexar USB flash / reader."),
        ["1B1C"] = ("Corsair", "Corsair USB flash (frequently Phison or SMI controller)."),
        ["154B"] = ("PNY Technologies", "PNY USB flash."),
        ["1E3D"] = ("Chipsbank Microelectronics", "Chipsbank controller (CBM2099/CBM2199)."),
        ["048D"] = ("Integrated Technology Express (ITE)", "ITE / FirstChip USB flash controller (FC1178/FC1179)."),
        ["1908"] = ("GEMBIRD / Buildwin", "Buildwin / generic bridge controller."),
        ["1F75"] = ("Innostor Technology", "Innostor USB 3.0 flash controller (IS903/IS917)."),
        ["152D"] = ("JMicron Technology", "JMicron USB-to-SATA/NVMe bridge (JMS578/JMS583). Supports SAT S.M.A.R.T. on most firmware."),
        ["174C"] = ("ASMedia Technology", "ASMedia USB-to-SATA/NVMe bridge (ASM1153E/ASM2362)."),
        ["0BDA"] = ("Realtek Semiconductor", "Realtek USB-NVMe bridge (RTL9210) or USB card reader."),
        ["05E3"] = ("Genesys Logic", "Genesys Logic USB hub or SD/microSD card reader (GL3224/GL3232)."),
        ["13FD"] = ("Initio Corporation", "Initio USB-SATA bridge (some models encrypt LBAs transparently)."),
        ["2109"] = ("VIA Labs (VL)", "VIA Labs USB-SATA bridge (VL711/VL716) or USB 3.x hub."),
        ["0480"] = ("Toshiba America", "Toshiba external HDD USB bridge."),
        ["0718"] = ("Imation / TDK", "Imation USB flash."),
        ["090A"] = ("Oki / Generic", "Generic USB mass storage."),
        ["0000"] = ("Unenumerated / Invalid VID", "VID 0000 indicates descriptor failure — inspect D+/D- lines, pull-up resistor, crystal, or 3.3V LDO."),
    };

    private static readonly Dictionary<int, string> ConfigErrors = new()
    {
        [0] = "Working properly",
        [1] = "Device not configured correctly",
        [10] = "Device cannot start (CODE 10) — controller hung, firmware crash, or power rail sag",
        [12] = "Not enough free resources",
        [14] = "Restart required",
        [18] = "Reinstall drivers",
        [19] = "Registry configuration damaged",
        [21] = "System is removing this device",
        [22] = "Device is disabled",
        [24] = "Device not present or not working properly",
        [28] = "Drivers not installed",
        [31] = "Device not working properly",
        [37] = "Driver failed to initialize",
        [38] = "Previous driver instance still in memory",
        [43] = "Device stopped / Descriptor Request Failed (CODE 43) — check USB D+/D- continuity, TVS diodes, crystal & 5V->3.3V regulator",
        [45] = "Device is currently not connected",
        [47] = "Device prepared for safe removal",
        [52] = "Driver signature issue",
    };

    public static bool TryParseVidPid(string? pnpId, out string vid, out string pid)
    {
        vid = string.Empty;
        pid = string.Empty;
        if (string.IsNullOrWhiteSpace(pnpId))
            return false;

        var m = VidPidRegex().Match(pnpId);
        if (!m.Success)
            return false;

        vid = m.Groups["vid"].Value.ToUpperInvariant();
        pid = m.Groups["pid"].Value.ToUpperInvariant();
        return true;
    }

    public static string LookupVendor(string? vid)
        => !string.IsNullOrEmpty(vid) && Vendors.TryGetValue(vid, out var entry) ? entry.Vendor : "Unknown Vendor";

    public static string DescribeConfigError(int code)
        => ConfigErrors.TryGetValue(code, out var text)
            ? text
            : string.Create(CultureInfo.InvariantCulture, $"Device Manager problem code {code}");

    /// <summary>Produces hardware-bench diagnostic hints from VID/PID, inquiry model strings, and media/error state.</summary>
    public static string InferControllerHint(string? vid, string? modelOrName, bool hasMedia, int configError)
    {
        string text = modelOrName ?? string.Empty;

        if (configError == 43)
            return "USB enumeration failed (Code 43): inspect D+/D- data lines, ESD/TVS diodes, 12/24/30 MHz crystal oscillator, and 3.3V/1.8V rails.";
        if (configError == 10)
            return "Controller failed to start (Code 10): check current draw for shorted MLCC caps, cold controller solder joints, or corrupted firmware.";

        if (text.Contains("PRAM", StringComparison.OrdinalIgnoreCase)
            || text.Contains("2307", StringComparison.OrdinalIgnoreCase)
            || text.Contains("2268", StringComparison.OrdinalIgnoreCase)
            || text.Contains("2251", StringComparison.OrdinalIgnoreCase))
        {
            return "Phison ROM/PRAM bootloader signature detected! Controller is alive over USB, but firmware cannot load from NAND (bad NAND, broken CE/RB/VCCQ trace, or corrupted FTL).";
        }

        if (text.Contains("SM32", StringComparison.OrdinalIgnoreCase) || text.Contains("USB MEMORY BAR", StringComparison.OrdinalIgnoreCase))
            return "Silicon Motion (SMI) ROM/fallback inquiry string detected: controller responds on USB, check NAND VCC/VCCQ and solder joints.";

        if (text.Contains("VENDORCO", StringComparison.OrdinalIgnoreCase)
            || text.Contains("PRODUCTCODE", StringComparison.OrdinalIgnoreCase))
        {
            return "WARNING: 'VendorCo ProductCode' is a notorious reprogrammed Chipsbank/FirstChip inquiry string heavily associated with fake-capacity (counterfeit) USB sticks! Run Fake-Capacity Quick Probe before trusting it.";
        }

        if (text.Contains("GENERIC FLASH", StringComparison.OrdinalIgnoreCase)
            || text.Contains("GENERAL UDISK", StringComparison.OrdinalIgnoreCase)
            || text.Contains("NAND FLASH", StringComparison.OrdinalIgnoreCase)
            || text.Contains("CHIPSBNK", StringComparison.OrdinalIgnoreCase))
        {
            return hasMedia
                ? "Generic / Chipsbank / Alcor USB flash controller."
                : "Generic controller reporting No Media: controller enumerates, but NAND chip is not responding (check NAND power rail, oscillator, or NAND wear-out).";
        }

        if (text.Contains("JMS", StringComparison.OrdinalIgnoreCase))
            return "JMicron USB-to-SATA/NVMe bridge.";
        if (text.Contains("ASM", StringComparison.OrdinalIgnoreCase))
            return "ASMedia USB-to-SATA/NVMe bridge.";
        if (text.Contains("RTL9210", StringComparison.OrdinalIgnoreCase))
            return "Realtek RTL9210 USB-to-NVMe/SATA bridge.";

        if (!string.IsNullOrEmpty(vid) && Vendors.TryGetValue(vid, out var entry))
        {
            return hasMedia
                ? entry.DefaultHint
                : entry.DefaultHint + " Currently reporting NO MEDIA (0 bytes).";
        }

        if (!hasMedia)
            return "Controller enumerated with NO MEDIA: verify NAND power rails (3.3V / 1.8V / 1.2V), card-detect switch (for readers), or bad NAND.";

        return "Standard storage device.";
    }
}
