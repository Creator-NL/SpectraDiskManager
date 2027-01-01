# SpectraDiskManager v1.0.0-beta.1 (Pre-Release)

> **Beta / Pre-Release Notice:** Core recovery, lost-partition scanning, deleted-file extraction, NVMe/ATA S.M.A.R.T., streaming SHA-256 verification, fake-capacity USB detection, and header resets have been verified on real hardware and 42 automated tests. Because low-level disk tools interact directly with raw storage media, this first public release is marked **Pre-release** while broader hardware feedback (USB-SATA bridges, 4Kn disks, large NTFS volumes) is gathered. **Always back up important data before using any tool inside the Repair & Write Lab.**

## Highlights

- **Strictly Read-Only Forensic Core (`SpectraDiskManager.Core` + `Platform.Windows`):** Raw `\\.\PhysicalDriveN` access uses `GENERIC_READ` + `FILE_FLAG_NO_BUFFERING` only, enforced by automated reflection tests.
- **Physical Drive & USB Enumerator + S.M.A.R.T.:** Native NVMe Health Log (`02h`), ATA `IOCTL_STORAGE_PREDICT_FAILURE` + WMI thresholds, 32-zone read-only **Read-Speed Curve Profiler**, single-pass streaming **SHA-256 + MD5** hashing (`.sha256` manifest), and full Markdown/JSON **Case Report** export.
- **USB Bench & Diagnostics:** CfgMgr32 PnP `VID:PID` resolution, 25+ controller & counterfeit (`VendorCo ProductCode`, Phison `PRAM`, SMI) hints, failed Code 10/43 USB detection even without `PhysicalDriveN`, read-only `CHECK_VERIFY2` / `IS_WRITABLE` / VPD `0x83` probes, SPC-5 SCSI sense-code decoder, and live `WM_DEVICECHANGE` hot-plug & drop-out monitor.
- **Resumable Multi-Pass Bad-Sector Imager:** GNU `ddrescue`-compatible `.map` sidecar, Skip-on-Error, Reverse Pass 1, Slow-Read Skip, disconnect auto-pause, Trim/Scrape/Retry passes, live interactive `WriteableBitmap` sector heatmap, bad-LBA CSV/JSON export, and file-extent integrity cross-check.
- **Deep Read-Only Recovery & Signature Carver:** MBR (primary + EBR) & GPT (with Backup GPT fallback), **Lost Partition Scanner** (NTFS primary & backup boot sectors, FAT12/16/32, exFAT, ext2/3/4), read-only NTFS / FAT / exFAT browser (live & deleted files), boot-sector-independent **Deep NTFS MFT Carver**, 14-format raw **Signature Carver**, and live **Image / Text / Hex Preview**.
- **Isolated & Locked Repair & Write Lab (`SpectraDiskManager.Repair`):** Hard OS-system-disk blocks, typed confirmation phrases, automatic CRC-32 `.bak` pre-repair backups & rollback, dry-run hex diff for Primary GPT Restore / GPT & MBR Rebuild, **Fake-Capacity USB/SD Tester** (1-second binary-search Quick Probe + H2testw-style Full Verify), Image-to-Disk Cloner with SHA-256 verification, and Secure Wipe / Header Reset.
- **Safe Offline Practice Lab:** 1-click **Create Practice Image** and **Create Damaged-GPT Test Image** so anyone can test every feature on 16 MiB `.img` files without touching a real drive.

## Downloads (Self-Contained Windows 10/11 x64 — No .NET Install Required)

- **`SpectraDiskManager-v1.0.0-beta.1-Setup.exe`** — Inno Setup 6 installer (`lzma2/ultra64`)
- **`SpectraDiskManager-v1.0.0-beta.1-Portable.zip`** — Unpack and run anywhere (USB bench stick friendly)
- **`SHA256SUMS.txt`** — SHA-256 verification checksums
