using System.Globalization;

namespace SpectraDiskManager.Core.Diagnostics;

public enum BenchSeverity
{
    Ok,
    Info,
    Warning,
    Critical,
}

public sealed record ScsiBenchDiagnosis(
    byte SenseKey,
    byte Asc,
    byte Ascq,
    string SenseKeyName,
    string Summary,
    string BenchAdvice,
    BenchSeverity Severity)
{
    public string SenseCode => string.Create(CultureInfo.InvariantCulture, $"SK {SenseKey:X2} / ASC {Asc:X2} / ASCQ {Ascq:X2}");
}

/// <summary>
/// Decodes SPC-5 / SBC-4 SCSI sense data (Fixed 0x70/0x71 and Descriptor 0x72/0x73 formats)
/// and maps read-only Windows storage/Win32 errors to their SCSI sense equivalents and hardware-bench causes.
/// </summary>
public static class ScsiSenseDecoder
{
    private static readonly Dictionary<byte, string> SenseKeyNames = new()
    {
        [0x00] = "NO SENSE",
        [0x01] = "RECOVERED ERROR",
        [0x02] = "NOT READY",
        [0x03] = "MEDIUM ERROR",
        [0x04] = "HARDWARE ERROR",
        [0x05] = "ILLEGAL REQUEST",
        [0x06] = "UNIT ATTENTION",
        [0x07] = "DATA PROTECT",
        [0x08] = "BLANK CHECK",
        [0x09] = "VENDOR SPECIFIC",
        [0x0A] = "COPY ABORTED",
        [0x0B] = "ABORTED COMMAND",
        [0x0D] = "VOLUME OVERFLOW",
        [0x0E] = "MISCOMPARE",
    };

    private static readonly Dictionary<(byte Asc, byte Ascq), (string Summary, string Advice, BenchSeverity Severity)> AscTable = new()
    {
        [(0x00, 0x00)] = ("No additional sense information", "Device reported normal status.", BenchSeverity.Ok),
        [(0x04, 0x00)] = ("Logical unit not ready, cause not reportable", "Controller busy or stalled waiting on media/NAND initialization.", BenchSeverity.Warning),
        [(0x04, 0x01)] = ("Logical unit is in process of becoming ready", "Drive is spinning up or rebuilding FTL; wait and refresh.", BenchSeverity.Info),
        [(0x04, 0x02)] = ("Logical unit not ready, initializing command required", "Media requires initialization or firmware failed to mount NAND.", BenchSeverity.Warning),
        [(0x08, 0x00)] = ("Logical unit communication failure", "Intermittent bus/bridge link failure — check USB/SATA cable and controller solder joints.", BenchSeverity.Critical),
        [(0x08, 0x01)] = ("Logical unit communication time-out", "Controller or NAND timed out on command — weak flash cells or power drop.", BenchSeverity.Critical),
        [(0x11, 0x00)] = ("Unrecovered read error", "Physical bad sector / ECC uncorrectable NAND page. Use Bad-Sector Imager with Skip-on-Error.", BenchSeverity.Critical),
        [(0x11, 0x04)] = ("Unrecovered read error — auto reallocate failed", "Drive ran out of spare blocks or cannot remap this sector.", BenchSeverity.Critical),
        [(0x14, 0x01)] = ("Record not found", "Requested LBA/sector ID not found on media.", BenchSeverity.Warning),
        [(0x15, 0x01)] = ("Mechanical positioning error", "HDD actuator/head positioning fault.", BenchSeverity.Critical),
        [(0x20, 0x00)] = ("Invalid command operation code", "Command unsupported by this USB bridge or controller firmware.", BenchSeverity.Info),
        [(0x21, 0x00)] = ("Logical block address out of range", "Requested LBA exceeds reported capacity (possible truncated image or fake-capacity flash).", BenchSeverity.Warning),
        [(0x24, 0x00)] = ("Invalid field in CDB", "Controller rejected parameter in SCSI command block.", BenchSeverity.Info),
        [(0x27, 0x00)] = ("Write protected", "Controller forced read-only mode (worn-out NAND / SD WP switch / firmware lock). Safe to image immediately!", BenchSeverity.Warning),
        [(0x28, 0x00)] = ("Not ready to ready change, medium may have changed", "Media freshly inserted or drive reset on the bus.", BenchSeverity.Info),
        [(0x29, 0x00)] = ("Power on, reset, or bus device reset occurred", "Drive reset mid-operation — check USB 5V power rail current stability.", BenchSeverity.Warning),
        [(0x3A, 0x00)] = ("Medium not present", "Controller is alive over USB, but reports NO MEDIA: check NAND VCC/VCCQ rails, CE#/RB# pins, cold NAND joints, or dead flash chip.", BenchSeverity.Critical),
        [(0x3A, 0x01)] = ("Medium not present — tray closed", "Reader or controller reports empty slot / unmounted NAND.", BenchSeverity.Warning),
        [(0x44, 0x00)] = ("Internal target failure", "Controller internal hardware/firmware error (DRAM, ROM, or bridge IC fault).", BenchSeverity.Critical),
        [(0x47, 0x00)] = ("SCSI parity / CRC error", "Bus transfer CRC error — suspect noisy USB cable, poor contact, or damaged data trace.", BenchSeverity.Warning),
        [(0x4B, 0x00)] = ("Data phase error", "USB/SATA bridge data phase desync — check port/cable or bridge IC.", BenchSeverity.Warning),
    };

    public static ScsiBenchDiagnosis Decode(byte senseKey, byte asc, byte ascq)
    {
        byte sk = (byte)(senseKey & 0x0F);
        string skName = SenseKeyNames.TryGetValue(sk, out var n) ? n : string.Create(CultureInfo.InvariantCulture, $"UNKNOWN (0x{sk:X2})");

        if (AscTable.TryGetValue((asc, ascq), out var exact))
            return new ScsiBenchDiagnosis(sk, asc, ascq, skName, exact.Summary, exact.Advice, exact.Severity);

        if (AscTable.TryGetValue((asc, 0x00), out var byAsc))
            return new ScsiBenchDiagnosis(sk, asc, ascq, skName, byAsc.Summary, byAsc.Advice, byAsc.Severity);

        var (summary, advice, sev) = sk switch
        {
            0x00 => ("No sense / OK", "No error reported.", BenchSeverity.Ok),
            0x01 => ("Recovered error", "Drive recovered data using ECC/retries — media may be aging; image soon.", BenchSeverity.Warning),
            0x02 => ("Device not ready", "Controller is enumerated but media is offline or not initialized.", BenchSeverity.Critical),
            0x03 => ("Media error", "Surface or NAND flash read/ECC failure.", BenchSeverity.Critical),
            0x04 => ("Hardware error", "Controller, bridge, head, or internal electronics fault.", BenchSeverity.Critical),
            0x05 => ("Illegal request", "Unsupported command or out-of-range parameter.", BenchSeverity.Info),
            0x06 => ("Unit attention", "Bus reset or media state changed.", BenchSeverity.Info),
            0x07 => ("Data protect / write-protected", "Media is locked read-only (often NAND wear protection).", BenchSeverity.Warning),
            0x0B => ("Aborted command", "Command aborted due to bus error, timeout, or power brownout.", BenchSeverity.Warning),
            _ => ("Vendor / extended SCSI sense", "Inspect raw SK/ASC/ASCQ against controller datasheet.", BenchSeverity.Info),
        };

        return new ScsiBenchDiagnosis(sk, asc, ascq, skName, summary, advice, sev);
    }

    /// <summary>Decodes a raw SCSI Sense Buffer (Fixed 0x70/0x71 or Descriptor 0x72/0x73).</summary>
    public static ScsiBenchDiagnosis? DecodeSenseBuffer(ReadOnlySpan<byte> sense)
    {
        if (sense.Length < 4)
            return null;

        byte responseCode = (byte)(sense[0] & 0x7F);
        if (responseCode is 0x70 or 0x71)
        {
            if (sense.Length < 14)
                return null;
            return Decode(sense[2], sense[12], sense[13]);
        }

        if (responseCode is 0x72 or 0x73)
            return Decode(sense[1], sense[2], sense[3]);

        return null;
    }

    /// <summary>Maps a Win32 error returned by read-only storage IOCTLs (e.g. CHECK_VERIFY2 / ReadFile) to SCSI Sense + bench advice.</summary>
    public static ScsiBenchDiagnosis DiagnoseWin32Error(int win32Error, bool isUsb) => win32Error switch
    {
        0 => Decode(0x00, 0x00, 0x00),
        19 => Decode(0x07, 0x27, 0x00),  // ERROR_WRITE_PROTECT
        21 or 1112 => Decode(0x02, 0x3A, 0x00), // ERROR_NOT_READY / ERROR_NO_MEDIA_IN_DRIVE
        23 => Decode(0x03, 0x11, 0x00),  // ERROR_CRC
        31 => Decode(0x04, 0x44, 0x00),  // ERROR_GEN_FAILURE
        121 => Decode(0x0B, 0x08, 0x01), // ERROR_SEM_TIMEOUT
        1110 => Decode(0x06, 0x28, 0x00), // ERROR_MEDIA_CHANGED
        1117 => new ScsiBenchDiagnosis(
            0x04, 0x08, 0x00, "HARDWARE ERROR",
            "I/O device error (Win32 1117)",
            isUsb
                ? "USB mass-storage I/O failure: common with dying NAND, unstable 3.3V rail, or USB bridge drop-out. Try slow-read skip imaging."
                : "Storage I/O device error: media defect, failing head, or interface fault. Image immediately using multi-pass rescue.",
            BenchSeverity.Critical),
        20 or 55 or 433 or 1167 => new ScsiBenchDiagnosis(
            0x06, 0x29, 0x00, "DISCONNECTED / BUS RESET",
            string.Create(CultureInfo.InvariantCulture, $"Device disconnected or vanished from bus (Win32 {win32Error})"),
            "Drive dropped off the bus mid-operation: suspect power sag, overheating controller, cracked USB plug/trace, or watchdog reset.",
            BenchSeverity.Critical),
        5 => new ScsiBenchDiagnosis(
            0x00, 0x00, 0x00, "ACCESS DENIED",
            "Access denied (Win32 5)",
            "Run SpectraDiskManager elevated as Administrator to query raw device handles.",
            BenchSeverity.Warning),
        _ => new ScsiBenchDiagnosis(
            0x04, 0x00, 0x00, "STORAGE ERROR",
            string.Create(CultureInfo.InvariantCulture, $"Win32 storage error {win32Error}"),
            "Check physical connections, power stability, and inspect sector reads in the Raw Hex Inspector.",
            BenchSeverity.Warning),
    };

    public static bool IsDisconnectWin32Error(int errorCode)
        => errorCode is 20 or 55 or 433 or 1167;
}
