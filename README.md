# SpectraDiskManager v1.0.0-beta.1 (Public Beta)

[![Status](https://img.shields.io/badge/Status-PUBLIC%20BETA%20%2F%20PRE--RELEASE-FFB020?style=flat-square&logo=github)](https://github.com/Creator-NL/SpectraDiskManager/releases)
[![Release](https://img.shields.io/badge/Release-v1.0.0--beta.1-00E676?style=flat-square&logo=github)](https://github.com/Creator-NL/SpectraDiskManager/releases)
[![CI](https://img.shields.io/badge/CI-.NET%208%20Build%20%26%20Tests-00E5FF?style=flat-square&logo=githubactions)](https://github.com/Creator-NL/SpectraDiskManager/actions)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-00D4FF?style=flat-square&logo=windows)](https://github.com/Creator-NL/SpectraDiskManager)
[![Framework](https://img.shields.io/badge/.NET-8.0%20WPF%20(Self--Contained)-B44CFF?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/License-MIT-F5A623?style=flat-square)](LICENSE)
[![Zero Telemetry](https://img.shields.io/badge/Privacy-100%25%20Offline%20%7C%20Zero%20Telemetry-00E5FF?style=flat-square)](docs/PRIVACY.md)

> [!CAUTION]
> **PUBLIC BETA (`v1.0.0-beta.1`) — READ BEFORE USE:**  
> This is an **early public beta** intended for testing, hardware bench work, and feedback—not yet a battle-tested stable release across all storage controllers.  
> - All forensic tabs (**Drive & S.M.A.R.T.**, **USB Bench**, **Bad-Sector Imager**, **Partitions & Files**, **Signature Carver**, **Raw Hex Inspector**) operate through a **strictly read-only** core enforced by automated reflection tests.  
> - The separate **⚠ Repair & Write Lab** tab starts **locked** and permanently hard-blocks your Windows OS drive, **but low-level disk writes can permanently erase data on non-system drives**. Always test first on a spare USB stick or the built-in **Create Practice Image** sandbox, and always back up critical data first.

**SpectraDiskManager** is a 100% local, offline, open-source Windows disk forensics, USB hardware-bench diagnostics, bad-sector imaging, and isolated disk-repair workstation built by **Biohazard Corp / Creator-NL**.

> [!TIP]
> 🌐 Showcase: **[https://biohazard-corp.nl/spectradiskmanager](https://biohazard-corp.nl/spectradiskmanager)**  
> 🏠 Official Hub: **[https://biohazard-corp.nl](https://biohazard-corp.nl)**

---

## 📸 Screenshots

### Lost Partition Recovery & Read-Only File Browser
![Lost Partition Recovery and Read-Only File Browser](assets/lost-partition-browser.png)

### Counterfeit Flash / Fake-Capacity USB Detection (1-Second Binary Search Probe)
![Fake-Capacity USB Detector](assets/fake-capacity-detector.png)

---

## 🧭 Feature Overview (7 Tabs)

### 1. 🩺 Drive & S.M.A.R.T.
- **Physical Drive & USB Enumerator:** Lists `\\.\PhysicalDriveN` devices (NVMe, SATA, HDD, USB, SD/MMC, virtual) using query-only handles with logical/physical sector geometry, mounted volumes, and OS system-disk tagging.
- **ATA & NVMe S.M.A.R.T. Health Reader:** Native **NVMe Health Log (`02h`)** via `IOCTL_STORAGE_QUERY_PROPERTY`, **ATA S.M.A.R.T.** via `IOCTL_STORAGE_PREDICT_FAILURE` + WMI `root\wmi` thresholds, health verdicts (`GOOD`, `CAUTION`, `CRITICAL / BAD`), temperature, power-on hours, and `.txt` export.
- **32-Zone Read-Speed Curve Profiler:** Strictly read-only sequential read probe across `0%..100%` of the disk with live neon bar chart to spot weak NAND zones or slow platter tracks before imaging.
- **Streaming Forensic Hasher:** Single-pass **SHA-256 + MD5** calculation over any physical drive or `.img` file with `.sha256` manifest export.
- **Case Report Exporter:** One-click Markdown or JSON dossier combining drive identity, S.M.A.R.T., USB/SCSI bench diagnostics, partition layout, read-speed profile, rescue map stats, and hashes.

### 2. 🔬 USB Bench & Diagnostics
- **VID:PID & Controller Family Hints:** Walks Windows PnP parent trees via `CfgMgr32` to extract USB `VID:PID`, vendor names (25+ flash & USB-SATA/NVMe bridge vendors), and counterfeit/ROM-mode hints (`VendorCo ProductCode`, Phison `PRAM`, Silicon Motion, Alcor, Chipsbank, JMicron, ASMedia, Realtek).
- **Failed USB Node Discovery:** Detects errored USB devices (**Code 10**, **Code 43 / Descriptor Failed**, **No Media**) even when Windows never assigns a `PhysicalDriveN`.
- **Read-Only SCSI Diagnostics:** Uses `IOCTL_STORAGE_CHECK_VERIFY2`, `IOCTL_DISK_IS_WRITABLE` (firmware/NAND read-only lock detection), SCSI VPD Page `0x83`, and a built-in **SPC-5 / SBC-4 SCSI Sense-Code Decoder** (`SK / ASC / ASCQ`).
- **Live Hot-Plug & Drop-Out Monitor:** Real-time `WM_DEVICECHANGE` timeline with millisecond timestamps and optional auto-refresh for probing flaky USB hardware on the bench.

### 3. 🧱 Bad-Sector Imager (GNU `ddrescue` Compatible)
- **Resumable Multi-Pass Rescue:** Pass 1 Skip-on-Error (forward or **Reverse Pass 1**), configurable **Slow-Read Skip** threshold, automatic pause on USB drop-out / consecutive errors, Pass 2 Sweep, edge Trimming, sector Scraping, and alternating forward/reverse Retries.
- **Atomic `.map` Sidecars:** Interchangeable with GNU `ddrescue` mapfiles so interrupted captures resume cleanly at the exact byte.
- **Live Interactive Sector Heatmap:** `WriteableBitmap`-backed real-time matrix with read-head cursor, hover LBA/byte telemetry, and click-to-jump into the Raw Hex Inspector.
- **Bad-Sector LBA Exporter & Same-Disk Guard:** Exports damaged LBA ranges to CSV/JSON and blocks writing images or maps back onto the source physical drive.

### 4. 📂 Partitions & Read-Only File Browser
- **MBR & GPT Parser:** Full primary + EBR extended/logical MBR chains, GPT with Primary & Backup CRC-32 validation (automatic recovery from Backup GPT when Primary GPT is damaged), and super-floppy detection, rendered on a proportional visual partition bar.
- **Lost Partition Scanner:** Sweeps disks and unallocated gaps for orphaned **NTFS Primary & Backup Boot Sectors** (verified by `$MFT` `FILE` magic), **FAT12/16/32**, **exFAT**, and **ext2/3/4 superblocks** with 1-click read-only mounting.
- **Read-Only NTFS / FAT12 / FAT16 / FAT32 / exFAT Browser:** Lists live and deleted entries (NTFS USA fixups, resident/fragmented/sparse runs, FAT LFN, exFAT `NoFatChain`), includes a boot-sector-independent **Deep NTFS MFT Carver**, cross-checks every file's physical extents against a rescue `.map` (`CLEAN` / `DAMAGED %` / `INCOMPLETE`), renders **Live Image / Text / Hex Previews**, and safely extracts files to another drive.

### 5. 🧩 Raw File Signature Carver
- Scans whole disks, partitions, or unallocated gaps for **14 format-aware signatures**: `JPEG`, `PNG`, `GIF`, `BMP`, `WebP`, `PDF`, `ZIP`/`DOCX`/`XLSX`/`PPTX`/`ODT`/`APK`/`JAR`, `OLE2`/`DOC`/`XLS`/`PPT`/`MSG`, `7z`, `WAV`, `AVI`, `MP4`/`MOV`/`HEIC`/`M4A`, `SQLite`, and `PE EXE`/`DLL`—with live image/text/hex preview and safe extraction.

### 6. 🔢 Raw Hex Inspector
- Strictly read-only `\\.\PhysicalDriveN` and `.img` sector viewer (`GENERIC_READ` + `FILE_FLAG_NO_BUFFERING`) with decimal/hex LBA jump, MBR/GPT/Last-LBA shortcuts, partition ownership readout, and bad-sector error reporting.

### 7. ⚠️ Repair & Write Lab (Strictly Isolated & Locked)
- Lives in its own isolated assembly (`SpectraDiskManager.Repair`), starts **locked** by default, permanently **hard-blocks the Windows OS System Disk**, requires typing an exact confirmation phrase (`WRITE DISK N` / `WRITE IMAGE`), locks/dismounts volumes before writing, and saves automatic **CRC-32 `.bak` pre-repair backups**:
  - **Partition Table Repair (Dry-Run Diff):** Byte-level hex diff preview before restoring a damaged Primary GPT from Backup GPT, rebuilding GPT/MBR from recovered partitions, or rolling back from `.bak`.
  - **Fake-Capacity USB / SD Tester:** 1-second binary-search **Quick Probe** (detects wrap-around & black-hole fake flash and pinpoints real NAND size) and exhaustive **Full Surface Verify**.
  - **Image-to-Disk Cloner:** Writes a rescued `.img`/`.dd` to a replacement drive with optional streaming **SHA-256 read-back verification**.
  - **Secure Wipe & Header Reset:** Quick Header Reset (first & last 2 MiB MBR/GPT), Full Zero-Fill, Zero+Verify, or CSPRNG Random Sanitize.

> [!TIP]
> **Safe Sandbox Practice Lab:** Click **Create Practice Image** (top bar) or **Create Damaged-GPT Test Image** (inside Repair Lab) to generate offline 16 MiB `.img` + `.map` lab images and try every single feature safely without touching a real disk!

---

## 🏗️ Architecture & Read-Only Safety Boundary

```mermaid
flowchart LR
    App["SpectraDiskManager.App (WPF + WinForms)"] --> Core["SpectraDiskManager.Core (Strictly Read-Only Engine)"]
    App --> Win["SpectraDiskManager.Platform.Windows (Strictly Read-Only Win32/WMI)"]
    App --> Repair["SpectraDiskManager.Repair (Isolated & Interlocked Write Lab)"]
    Win --> Core
    Repair --> Core
    Repair --> Win
    Tests["SpectraDiskManager.Tests (42 xUnit Tests + Reflection Guards)"] --> Core
    Tests --> Win
    Tests --> Repair
```

- **`SpectraDiskManager.Core`** (`net8.0`): Zero write members on `IBlockDevice`, zero dependency on `Repair`.
- **`SpectraDiskManager.Platform.Windows`** (`net8.0`): Zero write P/Invokes, allowlisted read/query IOCTLs only, zero dependency on `Repair`.
- **`SpectraDiskManager.Repair`** (`net8.0`): Isolated write engine with `RepairSafetyGuard.EnsureNotSystemDisk`, volume lock/dismount, and CRC-32 `.bak` rollbacks.
- **`SpectraDiskManager.Tests`** (`net8.0`): 42 xUnit tests including automated reflection checks enforcing the read-only boundary on every build.

---

## 📦 Installation & Building from Source

### Prebuilt Downloads (Windows 10 / 11 x64 — Self-Contained)
Download from **[GitHub Releases](https://github.com/Creator-NL/SpectraDiskManager/releases)** (no .NET installation required):
- **`SpectraDiskManager-v1.0.0-beta.1-Setup.exe`** — Windows installer (Inno Setup 6)
- **`SpectraDiskManager-v1.0.0-beta.1-Portable.zip`** — Portable archive ready to run from a USB bench stick
- **`SHA256SUMS.txt`** — SHA-256 verification checksums

### Build, Test & Package Locally
Requires **.NET 8.0 SDK (x64)** (and optionally **Inno Setup 6** for the `.exe` installer):

```powershell
git clone https://github.com/Creator-NL/SpectraDiskManager.git
cd SpectraDiskManager

# Build (Release, Nullable=enable, TreatWarningsAsErrors=true)
dotnet build SpectraDiskManager.sln -c Release

# Run all 42 xUnit tests & reflection safety guards
dotnet test SpectraDiskManager.sln -c Release

# Build Setup EXE, Portable ZIP & SHA256SUMS.txt in installer\output\
.\build-package.ps1
```

---

## 🔒 Privacy, Security & License

- **100% Offline & Zero Telemetry:** See [docs/PRIVACY.md](docs/PRIVACY.md).
- **Security & Data-Safety Policy:** See [SECURITY.md](SECURITY.md).
- **Contributing & Code of Conduct:** See [CONTRIBUTING.md](CONTRIBUTING.md) and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).
- **Accessibility:** See [ACCESSIBILITY.md](ACCESSIBILITY.md).
- **License:** [MIT License](LICENSE) — Copyright © 2026 **Creator-NL / Biohazard Corp**.
