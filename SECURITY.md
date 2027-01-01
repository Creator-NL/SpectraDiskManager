# SpectraDiskManager Security & Data-Safety Policy

**Project:** SpectraDiskManager  
**Maintainer:** Biohazard Corp / Creator-NL  
**Repository:** https://github.com/Creator-NL/SpectraDiskManager  

---

## 1. Security & Data-Safety Architecture

Because SpectraDiskManager accesses raw block devices (`\\.\PhysicalDriveN`), parses untrusted/corrupted file systems, and provides an isolated disk-repair lab, data safety and privilege boundaries are enforced directly in code and verified by automated CI tests:

1. **Compile-Time & Reflection-Enforced Read-Only Core:**
   - `SpectraDiskManager.Core.IO.IBlockDevice` contains **zero write members**.
   - `SpectraDiskManager.Platform.Windows.Interop.NativeMethods` imports **zero write APIs** and only allowlisted read/query IOCTLs (`GENERIC_READ` or query-only `0`).
   - Neither `Core` nor `Platform.Windows` references `SpectraDiskManager.Repair`.
   - Automated xUnit reflection tests (`SafetyAndBlockDeviceTests` and `Phase3RepairLabTests`) fail the build if any write API leaks into the read-only layers.
2. **Same-Disk Write Protection:**
   - `DevicePathGuard` refuses to direct recovered images, mapfiles, manifests, or extracted files to Win32 device namespace paths (`\\.\*`, `\\?\Volume*`, `GLOBALROOT`, reserved DOS device names).
   - `WindowsVolumeLocator` resolves the physical disk(s) backing any chosen output path and blocks writing rescued images or extracted files back onto the source physical drive.
3. **Isolated Phase 3 Repair & Write Lab Interlocks:**
   - Starts **locked** by default and automatically re-locks whenever switching drives.
   - **OS System Disk Hard Block:** `RepairSafetyGuard.EnsureNotSystemDisk` unconditionally refuses all write operations targeting the drive hosting `Environment.SystemDirectory` or `Windows` (at both UI and engine layers).
   - **Exact Typed Confirmation:** Every mutating operation requires typing an exact target confirmation phrase (`WRITE DISK N` or `WRITE IMAGE`).
   - **Automatic CRC-32 Rollback Backups:** Every partition-table repair saves a verified `.bak` snapshot of original metadata sectors before writing.
4. **Hardened Untrusted-Media Parsing:**
   - MBR/GPT, NTFS (`$MFT` + USA fixups), FAT12/16/32, exFAT, and 14 raw signature carvers enforce strict bounds checks, cluster-chain loop guards, recursion depth limits, and extraction path sanitization (blocking `..` path traversal).
5. **100% Offline Execution:**
   - SpectraDiskManager makes **zero** network requests.

---

## 2. Threat Model Summary

| Risk | Mitigation |
| :--- | :--- |
| Accidental modification of a failing source drive | Read-only `IBlockDevice` + `GENERIC_READ`-only `WindowsRawDisk` + reflection tests |
| Accidental wipe/repair of the Windows OS drive | Permanent OS system-disk hard block in `RepairSafetyGuard` + locked Repair Lab + typed confirmation |
| Writing rescued data over the failing source disk | `WindowsVolumeLocator` same-disk safety guard + `DevicePathGuard` |
| Malicious filenames inside corrupted FAT/NTFS/exFAT images | `SanitizeRelativePath` strips `..`, invalid characters, and prevents directory escape during extraction |
| Corrupt metadata write during partition repair | Non-destructive dry-run hex diff preview + automatic CRC-32 `.bak` pre-write snapshot + rollback |

---

## 3. Reporting a Security or Data-Safety Vulnerability

* **Do NOT report security vulnerabilities via public GitHub issues.**
* Submit reports privately via **GitHub Security Advisories**:  
  `https://github.com/Creator-NL/SpectraDiskManager/security/advisories`
* Or email **contact@biohazard-corp.nl** directly.

We aim to acknowledge reports within **48 hours** and provide an initial assessment within **5 business days**.
