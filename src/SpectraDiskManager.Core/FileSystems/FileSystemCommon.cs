using System.Buffers.Binary;
using SpectraDiskManager.Core.IO;

namespace SpectraDiskManager.Core.FileSystems;

public enum FileSystemKind
{
    Unknown,
    Ntfs,
    Fat12,
    Fat16,
    Fat32,
    ExFat,
    ReFs,
    BitLocker,
    ExtFs,
}

public static class FileSystemDetector
{
    /// <summary>Identifies the file system from the first sectors of a volume (512 bytes minimum, 4096 recommended).</summary>
    public static FileSystemKind Detect(ReadOnlySpan<byte> boot)
    {
        if (boot.Length < 512)
            return FileSystemKind.Unknown;

        var oem = boot.Slice(3, 8);
        if (oem.SequenceEqual("NTFS    "u8))
            return FileSystemKind.Ntfs;
        if (oem.SequenceEqual("EXFAT   "u8))
            return FileSystemKind.ExFat;
        if (oem.SequenceEqual("-FVE-FS-"u8))
            return FileSystemKind.BitLocker;
        if (boot.Slice(3, 4).SequenceEqual("ReFS"u8))
            return FileSystemKind.ReFs;

        bool bootSig = boot[510] == 0x55 && boot[511] == 0xAA;
        if (bootSig && boot.Slice(82, 8).SequenceEqual("FAT32   "u8))
            return FileSystemKind.Fat32;
        if (bootSig && boot.Slice(54, 5).SequenceEqual("FAT12"u8))
            return FileSystemKind.Fat12;
        if (bootSig && (boot.Slice(54, 5).SequenceEqual("FAT16"u8) || boot.Slice(54, 8).SequenceEqual("FAT     "u8)))
            return FileSystemKind.Fat16;

        // FAT without a type string: validate the BPB numerically.
        if (bootSig && (boot[0] == 0xEB || boot[0] == 0xE9) && LooksLikeFatBpb(boot))
            return FatReader.ClassifyFat(boot);

        if (boot.Length >= 1082 && BinaryPrimitives.ReadUInt16LittleEndian(boot[1080..]) == 0xEF53)
            return FileSystemKind.ExtFs;

        return FileSystemKind.Unknown;
    }

    private static bool LooksLikeFatBpb(ReadOnlySpan<byte> boot)
    {
        ushort bps = BinaryPrimitives.ReadUInt16LittleEndian(boot[11..]);
        byte spc = boot[13];
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot[14..]);
        byte fats = boot[16];
        return bps is 512 or 1024 or 2048 or 4096 && spc != 0 && (spc & (spc - 1)) == 0 && reserved > 0 && fats is 1 or 2;
    }

    public static string Describe(FileSystemKind kind) => kind switch
    {
        FileSystemKind.Ntfs => "NTFS",
        FileSystemKind.Fat12 => "FAT12",
        FileSystemKind.Fat16 => "FAT16",
        FileSystemKind.Fat32 => "FAT32",
        FileSystemKind.ExFat => "exFAT",
        FileSystemKind.ReFs => "ReFS (not browsable)",
        FileSystemKind.BitLocker => "BitLocker encrypted",
        FileSystemKind.ExtFs => "ext2/3/4 (not browsable)",
        _ => "Unknown / RAW",
    };

    public static bool IsBrowsable(FileSystemKind kind)
        => kind is FileSystemKind.Ntfs or FileSystemKind.Fat12 or FileSystemKind.Fat16 or FileSystemKind.Fat32 or FileSystemKind.ExFat;
}

/// <summary>A byte range inside the volume. <see cref="VolumeOffset"/> of -1 denotes a sparse (all-zero) run.</summary>
public readonly record struct FsExtent(long VolumeOffset, long Length)
{
    public bool IsSparse => VolumeOffset < 0;
}

public sealed class FsEntry
{
    public required string Name { get; init; }

    public required string Path { get; init; }

    public bool IsDirectory { get; init; }

    public bool IsDeleted { get; init; }

    public long Size { get; init; }

    public DateTime? Created { get; init; }

    public DateTime? Modified { get; init; }

    /// <summary>MFT record number (NTFS) or first cluster (FAT / exFAT).</summary>
    public long Id { get; init; }

    public IReadOnlyList<FsExtent> Extents { get; init; } = [];

    /// <summary>Content of small NTFS files stored inside the MFT record.</summary>
    public byte[]? ResidentData { get; init; }

    /// <summary>Recovery remarks (e.g. "contiguity assumed", "compressed").</summary>
    public string? Note { get; init; }

    public bool CanExtract => !IsDirectory && (ResidentData is not null || Extents.Count > 0 || Size == 0);

    public string Extension => IsDirectory ? string.Empty : System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
}

public sealed class FsScanOptions
{
    public bool IncludeDeleted { get; init; } = true;

    public bool IncludeSystemFiles { get; init; }

    public int MaxEntries { get; init; } = 2_000_000;

    public int MaxDepth { get; init; } = 64;
}

public interface IFileSystemReader
{
    FileSystemKind Kind { get; }

    string VolumeLabel { get; }

    long ClusterSize { get; }

    long VolumeSize { get; }

    IReadOnlyList<KeyValuePair<string, string>> Details { get; }

    IReadOnlyList<FsEntry> ReadEntries(FsScanOptions options, IProgress<int>? progress, CancellationToken cancellationToken);

    /// <summary>Copies the entry's data (read-only from the volume) to <paramref name="destination"/>. Returns bytes written.</summary>
    long Extract(FsEntry entry, Stream destination, CancellationToken cancellationToken);
}

public abstract class FileSystemReaderBase(Stream volume) : IFileSystemReader
{
    protected Stream Volume { get; } = volume ?? throw new ArgumentNullException(nameof(volume));

    public abstract FileSystemKind Kind { get; }

    public abstract string VolumeLabel { get; }

    public abstract long ClusterSize { get; }

    public long VolumeSize => Volume.Length;

    public abstract IReadOnlyList<KeyValuePair<string, string>> Details { get; }

    public abstract IReadOnlyList<FsEntry> ReadEntries(FsScanOptions options, IProgress<int>? progress, CancellationToken cancellationToken);

    public long Extract(FsEntry entry, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(destination);
        if (entry.IsDirectory)
            throw new InvalidOperationException("Directories cannot be extracted as a file.");

        if (entry.ResidentData is { } resident)
        {
            int n = (int)Math.Min(resident.Length, entry.Size);
            destination.Write(resident, 0, n);
            return n;
        }

        long remaining = entry.Size;
        long written = 0;
        var buffer = new byte[256 * 1024];
        foreach (var extent in entry.Extents)
        {
            long extentLeft = Math.Min(extent.Length, remaining);
            long pos = extent.VolumeOffset;
            while (extentLeft > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunk = (int)Math.Min(buffer.Length, extentLeft);
                if (extent.IsSparse || pos >= Volume.Length)
                {
                    Array.Clear(buffer, 0, chunk);
                }
                else
                {
                    int got = Volume.ReadAtMost(pos, buffer.AsSpan(0, chunk));
                    if (got < chunk)
                        Array.Clear(buffer, got, chunk - got);
                    pos += chunk;
                }

                destination.Write(buffer, 0, chunk);
                extentLeft -= chunk;
                remaining -= chunk;
                written += chunk;
            }

            if (remaining <= 0)
                break;
        }

        return written;
    }

    protected static DateTime? FromDos(ushort date, ushort time, int tenMs = 0)
    {
        int year = 1980 + (date >> 9);
        int month = (date >> 5) & 0x0F;
        int day = date & 0x1F;
        int hour = time >> 11;
        int minute = (time >> 5) & 0x3F;
        int second = (time & 0x1F) * 2;
        if (month is < 1 or > 12 || day is < 1 or > 31 || hour > 23 || minute > 59 || second > 59)
            return null;
        try
        {
            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local).AddMilliseconds(tenMs * 10);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    protected static string CombinePath(string parent, string name) => parent.Length == 0 || parent == "\\" ? "\\" + name : parent + "\\" + name;
}

public static class FileSystemOpener
{
    /// <summary>Opens a browsable file system on <paramref name="volume"/>, or returns null if unsupported.</summary>
    public static IFileSystemReader? TryOpen(Stream volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        var boot = new byte[4096];
        int n = volume.ReadAtMost(0, boot);
        if (n < 512)
            return null;
        return FileSystemDetector.Detect(boot.AsSpan(0, n)) switch
        {
            FileSystemKind.Ntfs => new NtfsReader(volume),
            FileSystemKind.ExFat => new ExFatReader(volume),
            FileSystemKind.Fat12 or FileSystemKind.Fat16 or FileSystemKind.Fat32 => new FatReader(volume),
            _ => null,
        };
    }
}
