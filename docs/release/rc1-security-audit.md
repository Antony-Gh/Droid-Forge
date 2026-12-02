# DroidForge `1.0.0-rc.1` Security & Release Qualification Audit

**Baseline Commit:** `94b55d3`  
**Release Status:** **Release Candidate (`1.0.0-rc.1`)** — `v1.0.0` GA intentionally held pending physical hardware & multi-OS installer qualification.

---

## 1. Security Hardening Completed in `1.0.0-rc.1`

### Gate 1 — Phase 3: Backup & Restore (`BackupService`)

- **Manifest Path-Traversal Containment:** Added `TryResolveContainedArchivePath`, rejecting `..`, `.`, rooted paths, drive letters (`:`), and NUL bytes in both `LoadManifestFromDiskAsync` (import/preview/restore) and `VerifyBackupAsync`.
- **Host Symlink / Reparse-Point Rejection:** Both `VerifyBackupAsync` and `RestoreBackupAsync` inspect `FileAttributes.ReparsePoint` and block local symlinks inside backup folders to prevent host file exfiltration.
- **Post-Restore Integrity Verification:** `RestoreBackupAsync` re-stats the remote destination after `SendFileAsync` and fails the entry if the remote file is missing or truncated.

### Gate 2 — Phase 4: Diagnostics & Repair (`LogcatPrivacyRedactor`, `RepairCenterService`)

- **Expanded Multiline Redaction:** Redacts URL embedded credentials (`user:pass@`), sensitive query parameters (`access_token`, `api_key`, `password`, `sig`, `session`, etc.), HTTP headers (`Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`, `X-Auth-Token`, `Proxy-Authorization`), JSON/KV secrets, Bearer/Basic/JWT tokens, emails, MAC addresses, non-loopback IPv4/IPv6 addresses, 15–20 digit IMEI/IMSI/ICCID values, and the target device's own serial.
- **Forced Export Redaction Safeguard:** `ExportDiagnosticsBundleAsync` unconditionally re-applies `LogcatPrivacyRedactor.Redact` whenever an unredacted capture is exported, ensuring diagnostic bundles never accidentally leak raw secrets.

### Gate 3 — Phase 5: Firmware Center (`FirmwareArchiveInspector`, `FirmwareCenterService`)

- **ZIP Path-Traversal & Decompression-Bomb Protection:** Enforces strict ZIP entry path validation, max entry count (`20,000`), max total uncompressed bytes (`32 GiB`), bounded metadata reads (`512 KiB`), and high compression-ratio bomb detection (`> 100:1` for entries `>= 10 MiB`).
- **Fail-Closed 11-Point Compatibility Validator:**
  - Blocks ANY archive containing non-allowlisted partition images (e.g. `efs.img`, `persist.img`, `nvram.img`).
  - Fails closed if a Fastboot update ZIP lacks an `android-info.txt` board/product constraint.
  - Fails closed if `require version-bootloader=` mismatches the device's live Fastboot bootloader version.
  - Fails closed if an A/B device (`slot-count >= 2`) reports an invalid/empty `current-slot`.
  - Explicitly states that SHA-256 verifies local file integrity only — **not** OEM cryptographic authenticity or device compatibility.
- **Live Anti-TOCTOU Pre-Flash Revalidation:** Immediately after Critical user confirmation and right before invoking `fastboot`, `FlashVerifiedPackageAsync` re-queries live `IFastbootClient.GetBootloaderInfoAsync` (verifying `Product` and `LockState == Unlocked`) and re-hashes the archive on disk, aborting and recording an audit trail entry if anything drifted.

### Gate 4 — Phase 6: Recovery & Bootloader Unlock (`RecoveryCenterService`, `UnlockCenterService`)

- **OTA ZIP Safety & Signature Disclosure:** Applies identical ZIP path-traversal and bomb guards to OTA `.zip` validation, re-verifies SHA-256 immediately before `adb sideload`, and explicitly discloses that OEM cryptographic signature enforcement happens exclusively inside Android Recovery on the device.
- **Irreversibility Disclosure & Live Anti-TOCTOU Pre-Unlock Revalidation:** Explicitly states in prerequisites, UI acknowledgment, and Critical modal that unlocking is **not** cleanly reversible (permanent user data wipe, potential permanent OEM eFuse trip, and another factory reset on relock). Re-queries live `GetBootloaderInfoAsync` + `QueryUnlockAbilityAsync` right before sending `fastboot flashing unlock`.

---

## 2. Qualification Gate Status (Host vs. Physical Hardware)

| Gate | Host / Adversarial Tests | Physical / Clean-OS Qualification Required Before `1.0.0` GA |
| :--- | :--- | :--- |
| **1. Backup & Restore** | **PASS** (path traversal, tamper, incomplete marker, Skip/Overwrite, truncated restore) | Real-device backup, disconnect recovery, independent SHA-256 verify, and restore on physical Android hardware |
| **2. Diagnostics & Repair** | **PASS** (health scoring, adversarial multiline redaction, forced export redaction) | Real-device `logcat` collection & manual inspection of exported bundle on physical device |
| **3. Firmware Center** | **PASS** (ZIP traversal/bomb, disallowed partitions, fail-closed A/B/board checks, live TOCTOU abort) | Dedicated recoverable test device with no personal data; **do not qualify on personal daily-driver hardware** |
| **4. Recovery & Unlock** | **PASS** (OTA ZIP safety, sideload mode gate, live pre-unlock TOCTOU abort, irreversibility disclosures) | Read-only Fastboot `getvar` & `get_unlock_ability` verification first; unlock only on dedicated disposable test hardware |
| **5. Cross-Platform Packaging** | **Windows portable ZIP + SHA256SUMS verified locally**; templates/XML validated | Clean-machine install/upgrade/uninstall/launch verification on Windows, macOS (Developer ID + notarization), and Linux (`.deb`) |
| **6. Release Integrity** | **PASS** (`NuGetAudit` enabled, `TreatWarningsAsErrors`, deterministic builds, clean Git tree) | Final code-signing certificates, SBOM/provenance attestation, and signed Git tag for `v1.0.0` |
