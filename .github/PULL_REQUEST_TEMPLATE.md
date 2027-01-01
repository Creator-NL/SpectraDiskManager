## Description

Please include a summary of the change and which issue it addresses.

Fixes #(issue)

---

## Type of Change

- [ ] Bug fix (non-breaking change which fixes an issue)
- [ ] New feature (non-breaking change which adds functionality)
- [ ] Parser / file signature / USB vendor catalog addition
- [ ] Performance optimization
- [ ] Documentation update

---

## How Has This Been Tested?

- [ ] Automated tests passed (`dotnet test SpectraDiskManager.sln -c Release`)
- [ ] Build succeeded with zero warnings (`TreatWarningsAsErrors=true`)
- [ ] Tested on Practice Lab image (`Create Practice Image` / `Create Damaged-GPT Test Image`) or real hardware

---

## Safety & Architecture Checklist

- [ ] **Read-Only Core Integrity:** `SpectraDiskManager.Core` and `SpectraDiskManager.Platform.Windows` remain 100% strictly read-only (zero write members, zero write P/Invokes, zero reference to `SpectraDiskManager.Repair`).
- [ ] **Repair Lab Safety:** Any mutating operation lives strictly in `SpectraDiskManager.Repair`, enforces `RepairSafetyGuard.EnsureNotSystemDisk`, and requires explicit user confirmation.
- [ ] **Zero Telemetry:** Zero network calls, tracking, or analytics were introduced.
- [ ] **Unit Tests:** Added xUnit tests proving the new behavior or fix.
