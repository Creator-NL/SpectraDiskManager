# SpectraDiskManager Privacy Policy & Zero-Telemetry Commitment

**Effective Date:** Version 1.0  
**Project:** SpectraDiskManager (Biohazard Corp / Creator-NL)  
**Repository:** https://github.com/Creator-NL/SpectraDiskManager  

---

## 1. 100% Offline, Zero Telemetry, Zero Network Activity

SpectraDiskManager is designed for forensic disk inspection and hardware-bench recovery, where complete air-gapped operation matters:

* **Zero Network Calls:** SpectraDiskManager does not open sockets, make HTTP requests, check for updates online, or contact any remote server—ever.
* **Zero Telemetry & Analytics:** No crash reporters, usage metrics, drive serial collection, or identifiers leave your machine.
* **No Accounts or Licensing Servers:** Works completely offline on air-gapped recovery and bench PCs.

---

## 2. Local Files Created Only on Explicit User Action

SpectraDiskManager writes files **only** when you explicitly initiate an action and choose a destination:

* **Rescued Disk Images & Maps (`.img`, `.dd`, `.map`):** Written to the path you specify in the Bad-Sector Imager.
* **Extracted & Carved Files:** Written to the output folder you choose.
* **Exported Reports & Manifests (`.txt`, `.md`, `.json`, `.csv`, `.sha256`):** Saved only when you click an Export/Save button.
* **Pre-Repair Metadata Backups (`.bak`):** Automatically saved to `%USERPROFILE%\Documents\SpectraDiskManager\Backups\` immediately before applying a Phase 3 partition-table repair so you can roll back cleanly.
* **Practice Lab Images:** Created only when you click **Create Practice Image** or **Create Damaged-GPT Test Image**.

All data remains strictly on your local computer under your full control.
