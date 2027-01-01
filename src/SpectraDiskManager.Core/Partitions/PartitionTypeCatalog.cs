using System.Globalization;

namespace SpectraDiskManager.Core.Partitions;

public static class PartitionTypeCatalog
{
    public static readonly Guid EfiSystem = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    public static readonly Guid MicrosoftReserved = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    public static readonly Guid MicrosoftBasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    public static readonly Guid WindowsRecovery = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");

    private static readonly Dictionary<Guid, string> GptTypes = new()
    {
        [Guid.Empty] = "Unused",
        [EfiSystem] = "EFI System",
        [MicrosoftReserved] = "Microsoft Reserved",
        [MicrosoftBasicData] = "Microsoft Basic Data",
        [WindowsRecovery] = "Windows Recovery Environment",
        [new Guid("5808C8AA-7E8F-42E0-85D2-E1E90434CFB3")] = "Windows LDM Metadata",
        [new Guid("AF9B60A0-1431-4F62-BC68-3311714A69AD")] = "Windows LDM Data",
        [new Guid("E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D")] = "Windows Storage Spaces",
        [new Guid("558D43C5-A1AC-43C0-AAC8-D1472B2923D1")] = "Windows Storage Replica",
        [new Guid("21686148-6449-6E6F-744E-656564454649")] = "BIOS Boot",
        [new Guid("0FC63DAF-8483-4772-8E79-3D69D8477DE4")] = "Linux Filesystem",
        [new Guid("0657FD6D-A4AB-43C4-84E5-0933C84B4F4F")] = "Linux Swap",
        [new Guid("E6D6D379-F507-44C2-A23C-238F2A3DF928")] = "Linux LVM",
        [new Guid("A19D880F-05FC-4D3B-A006-743F0F84911E")] = "Linux RAID",
        [new Guid("933AC7E1-2EB4-4F13-B844-0E14E2AEF915")] = "Linux /home",
        [new Guid("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709")] = "Linux Root (x86-64)",
        [new Guid("BC13C2FF-59E6-4262-A352-B275FD6F7172")] = "Linux /boot (XBOOTLDR)",
        [new Guid("CA7D7CCB-63ED-4C53-861C-1742536059CC")] = "LUKS Encrypted",
        [new Guid("7C3457EF-0000-11AA-AA11-00306543ECAC")] = "Apple APFS",
        [new Guid("48465300-0000-11AA-AA11-00306543ECAC")] = "Apple HFS+",
        [new Guid("426F6F74-0000-11AA-AA11-00306543ECAC")] = "Apple Boot",
        [new Guid("516E7CB4-6ECF-11D6-8FF8-00022D09712B")] = "FreeBSD Data",
        [new Guid("516E7CBA-6ECF-11D6-8FF8-00022D09712B")] = "FreeBSD ZFS",
        [new Guid("FE3A2A5D-4F32-41A7-B725-ACCC3285A309")] = "ChromeOS Kernel",
        [new Guid("3CB8E202-3B7E-47DD-8A3C-7FF2A13CFCEC")] = "ChromeOS Root",
        [new Guid("6A898CC3-1DD2-11B2-99A6-080020736631")] = "ZFS / Solaris /usr",
    };

    private static readonly Dictionary<byte, string> MbrTypes = new()
    {
        [0x00] = "Empty",
        [0x01] = "FAT12",
        [0x04] = "FAT16 (<32 MB)",
        [0x05] = "Extended (CHS)",
        [0x06] = "FAT16",
        [0x07] = "NTFS / exFAT / HPFS",
        [0x0B] = "FAT32 (CHS)",
        [0x0C] = "FAT32 (LBA)",
        [0x0E] = "FAT16 (LBA)",
        [0x0F] = "Extended (LBA)",
        [0x11] = "Hidden FAT12",
        [0x12] = "OEM Recovery / Diagnostics",
        [0x14] = "Hidden FAT16 (<32 MB)",
        [0x16] = "Hidden FAT16",
        [0x17] = "Hidden NTFS / exFAT",
        [0x1B] = "Hidden FAT32",
        [0x1C] = "Hidden FAT32 (LBA)",
        [0x1E] = "Hidden FAT16 (LBA)",
        [0x27] = "Windows Recovery (hidden NTFS)",
        [0x42] = "Windows Dynamic Disk (LDM)",
        [0x82] = "Linux Swap",
        [0x83] = "Linux",
        [0x85] = "Linux Extended",
        [0x8E] = "Linux LVM",
        [0xA5] = "FreeBSD",
        [0xA6] = "OpenBSD",
        [0xA8] = "Apple UFS",
        [0xAB] = "Apple Boot",
        [0xAF] = "Apple HFS / HFS+",
        [0xEE] = "GPT Protective",
        [0xEF] = "EFI System (FAT)",
        [0xFB] = "VMware VMFS",
        [0xFD] = "Linux RAID",
    };

    public static string GetGptTypeName(Guid type)
        => GptTypes.TryGetValue(type, out var name) ? name : "Unknown (" + type.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant() + ")";

    public static string GetMbrTypeName(byte type)
        => MbrTypes.TryGetValue(type, out var name) ? name : "Unknown (0x" + type.ToString("X2", CultureInfo.InvariantCulture) + ")";

    public static bool IsExtendedMbrType(byte type) => type is 0x05 or 0x0F or 0x85;
}
