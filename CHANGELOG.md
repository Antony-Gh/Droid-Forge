# Changelog

All notable changes to **DroidForge** are documented in this file.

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
