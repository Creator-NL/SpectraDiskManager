using System.Buffers.Binary;
using System.Globalization;

namespace SpectraDiskManager.Core.Smart;

public enum HealthStatus
{
    Unknown,
    Good,
    Caution,
    Bad,
}

public enum FindingSeverity
{
    Info,
    Caution,
    Critical,
}

public sealed record HealthFinding(FindingSeverity Severity, string Message);

public sealed record SmartHealthReport(HealthStatus Status, IReadOnlyList<HealthFinding> Findings)
{
    public static SmartHealthReport Unknown(string reason) => new(HealthStatus.Unknown, [new HealthFinding(FindingSeverity.Info, reason)]);
}

/// <summary>One ATA S.M.A.R.T. attribute (12-byte entry in the 512-byte SMART data structure).</summary>
public sealed record SmartAttribute(byte Id, string Name, ushort Flags, byte Current, byte Worst, byte Threshold, long RawValue)
{
    public bool IsPrefailure => (Flags & 0x0001) != 0;

    public bool IsCritical => SmartAttributeCatalog.IsCritical(Id);

    /// <summary>Normalised value at or below a non-zero threshold: the drive considers this attribute failed.</summary>
    public bool IsFailingNow => Threshold > 0 && Current > 0 && Current <= Threshold;

    public bool FailedInPast => Threshold > 0 && Worst > 0 && Worst <= Threshold && !IsFailingNow;

    public string IdHex => Id.ToString("X2", CultureInfo.InvariantCulture);

    public string TypeLabel => IsPrefailure ? "Pre-fail" : "Old-age";

    public string RawHex => RawValue.ToString("X12", CultureInfo.InvariantCulture);

    /// <summary>Human friendly decoding of the vendor raw value for attributes whose encoding is well known.</summary>
    public string RawDisplay => Id switch
    {
        190 or 194 => FormatTemperature(),
        9 => (RawValue & 0xFFFFFFFF).ToString("N0", CultureInfo.InvariantCulture) + " h",
        _ => RawValue.ToString("N0", CultureInfo.InvariantCulture),
    };

    public int? TemperatureCelsius => Id is 190 or 194 ? (int)(RawValue & 0xFF) : null;

    public string Status
    {
        get
        {
            if (IsFailingNow)
                return IsPrefailure ? "FAILING" : "Old-age limit";
            if (FailedInPast)
                return "Failed in past";
            if (IsCritical && Id is not (190 or 194) && RawValue > 0)
                return "Warning";
            return "OK";
        }
    }

    private string FormatTemperature()
    {
        int current = (int)(RawValue & 0xFF);
        int min = (int)((RawValue >> 16) & 0xFF);
        int max = (int)((RawValue >> 32) & 0xFF);
        return min > 0 && max >= min && max < 128
            ? string.Create(CultureInfo.InvariantCulture, $"{current} °C (min {min} / max {max})")
            : string.Create(CultureInfo.InvariantCulture, $"{current} °C");
    }
}

public static class SmartAttributeCatalog
{
    private static readonly Dictionary<byte, string> Names = new()
    {
        [1] = "Raw Read Error Rate",
        [2] = "Throughput Performance",
        [3] = "Spin-Up Time",
        [4] = "Start/Stop Count",
        [5] = "Reallocated Sectors Count",
        [6] = "Read Channel Margin",
        [7] = "Seek Error Rate",
        [8] = "Seek Time Performance",
        [9] = "Power-On Hours",
        [10] = "Spin Retry Count",
        [11] = "Calibration Retry Count",
        [12] = "Power Cycle Count",
        [13] = "Soft Read Error Rate",
        [22] = "Current Helium Level",
        [160] = "Uncorrectable Sector Count (SSD)",
        [161] = "Valid Spare Blocks",
        [163] = "Initial Bad Blocks",
        [164] = "Total Erase Count",
        [165] = "Maximum Erase Count",
        [166] = "Minimum Erase Count",
        [167] = "Average Erase Count",
        [168] = "SATA PHY Error Count",
        [169] = "Remaining Life (%)",
        [170] = "Available Reserved Space",
        [171] = "Program Fail Count",
        [172] = "Erase Fail Count",
        [173] = "Wear Leveling Count",
        [174] = "Unexpected Power Loss Count",
        [175] = "Power Loss Protection Failure",
        [176] = "Erase Fail Count (chip)",
        [177] = "Wear Range Delta",
        [179] = "Used Reserved Block Count Total",
        [180] = "Unused Reserved Block Count Total",
        [181] = "Program Fail Count Total",
        [182] = "Erase Fail Count Total",
        [183] = "Runtime Bad Block / SATA Downshift",
        [184] = "End-to-End Error",
        [187] = "Reported Uncorrectable Errors",
        [188] = "Command Timeout",
        [189] = "High Fly Writes",
        [190] = "Airflow Temperature",
        [191] = "G-Sense Error Rate",
        [192] = "Power-Off Retract Count",
        [193] = "Load/Unload Cycle Count",
        [194] = "Temperature",
        [195] = "Hardware ECC Recovered",
        [196] = "Reallocation Event Count",
        [197] = "Current Pending Sector Count",
        [198] = "Offline Uncorrectable Sector Count",
        [199] = "UltraDMA CRC Error Count",
        [200] = "Multi-Zone Error Rate",
        [201] = "Soft Read Error Rate",
        [202] = "Data Address Mark Errors",
        [203] = "Run Out Cancel",
        [204] = "Soft ECC Correction",
        [205] = "Thermal Asperity Rate",
        [206] = "Flying Height",
        [207] = "Spin High Current",
        [208] = "Spin Buzz",
        [209] = "Offline Seek Performance",
        [210] = "Vibration During Write",
        [211] = "Vibration During Write",
        [212] = "Shock During Write",
        [220] = "Disk Shift",
        [221] = "G-Sense Error Rate",
        [222] = "Loaded Hours",
        [223] = "Load/Unload Retry Count",
        [224] = "Load Friction",
        [225] = "Load/Unload Cycle Count",
        [226] = "Load 'In'-time",
        [227] = "Torque Amplification Count",
        [228] = "Power-Off Retract Cycle",
        [230] = "GMR Head Amplitude / Drive Life Protection",
        [231] = "Life Left / Temperature",
        [232] = "Endurance Remaining",
        [233] = "Media Wearout Indicator",
        [234] = "Average / Maximum Erase Count",
        [235] = "Good Block Count / Power-Fail Backup Health",
        [240] = "Head Flying Hours",
        [241] = "Total LBAs Written",
        [242] = "Total LBAs Read",
        [243] = "Total LBAs Written (expanded)",
        [244] = "Total LBAs Read (expanded)",
        [249] = "NAND Writes (1 GiB)",
        [250] = "Read Error Retry Rate",
        [251] = "Minimum Spares Remaining",
        [252] = "Newly Added Bad Flash Block",
        [254] = "Free Fall Protection",
    };

    /// <summary>Attributes whose raw value directly reflects media damage (Backblaze / industry consensus).</summary>
    private static readonly HashSet<byte> Critical = [5, 10, 184, 187, 188, 196, 197, 198, 201];

    public static string GetName(byte id) => Names.TryGetValue(id, out var name) ? name : "Vendor Specific";

    public static bool IsCritical(byte id) => Critical.Contains(id);
}

public static class SmartParser
{
    public const int SmartDataSize = 512;
    private const int AttributeTableOffset = 2;
    private const int AttributeEntrySize = 12;
    private const int MaxAttributes = 30;

    /// <summary>
    /// Parses the 512-byte ATA "SMART READ DATA" structure (as returned by IOCTL_STORAGE_PREDICT_FAILURE
    /// VendorSpecific or MSStorageDriver_FailurePredictData) and optionally the matching thresholds block.
    /// </summary>
    public static IReadOnlyList<SmartAttribute> ParseAttributes(ReadOnlySpan<byte> smartData, ReadOnlySpan<byte> thresholdData = default)
    {
        if (smartData.Length < AttributeTableOffset + AttributeEntrySize)
            return [];

        var thresholds = new Dictionary<byte, byte>();
        for (int i = 0; i < MaxAttributes; i++)
        {
            int o = AttributeTableOffset + (i * AttributeEntrySize);
            if (o + 2 > thresholdData.Length)
                break;
            byte id = thresholdData[o];
            if (id != 0)
                thresholds[id] = thresholdData[o + 1];
        }

        var list = new List<SmartAttribute>();
        for (int i = 0; i < MaxAttributes; i++)
        {
            int o = AttributeTableOffset + (i * AttributeEntrySize);
            if (o + AttributeEntrySize > smartData.Length)
                break;
            var entry = smartData.Slice(o, AttributeEntrySize);
            byte id = entry[0];
            if (id == 0)
                continue;

            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(entry[1..]);
            long raw = 0;
            for (int b = 5; b >= 0; b--)
                raw = (raw << 8) | entry[5 + b];

            thresholds.TryGetValue(id, out byte threshold);
            list.Add(new SmartAttribute(id, SmartAttributeCatalog.GetName(id), flags, entry[3], entry[4], threshold, raw));
        }

        return list;
    }

    /// <summary>Heuristic sanity check: real SMART tables contain at least a few attributes with plausible normalised values.</summary>
    public static bool LooksValid(IReadOnlyList<SmartAttribute> attributes)
        => attributes.Count >= 3 && attributes.Count(a => a.Current is > 0 and <= 253) >= 3;
}
