# Contributing to SpectraDiskManager

Thank you for your interest in contributing to **SpectraDiskManager**!

SpectraDiskManager is a 100% local, open-source Windows disk forensics, USB hardware bench diagnostics, bad-sector imaging, and isolated disk-repair workstation created by **Biohazard Corp / Creator-NL**.

---

## Core Architectural & Safety Principles

Every contribution must respect these non-negotiable rules:

1. **100% Free & Open Source (MIT):** No paywalls, locked features, or proprietary telemetry.
2. **100% Offline & Zero Telemetry:** SpectraDiskManager makes **zero** network connections of any kind. No phone-home pings, analytics, or external API calls will be accepted.
3. **Strict Read-Only Forensic Core:**
   - `SpectraDiskManager.Core` (`IBlockDevice`) must expose **zero write members**.
   - `SpectraDiskManager.Platform.Windows` (`NativeMethods`, `WindowsRawDisk`) must import **zero write APIs** and only query/read IOCTLs (`GENERIC_READ` or query-only `0`).
   - Neither `Core` nor `Platform.Windows` may ever reference `SpectraDiskManager.Repair`.
   - These invariants are enforced automatically by reflection in `SafetyAndBlockDeviceTests` and `Phase3RepairLabTests`.
4. **Isolated & Interlocked Writes Only:** Any feature that writes to media must live strictly inside `SpectraDiskManager.Repair`, enforce `RepairSafetyGuard.EnsureNotSystemDisk`, preview changes when applicable, and require explicit typed confirmation in the UI.
5. **Zero-Warning Builds:** `Directory.Build.props` enables `<Nullable>enable</Nullable>` and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.

---

## Development Prerequisites

- **OS:** Windows 10 (1809+) or Windows 11 (x64)
- **SDK:** Microsoft .NET 8.0 SDK (x64)
- **IDE:** Visual Studio 2022 (v17.8+) with *.NET desktop development*, Rider, or VS Code with C# Dev Kit
- **Installer (optional):** Inno Setup 6 (`ISCC.exe`) to run `build-package.ps1`

### Building & Testing

```powershell
git clone https://github.com/Creator-NL/SpectraDiskManager.git
cd SpectraDiskManager

# Build full solution (Release, zero warnings enforced)
dotnet build SpectraDiskManager.sln -c Release

# Run all xUnit tests (including read-only reflection guards)
dotnet test SpectraDiskManager.sln -c Release

# Build Inno Setup installer, Portable ZIP & SHA256SUMS.txt
.\build-package.ps1
```

> **Safe Testing:** Never test experimental changes against your OS drive. Use the built-in **Create Practice Image** and **Create Damaged-GPT Test Image** buttons to generate offline 16 MiB `.img` test images safely.

---

## Project Layout

- **`src/SpectraDiskManager.Core`**: Strictly read-only engine — block I/O, ATA/NVMe S.M.A.R.T., USB VID/PID & SPC-5 SCSI sense decoder, GNU `ddrescue` `RescueMap` & `RescueImager`, `BadSectorAnalyzer`, MBR/GPT + `LostPartitionScanner`, NTFS/FAT12-16-32/exFAT + `NtfsMftCarver`, 14-format `SignatureCarver`, `HashCalculator`, `ReadSpeedProfiler`, `CaseReportBuilder`, and `PracticeImageBuilder`.
- **`src/SpectraDiskManager.Platform.Windows`**: Strictly read-only Windows Win32 / WMI / CfgMgr32 device layer.
- **`src/SpectraDiskManager.Repair`**: Isolated Phase 3 write/repair module (`IWritableBlockDevice`, `WindowsWritableDisk`, `RepairSafetyGuard`, CRC-32 `.bak` metadata backup/rollback, `PartitionRepairPlanner`, `FakeCapacityTester`, `ImageCloner`, `DiskWiper`).
- **`src/SpectraDiskManager.App`**: WPF + WinForms dark cyberpunk UI (`net8.0-windows`, `PerMonitorV2`, `requireAdministrator`).
- **`tests/SpectraDiskManager.Tests`**: xUnit test suite.
- **`installer/` & `build-package.ps1`**: Inno Setup 6 packaging and release verification.

---

## Contact

- **GitHub Issues:** [https://github.com/Creator-NL/SpectraDiskManager/issues](https://github.com/Creator-NL/SpectraDiskManager/issues)
- **Official Website:** [https://biohazard-corp.nl](https://biohazard-corp.nl)
- **Direct Contact:** `contact@biohazard-corp.nl`
