# Changelog

All notable changes to **DroidForge** are documented in this file.

## [1.0.0-rc.1] — 2026-12-02 (Release Candidate 1 — Phases 2–7 + Security Audit Hardening)

### Security & Release Candidate Hardening (`1.0.0-rc.1`)

- **Backup & Restore**: Added strict manifest relative-path containment (`TryResolveContainedArchivePath`), host symlink/reparse-point blocking, and post-restore remote byte-size verification.
- **Diagnostics & Repair**: Expanded `LogcatPrivacyRedactor` to cover URL credentials, query secrets, multiline HTTP Authorization/Cookie/API-key headers, JSON/KV secrets, MAC addresses, and IPv6; enforced mandatory redaction on exported diagnostic bundles.
- **Firmware Center**: Added ZIP path-traversal and decompression-bomb guards, fail-closed checks for non-allowlisted partitions (`efs`/`persist`/etc.), missing board manifests, bootloader version mismatches, and invalid A/B slot configurations, plus live anti-TOCTOU Fastboot identity & SHA-256 revalidation immediately before flashing.
- **Recovery & Bootloader Unlock**: Added OTA ZIP traversal/bomb guards, explicit OEM-signature and irreversibility disclosures, and live anti-TOCTOU Fastboot product/lock/`get_unlock_ability` revalidation immediately before unlocking.
- **Qualification Report**: Added `docs/release/rc1-security-audit.md` and adversarial regression suite (`ReleaseCandidateSecurityTests`).

### Added in Phase 7 (Cross-Platform Packaging & Release Automation)

- **Windows Packaging**: Added WiX Toolset v5 installer template (`tools/packaging/windows/Package.wxs`), MSIX manifest template (`AppxManifest.xml.template`), and `scripts/package-windows.ps1` (self-contained publish, portable `.zip`, optional WiX `.msi`, optional Authenticode signing, and `SHA256SUMS.txt`).
- **macOS Packaging**: Added CoreCLR Hardened Runtime entitlements (`tools/packaging/macos/entitlements.plist`) and `scripts/package-macos.sh` (`.app` bundle assembly, `codesign`, `notarytool`, `.dmg`, and `SHA256SUMS.txt`).
- **Linux Packaging**: Added Debian package control template (`tools/packaging/linux/DEBIAN/control.template`) and `scripts/package-linux.sh` (`.tar.gz`, `.deb`, and `SHA256SUMS.txt`).
- **Release CI Pipeline**: Added `.github/workflows/release.yml` for tag-triggered cross-platform build, test verification, and artifact publishing.

### Added in Phase 6 (Recovery Center & Bootloader Unlock Center)

- **Recovery Center**: Added OTA `.zip` SHA-256 & payload/metadata validator, confirmation-gated `adb sideload`, controlled Recovery/Sideload reboot transitions, `/tmp/recovery.log` inspection, and official OEM hardware recovery entry guides.
- **Bootloader Unlock Center**: Added read-only Fastboot lock and `flashing get_unlock_ability` inspection, official OEM unlock policy/portal guidance, and multi-step audited `fastboot flashing unlock` (Advanced Mode + data-erasure acknowledgment + Critical confirmation; never bypasses FRP/MDM/locks).

### Added in Phase 5 (Firmware Center)

- **Local Firmware Library & Inspector**: SQLite-backed `firmware_packages` and `firmware_history`, streaming SHA-256 verification, and pure-.NET `.zip`/`.img` manifest & partition inspector (`android-info.txt`, `META-INF/com/android/metadata`, `payload.bin`).
- **11-Point Pre-Flash Compatibility Validator & Audited Flasher**: Enforces 11 hard/advisory checks (archive integrity, allowlisted partitions, device binding, manufacturer/model/board match, variant, region, anti-rollback, battery >= 50%, unlocked Fastboot state) before allowing Advanced Mode + Critical confirmation Fastboot flashing.

### Added in Phase 4 (Diagnostics & Repair Center)

- **Multi-Point Device Health Report**: Evaluates `/data` & `/sdcard` storage thresholds, battery level/thermal state, Package Manager responsiveness, uptime, and security patch age with SQLite persistence (`diagnostic_reports`).
- **Privacy-Filtered Logcat & Maintenance**: Added `IAdbDiagnosticsClient`, `LogcatPrivacyRedactor` (masks emails, non-loopback IPs, tokens, IMEIs, and serials), bundle export, and confirmation-gated non-destructive maintenance workflows (`pm trim-caches`, ADB restart, controlled reboots).

### Added in Phase 3 (Backup & Restore Center)

- **Verified Selective Shared-Storage Backups**: Preset and custom `/sdcard` backup jobs with streaming per-file SHA-256 manifests (`manifest.json`), canonical root hashing, `.droidforge-incomplete` interruption markers, SQLite persistence (`backups` / `backup_files`), standalone archive integrity verification, restore previews (`New` vs `Exists`), and confirmation-gated selective restore (`SkipExisting` / `OverwriteExisting`).

### Added in Phase 2 (File Manager & Application Manager)

- **File Manager & Transfer Queue**: Explorer-style Android storage browser, multi-selection, drag-and-drop Copy/Move, image/video thumbnails, file opening, SQLite-persisted transfer queue with disconnect recovery & SHA-256 verification.
- **Application Manager**: User/system package management, pure-.NET AXML/ARSC icon & real label extraction (including R8-obfuscated and split APKs with priority selected-app loading), `dumpsys` inspector, Open App launch, single/split APK install, export, disable, force-stop, and uninstall.

## [0.1.0] — 2026-12-01 (Rebrand to DroidForge + Phase 1 & Phase 1.5)

### Rebranding (DroidLab → DroidForge)

- **Official Product Identity**: Rebranded the solution, all 12 projects/namespaces (`DroidForge.*`), executable (`DroidForge`), CI artifacts, packaging templates, and documentation to **DroidForge** (*Control. Diagnose. Engineer.*).
- **Visual Identity & Assets**: Created original geometric vector emblem (`droidforge-logo.svg`), multi-size PNGs (`16`–`512`), native multi-frame `droidforge.ico`, refined dark graphite + cyan/blue/violet workstation theme, and About DroidForge section.
- **Backward-Compatible User Data Migration**: Added `LegacyDataMigrator` (SQLite online `BackupDatabase` + `PRAGMA integrity_check`) and `DROIDFORGE_DATA_DIR` / `DROIDLAB_DATA_DIR` compatibility so existing pre-rebranding DroidLab databases, settings, and logs transition safely without deleting legacy backups.

### Added in Phase 1.5 (Connection Engine)

- **Fastboot Engine (`IFastbootClient`)**: Implemented `FastbootParsers` and `FastbootClient` for `fastboot devices -l` enumeration, Bootloader vs. userspace `Fastbootd` classification, read-only `getvar all` + per-variable fallback queries across `stderr`/`stdout`, and confirmation-gated `fastboot -s <serial> reboot [bootloader]`.
- **USB Hot-Plug Monitoring (`IUsbMonitor`)**: Implemented `WindowsUsbMonitor` (`Win32 WM_DEVICECHANGE` via `HWND_MESSAGE` + `RegisterDeviceNotificationW`), `LinuxUsbMonitor` (`/dev/bus/usb` `inotify` watcher), and `AutoRefreshCoordinator` 400 ms event debouncing.
- **Wireless Debugging & Network ADB**: Added `NetworkEndpoint` and redacted `PairingCode` value objects, `adb mdns check` / `adb mdns services` LAN discovery, ephemeral `adb pair` workflow, and verified `adb connect` / `adb disconnect` controls in Connection Center.
- **Expanded Device Telemetry & Diagnostics**: Added bootloader lock state, verified boot state, OEM unlock support, active A/B slot, baseband, Linux kernel release, `/storage/emulated` shared storage, and Fastboot/USB/mDNS diagnostics.

### Added in Phase 1 (Foundation & Working MVP)

- **Architecture & Build**: Layered .NET 10 solution (`Core`, `Platform`, `Application`, `Infrastructure`, `Modules`, `Desktop`) with Central Package Management, deterministic builds, `TreatWarningsAsErrors`, and `NuGetAudit`.
- **Avalonia Desktop UI**: Dark workstation theme, 12-section sidebar navigation, unified Normal Mode and Advanced Mode toggle, active device context header pill, status bar, and modal confirmation overlay.
- **ADB Engine & Central Operation Engine**: Safe `SafeProcessRunner`, multi-location tool discovery, `adb devices -l`, explicit `-s <serial>` targeting, lifecycle state machine, per-device locks, SQLite + Dapper persistence, Serilog rolling file logs, and `.zip` diagnostic export.
