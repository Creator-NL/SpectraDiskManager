using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using SpectraDiskManager.Core.Carving;
using SpectraDiskManager.Core.Devices;
using SpectraDiskManager.Core.Diagnostics;
using SpectraDiskManager.Core.FileSystems;
using SpectraDiskManager.Core.Formatting;
using SpectraDiskManager.Core.Imaging;
using SpectraDiskManager.Core.Partitions;
using SpectraDiskManager.Core.Smart;
using SpectraDiskManager.App.Interop;

namespace SpectraDiskManager.App.Models;

public sealed class DriveListItem
{
    public DriveListItem(PhysicalDriveInfo info)
    {
        Info = info;
    }

    public PhysicalDriveInfo Info { get; }

    public string Title => Info.IsImageFile
        ? Info.Model
        : string.Create(CultureInfo.InvariantCulture, $"Disk {Info.Index} — {Info.DisplayName}");

    public string Subtitle => Info.HasMedia
        ? string.Create(CultureInfo.InvariantCulture, $"{ByteSize.Format(Info.SizeBytes)} ({ByteSize.FormatDecimal(Info.SizeBytes)})  •  {Info.LogicalSectorSize}B/{Info.PhysicalSectorSize}B")
        : "No media inserted";

    public string VolumesText => Info.VolumeLetters.Count > 0
        ? string.Join(" ", Info.VolumeLetters)
        : Info.IsImageFile ? "RAW IMAGE" : "No mount";

    public string BusLabel => Info.BusLabel;

    public string SystemTag => Info.IsSystemDisk ? "SYS" : Info.IsRemovable ? "REM" : string.Empty;

    public bool HasSystemTag => !string.IsNullOrEmpty(SystemTag);

    public Brush BusBrush => Info.BusType switch
    {
        StorageBusType.Usb => new SolidColorBrush(Color.FromRgb(0xB4, 0x4C, 0xFF)),
        StorageBusType.Nvme => new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF)),
        StorageBusType.ImageFile => new SolidColorBrush(Color.FromRgb(0xFF, 0x2B, 0xD6)),
        _ => new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)),
    };
}

public sealed class SmartRow
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    public required string Current { get; init; }

    public required string Worst { get; init; }

    public required string Threshold { get; init; }

    public required string RawDisplay { get; init; }

    public required string RawHex { get; init; }

    public required string Status { get; init; }

    public required Brush StatusBrush { get; init; }

    public static SmartRow FromAta(SmartAttribute a) => new()
    {
        Id = "0x" + a.IdHex,
        Name = a.Name,
        Type = a.TypeLabel,
        Current = a.Current.ToString(CultureInfo.InvariantCulture),
        Worst = a.Worst.ToString(CultureInfo.InvariantCulture),
        Threshold = a.Threshold == 0 ? "-" : a.Threshold.ToString(CultureInfo.InvariantCulture),
        RawDisplay = a.RawDisplay,
        RawHex = a.RawHex,
        Status = a.Status,
        StatusBrush = a.Status switch
        {
            "FAILING" => new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60)),
            "Warning" or "Failed in past" or "Old-age limit" => new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20)),
            _ => new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)),
        },
    };

    public static SmartRow FromNvme(int index, KeyValuePair<string, string> kv) => new()
    {
        Id = string.Create(CultureInfo.InvariantCulture, $"NV{index:D2}"),
        Name = kv.Key,
        Type = "NVMe Log 02h",
        Current = "-",
        Worst = "-",
        Threshold = "-",
        RawDisplay = kv.Value,
        RawHex = "-",
        Status = kv.Key.Contains("Error", StringComparison.OrdinalIgnoreCase) && !kv.Value.StartsWith('0')
            ? "Warning"
            : kv.Key.Contains("Critical Warning", StringComparison.OrdinalIgnoreCase) && !kv.Value.Contains("(none)", StringComparison.Ordinal)
                ? "FAILING"
                : "OK",
        StatusBrush = kv.Key.Contains("Critical Warning", StringComparison.OrdinalIgnoreCase) && !kv.Value.Contains("(none)", StringComparison.Ordinal)
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60))
            : kv.Key.Contains("Error", StringComparison.OrdinalIgnoreCase) && !kv.Value.StartsWith('0')
                ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20))
                : new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF)),
    };
}

public sealed class PartitionRow
{
    public PartitionRow(PartitionEntry entry)
    {
        Entry = entry;
    }

    public PartitionEntry Entry { get; }

    public int Number => Entry.Number;

    public string Name => string.IsNullOrWhiteSpace(Entry.Name) ? Entry.TypeName : Entry.Name;

    public string TypeName => Entry.TypeName;

    public string FileSystem => FileSystemDetector.Describe(Entry.FileSystem);

    public bool IsBrowsable => FileSystemDetector.IsBrowsable(Entry.FileSystem);

    public string StartLba => Entry.StartLba.ToString("N0", CultureInfo.InvariantCulture);

    public string EndLba => Entry.EndLba.ToString("N0", CultureInfo.InvariantCulture);

    public string Size => ByteSize.Format(Entry.SizeBytes);

    public string Flags
    {
        get
        {
            var parts = new List<string>();
            if (Entry.IsActive) parts.Add("Active");
            if (Entry.IsLogical) parts.Add("Logical");
            if (Entry.Scheme == PartitionScheme.Gpt && Entry.GptAttributes != 0)
                parts.Add("0x" + Entry.GptAttributes.ToString("X", CultureInfo.InvariantCulture));
            return parts.Count == 0 ? "-" : string.Join(", ", parts);
        }
    }
}

public sealed class FsEntryRow
{
    public FsEntryRow(FsEntry entry, FileImpactEntry? impact = null)
    {
        Entry = entry;
        Impact = impact;
    }

    public FsEntry Entry { get; }

    public FileImpactEntry? Impact { get; }

    public string Status => Entry.IsDeleted ? "DELETED" : "LIVE";

    public Brush StatusBrush => Entry.IsDeleted
        ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20))
        : new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF));

    public string ImpactText => Impact is null
        ? "-"
        : Impact.Status switch
        {
            FileImpactStatus.Damaged => string.Create(CultureInfo.InvariantCulture, $"DAMAGED ({Impact.DamagedPercent:0.0}%)"),
            FileImpactStatus.Incomplete => "INCOMPLETE",
            _ => "CLEAN",
        };

    public Brush ImpactBrush => Impact is null
        ? new SolidColorBrush(Color.FromRgb(0x7E, 0x8E, 0xB5))
        : Impact.Status switch
        {
            FileImpactStatus.Damaged => new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60)),
            FileImpactStatus.Incomplete => new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20)),
            _ => new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)),
        };

    public string Kind => Entry.IsDirectory ? "DIR" : "FILE";

    public string Name => Entry.Name;

    public string Path => Entry.Path;

    public string Size => Entry.IsDirectory ? "<DIR>" : ByteSize.Format(Entry.Size);

    public string Modified => Entry.Modified?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-";

    public string Id => Entry.Id.ToString("N0", CultureInfo.InvariantCulture);

    public string Note => Entry.Note ?? string.Empty;
}

public sealed class CarvedFileRow
{
    private readonly int _sectorSize;

    public CarvedFileRow(CarvedFile file, int sectorSize)
    {
        File = file;
        _sectorSize = Math.Max(512, sectorSize);
    }

    public CarvedFile File { get; }

    public int Index => File.Index;

    public string Category => File.Category;

    public string TypeName => File.TypeName;

    public string SuggestedName => File.SuggestedFileName(_sectorSize);

    public string OffsetHex => "0x" + File.AbsoluteOffset.ToString("X10", CultureInfo.InvariantCulture);

    public string StartLba => (File.AbsoluteOffset / _sectorSize).ToString("N0", CultureInfo.InvariantCulture);

    public string Size => ByteSize.Format(File.Length);

    public string Precision => File.Estimated ? "Estimated" : "Exact";
}

public sealed class SignatureOption : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public SignatureOption(FileSignature signature)
    {
        Signature = signature;
    }

    public FileSignature Signature { get; }

    public string Label => $"{Signature.Name} (.{Signature.Extension})";

    public string Category => Signature.Category;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class CarveScopeOption
{
    public required string Label { get; init; }

    public required long StartOffset { get; init; }

    public required long Length { get; init; }

    public override string ToString() => Label;
}

public sealed class LogRow
{
    public LogRow(DateTime time, ImagingLogLevel level, string message)
    {
        Timestamp = time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        Level = level.ToString().ToUpperInvariant();
        Message = message;
        LevelBrush = level switch
        {
            ImagingLogLevel.Error => new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60)),
            ImagingLogLevel.Warning => new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20)),
            ImagingLogLevel.Success => new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)),
            _ => new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xFF)),
        };
    }

    public string Timestamp { get; }

    public string Level { get; }

    public string Message { get; }

    public Brush LevelBrush { get; }
}

public sealed class UsbBenchRow
{
    public UsbBenchRow(UsbDeviceDiagnostics diag)
    {
        Diagnostics = diag;
    }

    public UsbDeviceDiagnostics Diagnostics { get; }

    public string Status => Diagnostics.StatusSummary;

    public Brush StatusBrush => Diagnostics.ConfigManagerErrorCode != 0 || Diagnostics.SenseDiagnosis?.Severity == BenchSeverity.Critical
        ? new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60))
        : Diagnostics.IsWriteProtected == true || Diagnostics.SenseDiagnosis?.Severity == BenchSeverity.Warning
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20))
            : new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76));

    public string VidPid => Diagnostics.VidPid;

    public string Vendor => Diagnostics.VendorName;

    public string Name => Diagnostics.FriendlyName;

    public string DiskPath => Diagnostics.DevicePath ?? "(no PhysicalDrive)";

    public string WriteProtect => Diagnostics.IsWriteProtected switch
    {
        true => "LOCKED RO",
        false => "Normal",
        null => "-",
    };

    public string SenseCode => Diagnostics.SenseDiagnosis?.SenseCode ?? "-";

    public string ControllerHint => Diagnostics.ControllerHint;
}

public sealed class HotPlugEventRow
{
    public HotPlugEventRow(HotPlugEvent evt)
    {
        Time = evt.Timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        VidPid = evt.VidPid;
        Message = evt.Summary;
        EventType = evt.Kind switch
        {
            HotPlugEventKind.UsbArrived => "USB IN",
            HotPlugEventKind.UsbRemoved => "USB OUT",
            HotPlugEventKind.DiskArrived => "DISK IN",
            HotPlugEventKind.DiskRemoved => "DISK OUT",
            _ => "PNP BUS",
        };
        EventBrush = evt.Kind switch
        {
            HotPlugEventKind.UsbArrived or HotPlugEventKind.DiskArrived => new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)),
            HotPlugEventKind.UsbRemoved or HotPlugEventKind.DiskRemoved => new SolidColorBrush(Color.FromRgb(0xFF, 0x38, 0x60)),
            _ => new SolidColorBrush(Color.FromRgb(0xB4, 0x4C, 0xFF)),
        };
    }

    public string Time { get; }

    public string EventType { get; }

    public Brush EventBrush { get; }

    public string VidPid { get; }

    public string Message { get; }
}

public sealed class LostPartitionRow
{
    public LostPartitionRow(LostPartitionCandidate candidate)
    {
        Candidate = candidate;
    }

    public LostPartitionCandidate Candidate { get; }

    public string State => Candidate.AlreadyInPartitionTable ? "IN TABLE" : "LOST / ORPHAN";

    public Brush StateBrush => Candidate.AlreadyInPartitionTable
        ? new SolidColorBrush(Color.FromRgb(0x7E, 0x8E, 0xB5))
        : new SolidColorBrush(Color.FromRgb(0xFF, 0x2B, 0xD6));

    public string FileSystem => FileSystemDetector.Describe(Candidate.FileSystem);

    public string Source => Candidate.Source;

    public string StartLba => Candidate.StartLba.ToString("N0", CultureInfo.InvariantCulture);

    public string EndLba => Candidate.EndLba.ToString("N0", CultureInfo.InvariantCulture);

    public string Size => ByteSize.Format(Candidate.SizeBytes);

    public string Label => string.IsNullOrWhiteSpace(Candidate.VolumeLabel) ? "-" : Candidate.VolumeLabel;

    public string Detail => Candidate.Detail;
}
