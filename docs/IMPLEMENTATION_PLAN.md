# SpectraDiskManager — Implementation Plan (v1.0 Complete)

**Company:** Biohazard Corp  
**Platform:** C# / .NET 8 (`net8.0` + `net8.0-windows`) · WPF + WinForms · PerMonitorV2 · `requireAdministrator`  
**Theme:** Dark Cyberpunk (`#090C14` background, `#00E5FF` cyan, `#B44CFF` purple/magenta accents — matching SpectraNetworkManager)

## Architecture & Safety Contract

- `SpectraDiskManager.Core` (`net8.0`): Strictly read-only forensic core (zero write members, zero reference to `Repair`).
- `SpectraDiskManager.Platform.Windows` (`net8.0`): Strictly read-only Win32/WMI/CfgMgr32 device layer (`GENERIC_READ` or query-only `0` access; zero write imports or mutating IOCTLs; zero reference to `Repair`).
- `SpectraDiskManager.Repair` (`net8.0`): Strictly isolated Phase 3 write/repair module with unconditional OS-system-disk hard blocks, volume lock/dismount, automatic CRC-32 `.bak` pre-write backups, and typed confirmation phrases.
- `SpectraDiskManager.App` (`net8.0-windows`): Cyberpunk WPF workstation with 7 tabs + portable self-contained publisher (`scripts/publish-portable.ps1`).
- `SpectraDiskManager.Tests` (`net8.0`): Comprehensive xUnit test suite including reflection guards.

## Phase 1 — Completed

- [x] Solution layout + `Directory.Build.props` (`Nullable=enable`, `TreatWarningsAsErrors=true`, `Biohazard Corp`)
- [x] Physical drive & USB enumerator + ATA / NVMe S.M.A.R.T. health reader + `.txt` export
- [x] Strictly read-only `\\.\PhysicalDriveN` raw disk reader (`GENERIC_READ` + `FILE_FLAG_NO_BUFFERING`) + Raw Hex Inspector
- [x] Resumable multi-pass bad-sector imager (`ddrescue` `.map` sidecar, Skip/Sweep/Trim/Scrape/Retry, Scan-Only mode, live interactive heatmap, same-disk write guard)
- [x] Read-only MBR/GPT parser (EBR extended chains + Backup GPT recovery) + NTFS / FAT12 / FAT16 / FAT32 / exFAT browser (live & deleted entries) + safe extraction
- [x] 14-format raw file signature carver with preview and extraction

## Phase 2 — Completed

- [x] **USB & Controller Diagnostics (Bench Mode):** CfgMgr32 PnP parent `VID:PID` resolution, 25+ flash/bridge vendor & PRAM/ROM controller hints, enumeration of errored USB devices (Code 10 / Code 43 / No Media even without `PhysicalDriveN`), read-only `CHECK_VERIFY2` / `IS_WRITABLE` / VPD `0x83` / Adapter queries, SPC-5 SCSI Sense-code decoder + bench advice, and real-time `WM_DEVICECHANGE` hot-plug & drop-out timeline.
- [x] **Deep Partition & File-System Recovery:** Read-only `LostPartitionScanner` (NTFS primary + backup boot sector derivation verified by `$MFT` `FILE` magic, FAT12/16/32, exFAT, ext2/3/4 superblocks) with instant read-only mounting, boot-sector-independent `NtfsMftCarver`, and `FilePreviewControl` rendering live image thumbnails, UTF-8/UTF-16 text, and hex.
- [x] **Imager, Impact & Evidence Upgrades:** Adaptive `ReversePass1`, `SlowReadThreshold` skipping, automatic disconnect/consecutive-error pause, bad-sector LBA CSV/JSON export, file-extent bad-sector integrity cross-referencing (`CLEAN` / `DAMAGED %` / `INCOMPLETE` + CSV export), single-pass streaming `SHA-256` + `MD5` forensic hasher with `.sha256` manifest export, and safe 16 MiB **Create Practice Image** generator.

## Phase 3 — Completed (Strictly Isolated Repair & Write Lab + Portable Deployment)

- [x] **Isolated `SpectraDiskManager.Repair` Module & Hard Interlocks:** Separate assembly (never referenced by `Core` or `Platform.Windows`), hard OS-system-disk block (`RepairSafetyGuard`), locked-by-default Repair Lab UI, per-operation typed confirmation dialog (`WRITE DISK N` / `WRITE IMAGE`), volume lock/dismount + `IOCTL_DISK_UPDATE_PROPERTIES`, and automatic CRC-32 `.bak` pre-write backups with rollback.
- [x] **Non-Destructive Partition Table Repair Preview & Execute:** Dry-run sector-by-sector hex diff for Primary GPT Restore from Verified Backup GPT, Rebuild GPT / MBR from Recovered Partitions, and `.bak` Rollback, plus 1-click **Create Damaged-GPT Test Image**.
- [x] **Fake-Capacity USB / SD Tester:** Quick Probe (seconds, detects wrap-around & black-hole counterfeit flash + estimates real NAND capacity) and Full Surface Verify (H2testw/f3-style full write/read-back check).
- [x] **Image-to-Disk Cloner & Secure Wipe:** Clone `.img`/`.dd` to replacement target with streaming SHA-256 read-back verification, plus Quick Header Reset (first/last 2 MiB), Full Zero-Fill, Zero+Verify, and CSPRNG Random Sanitize.
- [x] **Bench & Portability Upgrades:** Read-only 32-zone **Read-Speed Curve Profiler** + cyberpunk bar chart, full Markdown/JSON **Case Report Exporter**, and `scripts/publish-portable.ps1` for self-contained `win-x64` USB deployment to a dedicated test PC.
