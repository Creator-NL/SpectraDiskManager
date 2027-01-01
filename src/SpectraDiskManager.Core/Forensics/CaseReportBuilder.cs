using System.Globalization;
using System.Text;
using System.Text.Json;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Diagnostics;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.Imaging;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Core.Smart;

namespace SpectraDiskManager.Core.Forensics;

public sealed record CaseReportInput
{
    public required PhysicalDriveInfo Drive { get; init; }

    public SmartReport? Smart { get; init; }

    public UsbDeviceDiagnostics? UsbDiagnostics { get; init; }

    public DiskLayout? Layout { get; init; }

    public RescueMap? RescueMap { get; init; }

    public HashResult? Hash { get; init; }

    public ReadSpeedProfile? SpeedProfile { get; init; }
}

/// <summary>Exports a complete, structured forensic &amp; hardware-bench case dossier (Markdown + JSON).</summary>
public static class CaseReportBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string BuildMarkdown(CaseReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var d = input.Drive;
        var sb = new StringBuilder();
        sb.AppendLine("# SpectraDiskManager — Forensic & Hardware Bench Case Report");
        sb.AppendLine();
        sb.AppendLine($"- **Generated:** {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **Publisher:** Biohazard Corp · SpectraDiskManager v1.0 (Phase 3)");
        sb.AppendLine($"- **Device:** {d.DisplayName} (`{d.DevicePath}`)");
        sb.AppendLine($"- **Bus / Media:** {d.BusLabel} / {d.MediaKind}" + (d.IsSystemDisk ? " *(OS System Disk)*" : string.Empty));
        sb.AppendLine($"- **Serial / Firmware:** `{(string.IsNullOrWhiteSpace(d.SerialNumber) ? "-" : d.SerialNumber)}` / `{(string.IsNullOrWhiteSpace(d.Firmware) ? "-" : d.Firmware)}`");
        sb.AppendLine($"- **Capacity:** {ByteSize.Format(d.SizeBytes)} ({ByteSize.FormatDecimal(d.SizeBytes)} / {d.SizeBytes:N0} bytes)");
        sb.AppendLine($"- **Geometry:** {d.SectorCount:N0} sectors ({d.LogicalSectorSize} B logical / {d.PhysicalSectorSize} B physical)");
        sb.AppendLine($"- **Mounted Volumes:** {(d.VolumeLetters.Count > 0 ? string.Join(", ", d.VolumeLetters) : "None")}");
        sb.AppendLine();

        if (input.UsbDiagnostics is { } u)
        {
            sb.AppendLine("## USB & Controller Bench Diagnostics");
            sb.AppendLine($"- **Status:** {u.StatusSummary}");
            sb.AppendLine($"- **VID:PID / Vendor:** `{u.VidPid}` ({u.VendorName})");
            sb.AppendLine($"- **PNP ID:** `{u.PnpDeviceId}`");
            if (!string.IsNullOrEmpty(u.UsbParentPnpId))
                sb.AppendLine($"- **USB Parent:** `{u.UsbParentPnpId}`");
            if (!string.IsNullOrEmpty(u.VpdIdentifier))
                sb.AppendLine($"- **SCSI VPD 0x83:** `{u.VpdIdentifier}`");
            if (!string.IsNullOrEmpty(u.AdapterInfo))
                sb.AppendLine($"- **Adapter:** {u.AdapterInfo}");
            sb.AppendLine($"- **Write-Protect Lock:** {(u.IsWriteProtected == true ? "LOCKED READ-ONLY" : u.IsWriteProtected == false ? "Normal" : "Unknown")}");
            sb.AppendLine($"- **Bench Hint:** {u.ControllerHint}");
            if (u.SenseDiagnosis is { } s)
                sb.AppendLine($"- **SCSI Sense:** `{s.SenseCode}` ({s.SenseKeyName}) — {s.Summary} ({s.BenchAdvice})");
            sb.AppendLine();
        }

        if (input.Smart is { } sm)
        {
            sb.AppendLine("## S.M.A.R.T. Health Telemetry");
            sb.AppendLine($"- **Verdict:** **{sm.Health.Status}** ({sm.Source})");
            if (sm.TemperatureCelsius is int t)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **Temperature:** {t} °C"));
            if (sm.PowerOnHours is long poh)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **Power-On Hours:** {poh:N0} h"));
            foreach (var f in sm.Health.Findings)
                sb.AppendLine($"- [{f.Severity}] {f.Message}");
            sb.AppendLine();
        }

        if (input.Layout is { } layout)
        {
            sb.AppendLine("## Partition Table");
            sb.AppendLine($"- **Scheme:** {layout.SchemeLabel}");
            if (layout.DiskGuid is Guid g)
                sb.AppendLine($"- **Disk GUID:** `{g:D}`");
            if (layout.MbrDiskSignature is uint sig)
                sb.AppendLine($"- **MBR Signature:** `0x{sig:X8}`");
            foreach (var note in layout.Notes)
                sb.AppendLine($"- Note: {note}");
            sb.AppendLine();
            if (layout.Partitions.Count > 0)
            {
                sb.AppendLine("| # | Name | File System | Start LBA | End LBA | Size |");
                sb.AppendLine("| --- | --- | --- | ---: | ---: | ---: |");
                foreach (var p in layout.Partitions)
                {
                    string name = string.IsNullOrWhiteSpace(p.Name) ? p.TypeName : p.Name;
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {p.Number} | {name} | {FileSystemDetector.Describe(p.FileSystem)} | {p.StartLba:N0} | {p.EndLba:N0} | {ByteSize.Format(p.SizeBytes)} |"));
                }

                sb.AppendLine();
            }
        }

        if (input.SpeedProfile is { } sp)
        {
            sb.AppendLine("## Read-Speed Profile (Read-Only)");
            sb.AppendLine($"- **Average:** {ByteSize.FormatRate(sp.AverageBytesPerSecond)}  |  **Peak:** {ByteSize.FormatRate(sp.PeakBytesPerSecond)}  |  **Min:** {ByteSize.FormatRate(sp.MinBytesPerSecond)}");
            sb.AppendLine($"- **Diagnosis:** {sp.Diagnosis}");
            sb.AppendLine();
        }

        if (input.RescueMap is { } map && (map.BytesWith(BlockStatus.Finished) > 0 || map.BytesWith(BlockStatus.BadSector) > 0))
        {
            sb.AppendLine("## Bad-Sector Rescue Map Summary");
            sb.AppendLine($"- **Phase:** {map.CurrentPhase} (pass {map.CurrentPass})");
            sb.AppendLine($"- **Rescued:** {ByteSize.Format(map.BytesWith(BlockStatus.Finished))} / {ByteSize.Format(map.DeviceSize)}");
            sb.AppendLine($"- **Bad Sectors:** {ByteSize.Format(map.BytesWith(BlockStatus.BadSector))} across {map.CountBlocks(BlockStatus.BadSector):N0} area(s)");
            sb.AppendLine();
        }

        if (input.Hash is { } h)
        {
            sb.AppendLine("## Forensic Hashes");
            sb.AppendLine($"- **SHA-256:** `{h.Sha256Hex}`");
            sb.AppendLine($"- **MD5:** `{h.Md5Hex}`");
            sb.AppendLine($"- **Bytes Hashed:** {h.BytesHashed:N0} (read errors: {h.ReadErrors:N0})");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string BuildJson(CaseReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var model = new
        {
            generatedAt = DateTime.Now,
            company = "Biohazard Corp",
            product = "SpectraDiskManager",
            drive = new
            {
                input.Drive.Index,
                input.Drive.DevicePath,
                input.Drive.DisplayName,
                input.Drive.SerialNumber,
                input.Drive.Firmware,
                bus = input.Drive.BusLabel,
                media = input.Drive.MediaKind.ToString(),
                input.Drive.SizeBytes,
                input.Drive.LogicalSectorSize,
                input.Drive.PhysicalSectorSize,
                input.Drive.VolumeLetters,
                input.Drive.IsSystemDisk,
            },
            usbDiagnostics = input.UsbDiagnostics is null ? null : new
            {
                input.UsbDiagnostics.VidPid,
                input.UsbDiagnostics.VendorName,
                input.UsbDiagnostics.PnpDeviceId,
                input.UsbDiagnostics.UsbParentPnpId,
                input.UsbDiagnostics.ConfigManagerErrorCode,
                input.UsbDiagnostics.IsWriteProtected,
                input.UsbDiagnostics.VpdIdentifier,
                input.UsbDiagnostics.AdapterInfo,
                input.UsbDiagnostics.ControllerHint,
                sense = input.UsbDiagnostics.SenseDiagnosis,
            },
            smart = input.Smart is null ? null : new
            {
                input.Smart.Source,
                status = input.Smart.Health.Status.ToString(),
                input.Smart.TemperatureCelsius,
                input.Smart.PowerOnHours,
                findings = input.Smart.Health.Findings,
            },
            partitions = input.Layout?.Partitions.Select(p => new
            {
                p.Number,
                p.Name,
                p.TypeName,
                fileSystem = p.FileSystem.ToString(),
                p.StartLba,
                p.EndLba,
                p.SizeBytes,
            }),
            readSpeed = input.SpeedProfile is null ? null : new
            {
                input.SpeedProfile.AverageBytesPerSecond,
                input.SpeedProfile.PeakBytesPerSecond,
                input.SpeedProfile.MinBytesPerSecond,
                input.SpeedProfile.ErrorZones,
                input.SpeedProfile.Diagnosis,
            },
            hash = input.Hash,
        };
        return JsonSerializer.Serialize(model, JsonOptions);
    }
}
