using System.Buffers.Binary;
using System.Globalization;

namespace SpectraDiskManager.Core.Smart;

/// <summary>NVMe "SMART / Health Information" log page (Log Identifier 02h), 512 bytes.</summary>
public sealed record NvmeHealthInfo
{
    public byte CriticalWarning { get; init; }

    public int CompositeTemperatureCelsius { get; init; }

    public byte AvailableSparePercent { get; init; }

    public byte AvailableSpareThresholdPercent { get; init; }

    public byte PercentageUsed { get; init; }

    public UInt128 DataUnitsRead { get; init; }

    public UInt128 DataUnitsWritten { get; init; }

    public UInt128 HostReadCommands { get; init; }

    public UInt128 HostWriteCommands { get; init; }

    public UInt128 ControllerBusyMinutes { get; init; }

    public UInt128 PowerCycles { get; init; }

    public UInt128 PowerOnHours { get; init; }

    public UInt128 UnsafeShutdowns { get; init; }

    public UInt128 MediaErrors { get; init; }

    public UInt128 ErrorLogEntries { get; init; }

    public uint WarningTemperatureMinutes { get; init; }

    public uint CriticalTemperatureMinutes { get; init; }

    /// <summary>One data unit = 1000 × 512 bytes.</summary>
    public decimal BytesRead => (decimal)DataUnitsRead * 512_000m;

    public decimal BytesWritten => (decimal)DataUnitsWritten * 512_000m;

    public static NvmeHealthInfo Parse(ReadOnlySpan<byte> log)
    {
        if (log.Length < 512)
            throw new ArgumentException("NVMe health log must be 512 bytes.", nameof(log));

        int kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        return new NvmeHealthInfo
        {
            CriticalWarning = log[0],
            CompositeTemperatureCelsius = kelvin == 0 ? 0 : kelvin - 273,
            AvailableSparePercent = log[3],
            AvailableSpareThresholdPercent = log[4],
            PercentageUsed = log[5],
            DataUnitsRead = BinaryPrimitives.ReadUInt128LittleEndian(log[32..]),
            DataUnitsWritten = BinaryPrimitives.ReadUInt128LittleEndian(log[48..]),
            HostReadCommands = BinaryPrimitives.ReadUInt128LittleEndian(log[64..]),
            HostWriteCommands = BinaryPrimitives.ReadUInt128LittleEndian(log[80..]),
            ControllerBusyMinutes = BinaryPrimitives.ReadUInt128LittleEndian(log[96..]),
            PowerCycles = BinaryPrimitives.ReadUInt128LittleEndian(log[112..]),
            PowerOnHours = BinaryPrimitives.ReadUInt128LittleEndian(log[128..]),
            UnsafeShutdowns = BinaryPrimitives.ReadUInt128LittleEndian(log[144..]),
            MediaErrors = BinaryPrimitives.ReadUInt128LittleEndian(log[160..]),
            ErrorLogEntries = BinaryPrimitives.ReadUInt128LittleEndian(log[176..]),
            WarningTemperatureMinutes = BinaryPrimitives.ReadUInt32LittleEndian(log[192..]),
            CriticalTemperatureMinutes = BinaryPrimitives.ReadUInt32LittleEndian(log[196..]),
        };
    }

    /// <summary>Flattened key/value rows for display in the S.M.A.R.T. grid.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ToRows()
    {
        static string N(UInt128 v) => v.ToString("N0", CultureInfo.InvariantCulture);
        return
        [
            new("Critical Warning", "0x" + CriticalWarning.ToString("X2", CultureInfo.InvariantCulture) + (CriticalWarning == 0 ? " (none)" : " " + DescribeCriticalWarning())),
            new("Composite Temperature", CompositeTemperatureCelsius.ToString(CultureInfo.InvariantCulture) + " °C"),
            new("Available Spare", AvailableSparePercent + " % (threshold " + AvailableSpareThresholdPercent + " %)"),
            new("Percentage Used (wear)", PercentageUsed + " %"),
            new("Data Read", Formatting.ByteSize.FormatDecimal((long)Math.Min(BytesRead, long.MaxValue))),
            new("Data Written", Formatting.ByteSize.FormatDecimal((long)Math.Min(BytesWritten, long.MaxValue))),
            new("Host Read Commands", N(HostReadCommands)),
            new("Host Write Commands", N(HostWriteCommands)),
            new("Controller Busy Time", N(ControllerBusyMinutes) + " min"),
            new("Power Cycles", N(PowerCycles)),
            new("Power-On Hours", N(PowerOnHours) + " h"),
            new("Unsafe Shutdowns", N(UnsafeShutdowns)),
            new("Media & Data Integrity Errors", N(MediaErrors)),
            new("Error Log Entries", N(ErrorLogEntries)),
            new("Warning Temp. Time", WarningTemperatureMinutes.ToString(CultureInfo.InvariantCulture) + " min"),
            new("Critical Temp. Time", CriticalTemperatureMinutes.ToString(CultureInfo.InvariantCulture) + " min"),
        ];
    }

    public string DescribeCriticalWarning()
    {
        var parts = new List<string>();
        if ((CriticalWarning & 0x01) != 0) parts.Add("spare below threshold");
        if ((CriticalWarning & 0x02) != 0) parts.Add("temperature out of range");
        if ((CriticalWarning & 0x04) != 0) parts.Add("NVM subsystem reliability degraded");
        if ((CriticalWarning & 0x08) != 0) parts.Add("media placed in read-only mode");
        if ((CriticalWarning & 0x10) != 0) parts.Add("volatile memory backup failed");
        if ((CriticalWarning & 0x20) != 0) parts.Add("persistent memory region read-only");
        return string.Join(", ", parts);
    }
}

public static class SmartHealthEvaluator
{
    public static SmartHealthReport EvaluateAta(IReadOnlyList<SmartAttribute> attributes, bool? predictFailure)
    {
        var findings = new List<HealthFinding>();
        var status = HealthStatus.Good;

        void Raise(HealthStatus s, FindingSeverity sev, string message)
        {
            findings.Add(new HealthFinding(sev, message));
            if (s > status)
                status = s;
        }

        if (attributes.Count == 0 && predictFailure is null)
            return SmartHealthReport.Unknown("No S.M.A.R.T. data available.");

        if (predictFailure == true)
            Raise(HealthStatus.Bad, FindingSeverity.Critical, "Drive firmware reports a S.M.A.R.T. failure prediction. Back up / image this drive immediately.");

        foreach (var a in attributes)
        {
            if (a.IsFailingNow && a.IsPrefailure)
                Raise(HealthStatus.Bad, FindingSeverity.Critical, $"Pre-fail attribute {a.Id} '{a.Name}' is at or below its threshold ({a.Current} <= {a.Threshold}).");
            else if (a.IsFailingNow)
                Raise(HealthStatus.Caution, FindingSeverity.Caution, $"Old-age attribute {a.Id} '{a.Name}' reached its threshold ({a.Current} <= {a.Threshold}).");
            else if (a.FailedInPast)
                Raise(HealthStatus.Caution, FindingSeverity.Caution, $"Attribute {a.Id} '{a.Name}' failed in the past (worst {a.Worst} <= threshold {a.Threshold}).");
        }

        long Raw(byte id) => attributes.FirstOrDefault(a => a.Id == id)?.RawValue ?? 0;

        long reallocated = Raw(5);
        long pending = Raw(197);
        long offline = Raw(198);
        long reported = Raw(187);
        long spinRetry = Raw(10);
        long e2e = Raw(184);
        long crc = Raw(199);

        if (reallocated > 0)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{reallocated:N0} reallocated sector(s). The drive has already remapped damaged areas.");
        if (pending > 0)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{pending:N0} pending (unstable) sector(s) waiting for remap. Use the imager before they become unreadable.");
        if (offline > 0)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{offline:N0} offline uncorrectable sector(s).");
        if (reported > 0)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{reported:N0} reported uncorrectable error(s).");
        if (spinRetry > 0)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{spinRetry:N0} spin retry event(s): possible motor / power problem.");
        if (e2e > 0)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{e2e:N0} end-to-end data path error(s).");
        if (crc > 0)
            findings.Add(new HealthFinding(FindingSeverity.Info, $"{crc:N0} UltraDMA CRC error(s): usually a cable / connector problem, not media damage."));

        if (pending + offline >= 100 || reallocated >= 500)
            Raise(HealthStatus.Bad, FindingSeverity.Critical, "Large number of damaged sectors: the drive is degrading. Image it with multi-pass rescue now.");

        if (findings.Count == 0)
            findings.Add(new HealthFinding(FindingSeverity.Info, "All attributes within normal range."));

        return new SmartHealthReport(status, findings);
    }

    public static SmartHealthReport EvaluateNvme(NvmeHealthInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var findings = new List<HealthFinding>();
        var status = HealthStatus.Good;

        void Raise(HealthStatus s, FindingSeverity sev, string message)
        {
            findings.Add(new HealthFinding(sev, message));
            if (s > status)
                status = s;
        }

        if (info.CriticalWarning != 0)
            Raise(HealthStatus.Bad, FindingSeverity.Critical, "NVMe critical warning: " + info.DescribeCriticalWarning() + ".");
        if (info.AvailableSpareThresholdPercent > 0 && info.AvailableSparePercent < info.AvailableSpareThresholdPercent)
            Raise(HealthStatus.Bad, FindingSeverity.Critical, $"Available spare {info.AvailableSparePercent}% is below the {info.AvailableSpareThresholdPercent}% threshold.");
        if (info.PercentageUsed >= 100)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"Rated endurance exhausted ({info.PercentageUsed}% used).");
        else if (info.PercentageUsed >= 90)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"Endurance nearly exhausted ({info.PercentageUsed}% used).");
        if (info.MediaErrors > UInt128.Zero)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"{info.MediaErrors} media / data integrity error(s) recorded.");
        if (info.CompositeTemperatureCelsius >= 70)
            Raise(HealthStatus.Caution, FindingSeverity.Caution, $"High temperature: {info.CompositeTemperatureCelsius} °C.");

        if (findings.Count == 0)
            findings.Add(new HealthFinding(FindingSeverity.Info, "NVMe health log within normal range."));

        return new SmartHealthReport(status, findings);
    }
}

/// <summary>Everything the S.M.A.R.T. page needs for one drive.</summary>
public sealed record SmartReport
{
    public required string Source { get; init; }

    public bool IsAvailable { get; init; }

    public bool? PredictFailure { get; init; }

    public IReadOnlyList<SmartAttribute> Attributes { get; init; } = [];

    public NvmeHealthInfo? Nvme { get; init; }

    public required SmartHealthReport Health { get; init; }

    public string? Note { get; init; }

    public int? TemperatureCelsius
        => Nvme?.CompositeTemperatureCelsius
           ?? Attributes.FirstOrDefault(a => a.Id == 194)?.TemperatureCelsius
           ?? Attributes.FirstOrDefault(a => a.Id == 190)?.TemperatureCelsius;

    public long? PowerOnHours
        => Nvme is not null
            ? (long)Math.Min((decimal)Nvme.PowerOnHours, long.MaxValue)
            : Attributes.FirstOrDefault(a => a.Id == 9) is { } a9 ? a9.RawValue & 0xFFFFFFFF : null;

    public static SmartReport NotAvailable(string reason) => new()
    {
        Source = "Not available",
        IsAvailable = false,
        Health = SmartHealthReport.Unknown(reason),
        Note = reason,
    };
}
