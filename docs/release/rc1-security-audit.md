# DroidForge `1.0.0-rc.1` Security, Physical Device & Release Installer Qualification Audit

**Release Candidate Status:** `1.0.0-rc.1` — **Track A (Physical Device — Samsung Galaxy S20 FE `SM-G780F`, Android 13) & Track B (Windows WiX v5 MSI + Portable ZIP Lifecycle) PASSED**. `v1.0.0` GA remains held only for clean macOS/Linux installer qualification, code-signing/notarization certificates, and dedicated disposable-device Fastboot/Unlock hardware qualification.

### Preserved Milestone Commit Traceability
- `94b55d3` — Phases 3–7 Implementation Baseline
- `52f52df` — RC1 Initial Security Hardening (`1.0.0-rc.1`)
- `5bf5748` — RC1 Host-Side Qualification Audit & Evidence Matrix
- `9433c6b` — Track A Physical Device Qualification (`SM-G780F`, Android 13) & Track B Windows WiX v5 MSI Lifecycle Verification
- `3da3191` — RC1 MSI RC→GA Upgrade Versioning, `32 MiB` Restore Readback Disclosure & GA Checklist (Accepted RC1 release-engineering checkpoint)
- **Code Freeze Checkpoint (`1.0.0-rc.1`)** — App Manager adaptive/vector & extensionless icon extraction + Samsung Deep Sleeping (`enabled=4`) launch fixes (`265/265` Debug & Release) + full 65-package transitive/native/ADB `THIRD-PARTY-NOTICES.md` packaging audit. Application source frozen for GA release operations.

---

## 1. Final 6 Technical Hardening Items Closed

1. **Cross-Platform Staging Permissions (`FirmwareCenterService`)**: On Unix (`!OperatingSystem.IsWindows()`), creates the firmware staging directory with `0700` and sets the staged archive read-only (`0400`) across SHA-256 verification and `fastboot` execution (restoring write permission only during `finally` cleanup); Windows holds an active `FileShare.Read` lock handle. *Note:* Unix `0700`/`0400` permissions restrict other users/processes but do not make a file immutable against its owning process; the primary guarantee remains the controlled private staging lifecycle and exact pre-execution SHA-256 verification.
2. **Live Session + Mode + Serial + Slot Verification (`FirmwareCenterService`)**: Verifies live `deviceRegistry` online Fastboot mode (`Bootloader`/`Fastbootd`) alongside live `GetBootloaderInfoAsync` (`ReportedSerial`, `Product`, `LockState`, `CurrentSlot`) immediately before flashing.
3. **No Auto-Retry After Failed/Partial Flash (`FirmwareCenterViewModel`)**: Immediately invalidates `CompatibilityReport = null` after any flash attempt so `Flash (Fastboot)` is disabled until the user explicitly re-runs 11-point validation and re-confirms.
4. **Backup Post-Restore Remote SHA-256 Readback (`BackupService`)**: For restored files `<= 32 MiB` (`BackupService.MaxRemoteHashReadbackBytes`), streams the restored file back from the device via `ReceiveFileAsync` into `Sha256CountingStream` (zero extra RAM/disk) and verifies actual content SHA-256 on the device. Larger files (`> 32 MiB`) undergo post-restore remote byte-size verification only and are explicitly counted and reported in `BackupRestoreSummary.SizeOnlyVerifiedFiles` and the UI banner rather than silently represented as cryptographically verified.
5. **Redaction Export Guardrail (`RepairCenterService`)**: All exported files (`health-report.json` and `logcat-*.txt`) unconditionally pass through `LogcatPrivacyRedactor.Redact`, verified by exact exported-file-list assertions.
6. **Actual Decompressed Byte Limits (`FirmwareArchiveInspector`)**: `ReadBoundedUtf8StrictAsync` enforces an actual-bytes-read ceiling (`512 KiB`) during decompression rather than trusting ZIP header `entry.Length` metadata alone.

---

## 2. Track A — Physical Device Qualification (`SM-G780F`, Android 13)

- **Hardware:** Samsung Galaxy S20 FE (`SM-G780F`, Android 13, USB ADB `transport_id:8`, serial redacted in logs/exports)
- **Harness:** [PhysicalRc1QualificationTests.cs](file:///E:/Projects/DroidForge/tests/DroidForge.Integration.Tests/PhysicalRc1QualificationTests.cs) (`DROIDFORGE_PHYSICAL_RC1=1`, strictly non-destructive, disposable sandbox `/sdcard/Download/.droidforge-rc1-qual-<guid>/`, zero firmware flashing, zero bootloader unlock, zero personal data touched).
- **Observed Results:**
  - **Gate 1 — Physical Backup & Restore:** Backed up 4 disposable files (ASCII, 0-byte empty, Unicode `تقرير-テスト.txt`, 256 KiB random binary = `262,256 bytes`), verified `4/4` via `VerifyBackupAsync` (`0` missing, `0` corrupted), deleted 1 remote file + mutated sentinel file, confirmed `PreviewRestoreAsync` (`3` existing / `1` new), verified `RestoreBackupAsync(SkipExisting)` restored missing `256 KiB` binary with **remote SHA-256 readback verification** while preserving sentinel untouched, verified `RestoreBackupAsync(OverwriteExisting)` restored sentinel with remote SHA-256 readback, verified `/data/data` blocked (`ValidationFailed`), verified cancellation, and verified manifest-only remote cleanup (`StatAsync` confirmed `.droidforge-rc1-qual-*` removed).
  - **Gate 2 — Physical Diagnostics & Privacy:** Ran real `RunHealthReportAsync` (`Score=66/100 (Warning)`, `7` live checks), captured real `Crash` and `Main` (`316` lines) `logcat` buffers, exported bundle from raw unredacted `Main` logcat + health report, and confirmed exported folder contained ONLY `["health-report.json", "logcat-main.txt"]` with **zero** occurrences of the real device serial in either file.
  - **Gate 4 — Read-Only Recovery/Unlock Safety Gates:** Confirmed `InspectBootloaderStatusAsync` honestly reports `IsInBootloaderMode == false` in System mode and blocks unlock execution without issuing any command; confirmed `SideloadOtaPackageAsync` rejects in System mode (`ValidationFailed`).

---

## 3. Track B — Windows WiX v5 MSI & Portable ZIP Qualification

- **Tooling:** `.NET 10.0.15` + WiX Toolset `v5.0.2+aa65968c` (`scripts/package-windows.ps1`, `tools/packaging/windows/Package.wxs`).
- **Real Packaging Defects Found & Fixed:**
  1. Initial MSI install placed binaries in `%LOCALAPPDATA%\DroidForge`, colliding with DroidForge's user AppData directory (`droidforge.db`, `settings.json`, `logs/`). Updated `Package.wxs` to install binaries cleanly under `%LOCALAPPDATA%\Programs\DroidForge`.
  2. Mapping `1.0.0-rc.1` to MSI `ProductVersion="1.0.0"` would collide with `1.0.0` GA under `<MajorUpgrade />`. Added `Resolve-MsiProductVersion` in `scripts/package-windows.ps1` mapping pre-release RCs strictly below GA (`1.0.0-rc.1` → `0.99.901`, `1.0.0-rc.2` → `0.99.902`, `1.0.0` GA → `1.0.0`).
- **Verified MSI Lifecycle & Upgrade/Downgrade Rules (`msiexec`):**
  - Silent Install (`/i ... /qn`): `ExitCode=0`, `%LOCALAPPDATA%\Programs\DroidForge\DroidForge.exe` created (`True`), Start Menu shortcut created (`True`).
  - Silent Repair (`/fa ... /qn`): `ExitCode=0`, executable verified (`True`).
  - **RC1 (`0.99.901`) → GA (`1.0.0`) MajorUpgrade**: `RC1_INSTALL=0`, `GA_UPGRADE=0`.
  - **GA (`1.0.0`) → RC1 (`0.99.901`) Downgrade Rejection**: `DOWNGRADE_BLOCK=1603` (blocked cleanly by `<MajorUpgrade />`).
  - Silent Uninstall (`/x ... /qn`): `ExitCode=0`, install directory cleanly removed (`False`), Start Menu shortcut cleanly removed (`False`), user AppData untouched.
- **Qualification Boundaries:**
  - Track A physical evidence applies specifically to the tested Samsung Galaxy S20 FE (`SM-G780F`, Android 13) and does not certify all Android OEMs/versions.
  - Destructive Fastboot flashing and Bootloader Unlock are explicitly documented as **advanced, gated, OEM-dependent, and not physically qualified** in `1.0.0-rc.1`.
  - Remaining off-host steps (macOS signing/notarization, Linux clean-VM `.deb`, Windows Authenticode signing, and dependency/license inventory) are tracked in [ga-release-checklist.md](file:///E:/Projects/DroidForge/docs/release/ga-release-checklist.md).

---

## 4. Full Qualification Evidence Matrix

| Gate / Risk | Requirement Audited | Exact Test / Command & Key Assertions | Result | Qualification Tier |
| :--- | :--- | :--- | :--- | :--- |
| **Gate 1 — Backup** | Manifest path traversal, duplicate/case collisions, single-open symlink check, corrupted overwrite protection, truncated restore | `ReleaseCandidateSecurityTests` (Backup tests) — asserts `ValidationFailed`, `CorruptedFiles == 1`, `SendCalls == 0`, untouched remote sentinel, and `RestoredFiles == 0` on truncation | **PASS** | Host Adversarial |
| **Gate 1 — Backup** | Physical device backup, independent SHA-256 verify, Skip/Overwrite restore + remote SHA-256 readback, restriction, cancel, manifest-only cleanup | `PhysicalRc1QualificationTests.Physical_TrackA_BackupRestoreDiagnosticsAndReadOnlySafetyGates` on Samsung Galaxy S20 FE (`SM-G780F`, Android 13) | **PASS** | **Physical Device** |
| **Gate 2 — Diagnostics** | Multiline/encoded/nested JSON/IPv6/MAC/Android-ID redaction + forced export redaction + exact bundle contents | `ReleaseCandidateSecurityTests` (Diagnostics tests) — asserts zero secret leakage across `health-report.json` & `logcat-*.txt`, exact file list | **PASS** | Host Adversarial |
| **Gate 2 — Diagnostics** | Real-device health report, `Crash`/`Main` `logcat`, and exported bundle privacy audit | `PhysicalRc1QualificationTests` on `SM-G780F` (`Score=66/100`, `7` checks, `316` Main lines, zero serial leakage in exported JSON/log) | **PASS** | **Physical Device** |
| **Gate 3 — Firmware** | ZIP traversal/actual-byte bounds, ambiguous board, disallowed partitions (`efs.img`), invalid A/B slot, live anti-TOCTOU swap/slot abort, locked staging copy, partial-flash audit, no auto-retry | `ReleaseCandidateSecurityTests` (Firmware tests) + `FirmwareCenterServiceTests` — asserts `TotalCalls == 0` on swap/slot shift, `INCOMPLETE / PARTIAL FLASH` logged on disconnect, UI clears `CompatibilityReport` | **PASS** | Host Adversarial |
| **Gate 3 — Firmware** | Real Fastboot flashing qualification | Dedicated disposable test device with recoverable stock firmware (no personal data) | **PENDING** | Disposable Hardware |
| **Gate 4 — Recovery & Unlock** | OTA ZIP safety, live product/serial/mode/ability checks, cancellation (`UnlockCalls == 0`), irreversibility warning, `OperationState.Failed` audit | `ReleaseCandidateSecurityTests` (Recovery/Unlock tests) + `RecoveryAndUnlockServiceTests` | **PASS** | Host Adversarial |
| **Gate 4 — Recovery & Unlock** | Physical read-only System-mode safety gates | `PhysicalRc1QualificationTests` on `SM-G780F` — confirms honest non-Bootloader reporting & blocked sideload/unlock | **PASS** | **Physical Device (Read-Only)** |
| **Gate 5 — Packaging (Win)** | Windows Release publish, portable ZIP, WiX v5 MSI build, SHA-256 checksums, silent install/repair/uninstall | `scripts/package-windows.ps1` + `msiexec /i`, `/fa`, `/x` (`ExitCode=0` across install/repair/uninstall, clean `%LOCALAPPDATA%\Programs\DroidForge` removal) | **PASS** | **Local Windows MSI Lifecycle** |
| **Gate 5 — Packaging (macOS/Linux)** | Signed/notarized macOS `.dmg`, Linux `.deb`/AppImage, clean-machine install/upgrade/uninstall across all 3 OSes | Requires clean Windows VM, macOS with Apple Developer ID, and Linux host | **PENDING** | Clean Multi-OS Matrix |
| **Gate 6 — Release Integrity** | Deterministic builds, `TreatWarningsAsErrors`, `NuGetAudit`, 265/265 Debug & Release tests, `THIRD-PARTY-NOTICES.md` bundled in all platform installers, clean Git traceability | `DroidForge.sln` Debug & Release (`265/265` passed, 0 warnings/errors) | **PASS** | Host CI / Local |
| **Gate 6 — Release Integrity** | Authenticode / Apple Developer ID signing, SBOM/provenance & `v1.0.0` GA tag | Pending release signing credentials & clean multi-OS / disposable-hardware gates | **PENDING** | Release Engineering |
