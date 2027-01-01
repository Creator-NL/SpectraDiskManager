using System.Buffers.Binary;
using SpectraDiskManager.Core.Smart;
using SpectraDiskManager.Platform.Windows;

namespace SpectraDiskManager.Tests;

public sealed class SmartTests
{
    [Fact]
    public void SmartParser_ParsesAtaAttributesAndThresholds()
    {
        var data = new byte[512];
        var thresholds = new byte[512];

        // Entry 0: ID 5 Reallocated Sectors Count, Pre-fail, Current=98, Worst=98, Raw=4, Threshold=10
        WriteAttr(data, 0, id: 5, flags: 0x0033, current: 98, worst: 98, raw: 4);
        WriteThreshold(thresholds, 0, id: 5, threshold: 10);

        // Entry 1: ID 9 Power-On Hours, Old-age, Current=95, Worst=95, Raw=12345
        WriteAttr(data, 1, id: 9, flags: 0x0032, current: 95, worst: 95, raw: 12345);
        WriteThreshold(thresholds, 1, id: 9, threshold: 0);

        // Entry 2: ID 194 Temperature, Current=62, Worst=50, Raw = current 38 C, min 20 C, max 46 C
        long packedTemp = 38L | (20L << 16) | (46L << 32);
        WriteAttr(data, 2, id: 194, flags: 0x0022, current: 62, worst: 50, raw: packedTemp);
        WriteThreshold(thresholds, 2, id: 194, threshold: 0);

        var attrs = SmartParser.ParseAttributes(data, thresholds);
        Assert.Equal(3, attrs.Count);
        Assert.True(SmartParser.LooksValid(attrs));

        var reallocated = attrs[0];
        Assert.Equal(5, reallocated.Id);
        Assert.True(reallocated.IsPrefailure);
        Assert.Equal(10, reallocated.Threshold);
        Assert.Equal(4, reallocated.RawValue);
        Assert.Equal("Warning", reallocated.Status);

        Assert.Equal("12,345 h", attrs[1].RawDisplay);
        Assert.Equal(38, attrs[2].TemperatureCelsius);
        Assert.Equal("38 °C (min 20 / max 46)", attrs[2].RawDisplay);

        var health = SmartHealthEvaluator.EvaluateAta(attrs, predictFailure: false);
        Assert.Equal(HealthStatus.Caution, health.Status);
    }

    [Fact]
    public void SmartHealthEvaluator_FlagsPrefailureThresholdBreachAsBad()
    {
        var attrs = new[]
        {
            new SmartAttribute(5, "Reallocated Sectors Count", 0x0033, Current: 10, Worst: 10, Threshold: 10, RawValue: 50),
        };

        var report = SmartHealthEvaluator.EvaluateAta(attrs, predictFailure: false);
        Assert.Equal(HealthStatus.Bad, report.Status);
        Assert.Contains(report.Findings, f => f.Severity == FindingSeverity.Critical);
    }

    [Fact]
    public void NvmeHealthInfo_ParsesLogPage02AndEvaluatesHealth()
    {
        var log = new byte[512];
        log[0] = 0x00; // CriticalWarning: none
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), 315); // 315 K = 42 C
        log[3] = 100; // Available spare 100%
        log[4] = 10;  // Spare threshold 10%
        log[5] = 12;  // Percentage used 12%
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(32), 2000); // DataUnitsRead
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(48), 1000); // DataUnitsWritten
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(128), 850); // PowerOnHours
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(160), 0);   // MediaErrors

        var healthy = NvmeHealthInfo.Parse(log);
        Assert.Equal(42, healthy.CompositeTemperatureCelsius);
        Assert.Equal(2000m * 512_000m, healthy.BytesRead);
        Assert.Equal((UInt128)850, healthy.PowerOnHours);
        Assert.Equal(HealthStatus.Good, SmartHealthEvaluator.EvaluateNvme(healthy).Status);

        // Now trigger critical warning bit 0 + media errors.
        log[0] = 0x09; // spare below threshold + read-only mode
        log[3] = 5;
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(160), 3);

        var failing = NvmeHealthInfo.Parse(log);
        var verdict = SmartHealthEvaluator.EvaluateNvme(failing);
        Assert.Equal(HealthStatus.Bad, verdict.Status);
        Assert.Contains("read-only", failing.DescribeCriticalWarning(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowsSmartReader_MatchesPnpDeviceIdExactly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string pnp = @"SCSI\DISK&VEN_NVME&PROD_SAMSUNG\5&1234&0&000000";
        Assert.True(WindowsSmartReader.MatchesPnp(pnp + "_0", pnp));
        Assert.True(WindowsSmartReader.MatchesPnp(pnp, pnp));
        Assert.False(WindowsSmartReader.MatchesPnp(pnp + "1_0", pnp));
    }

    private static void WriteAttr(byte[] buf, int slot, byte id, ushort flags, byte current, byte worst, long raw)
    {
        int o = 2 + (slot * 12);
        buf[o] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o + 1), flags);
        buf[o + 3] = current;
        buf[o + 4] = worst;
        for (int b = 0; b < 6; b++)
            buf[o + 5 + b] = (byte)((raw >> (8 * b)) & 0xFF);
    }

    private static void WriteThreshold(byte[] buf, int slot, byte id, byte threshold)
    {
        int o = 2 + (slot * 12);
        buf[o] = id;
        buf[o + 1] = threshold;
    }
}
