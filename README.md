<p align="center">
  <img src="docs/assets/droidforge-logo.svg" alt="DroidForge emblem" width="96" height="96" />
</p>

# DroidForge

**Control. Diagnose. Engineer.**

A modern cross-platform Android device management and engineering workstation built with **.NET 10** and **Avalonia UI**.

DroidForge is an independent software product designed for everyday Android users, servicing technicians, and engineers who need reliable, transparent, security-first device diagnostics and maintenance powered by official Android Platform-Tools (`adb` and `fastboot`).

---

## Implemented Capabilities (`v8.5.0` on `master`; All 12 Modules Active + Incremental Diff Backups, App Manager Batch Audit/Enable/Rollback, Transfer Queue ETA/Pause-Resume, Multi-Device Mirror Grid, Batch Fastboot `flash-all`, UI Click-to-Tap, Virtual Display, Zstd/Incremental `payload.bin`, AVB0 Inspector, Fleet Telemetry/Comparison, AES-256-GCM Backups, Dynamic `super`, ARM64 CI & Full CLI Parity)

- **Unified Dual-Mode Workstation, Theme Selection, Live i18n & Global Command Palette (`Ctrl+K`)**:
  - **Normal Mode** (default): Adaptive **Dark**, **Light**, and **System** theme support (`Dark` graphite UI `#090D14` / `#101724` or Light mode in Settings), collapsible sidebar, multi-device cards, guided empty/unauthorized/offline states, auto-dismiss toasts, `Ctrl+K` Global Command Palette, modal `Escape` dismissal + keyboard focus trapping, `AutomationProperties` accessibility labels, live reactive 5-culture `.resx` UI localization (`en`, `es`, `fr`, `de`, `ar` with Arabic RTL layout and `LeftToRight` technical surface pinning) without restart, Dark/Light contrast and responsive layout polish, and confirmation-gated actions.
  - **Advanced Mode**: Instant header switch exposing resolved tool paths, ADB protocol version, USB hot-plug monitor status, searchable `getprop` & `fastboot getvar` inspector, allowlisted TCP `adb forward` / `adb reverse` port forwarding manager with built-in/saved presets and auto-refresh, `--bypass-low-target-sdk-block` Android 14+ legacy APK installation (confirmation-gated), system package removal/restore (`cmd package install-existing`), technical error details, live structured log stream, and guarded servicing operations (Fastboot flashing / audited bootloader unlock).
- **Unified ADB, Fastboot, Root Toolkit, Samsung Odin & Companion APK (`DFCP/1` `v8.5.0`)**:
  - Automatic discovery and validation for `adb`, `fastboot`, optional external `scrcpy`, optional `heimdall`, and optional user-verified LGPL-2.1 FFmpeg (installed on demand in Settings with explicit LGPL-2.1 consent and 64-hex SHA-256 verification; never bundled).
  - Strictly allowlisted opt-in **Root Toolkit** (`IRootAccessService` / `IRootMaintenanceClient`) for Magisk/KernelSU/APatch non-intrusive probing, explicit `su -c id` verification, read-only Magisk Zygisk / DenyList & AVB / A-B boot-slot diagnostics (`RootSecurityDiagnosticsParser`), module toggle/remove/install, `boot`/`init_boot` partition extraction, guided `init_boot`/`boot.img` Magisk/KernelSU patching & Odin/Fastboot staging (`IBootPatchStagingService` / `BootImageInspector` / pure-.NET AOSP `payload.bin` `CrAU` + XZ/BZ2/Zstd/`SOURCE_COPY` extractor `PayloadBinExtractor` / `AvbVBMetaInspector`), `/data/user/0` private app backup & SELinux-preserving restore, App Manager read-only `shared_prefs/*.xml` & pure-.NET SQLite 3 header/`sqlite_schema` inspector (`RootAppPrivateDataParser`), confirmation-gated Root File Browser mode, kernel `dmesg` diagnostics, and full `droidforge-cli root` headless parity; plus **Samsung Odin / Download Mode** (`ISamsungOdinService` / `SamsungFirmwareSafetyParser` / `SamsungBinaryPitParser` / `LokeProtocolCodec` / Heimdall & Cross-Platform Native `ODIN`/`LOKE` via Windows WinUSB + Linux/macOS `libusb-1.0`) `.tar`/`.tar.md5`/`.lz4`/binary `.pit` (`0x12349876`) verification, `SW REV` anti-rollback protection, live/offline PIT partition diff, OS-guided Heimdall/WinUSB/`libusb-1.0` readiness advisor, per-chunk flash progress reporting (`SamsungFlashProgress`), selectable `Auto`/`HeimdallCli`/`NativeLokeUsb` transport, `BL`/`AP`/`CP`/`CSC`/`HOME_CSC`/`PIT` flashing, read-only CSC/Knox diagnostics, and full `droidforge-cli odin` headless parity (no FRP/lock bypasses).
  - First-party clean-room Kotlin/AndroidX Android companion module ([android/DroidForgeCompanion](android/DroidForgeCompanion), `v8.5.0` / `versionCode = 80500`, Release-only R8 minification) implementing loopback `localabstract` **DFCP/1** mutual HMAC-SHA256 sessions with concurrent-client protection, idle timeouts, `companion.logs` diagnostics export, live battery/thermal/storage/power telemetry (`companion.telemetry`) feeding both Device Manager 5s auto-refresh and Dashboard Fleet Telemetry tiles + Side-by-Side Device Comparison (`DeviceDiffAdvisor`), bi-directional PC <-> Phone clipboard sync (`clipboard.get` / `clipboard.set`), persisted SAF backup folder access, battery-optimization readiness status, signer fingerprint pinning/installation in Connection Center & Settings, companion-accelerated `PimSyncService` & `BackupService` exports (including streaming 64 KiB `DFENC1` AES-256-GCM encrypted backup archives, with automatic standard ADB fallback), and an embedded clean-room `app_process` screen and audio mirroring server (`H.264`/`H.265` video with dynamic orientation encoder reconfiguration + `--new-display` headless Virtual Display support + multi-device simultaneous mirror grid & synchronized broadcast touch/keys + zero-reencode FFmpeg `.mp4`/`.mkv` stream recording `FfmpegMirrorRecorder` + instant lossless PNG snapshot capture + selectable **PC Speakers** `REMOTE_SUBMIX` AAC-LC ADTS forwarding or native **Phone Speaker** playback, live audio routing hot-switch, inline + pop-out + taskbar/titlebar-preserving `F11` Full Screen `MirrorPopoutWindow` viewports, multi-device mirror target switcher, live FPS/codec/resolution telemetry HUD, capture-synchronized touch, multi-language/Arabic keyboard + `Shift+Enter` input, smooth interpolated scroll, viewport APK/file drag-and-drop upload, navigation keys, display power, and `IClipboard` paste sync).
  - Unified enumeration (`System`, `Recovery`, `Sideload`, `Rescue`, `Bootloader`, `Fastbootd`), event-driven ADB daemon tracking (`host:track-devices-l`), SQLite `device_sessions` history, native USB hot-plug monitors (Win32 `WM_DEVICECHANGE`, Linux `AF_NETLINK` + `inotify` fallback, macOS `IOKit` with polling fallback & clean teardown), license-gated `dl.google.com` Platform-Tools downloader, Android 11+ Wireless Debugging (`mdns`, `pair`, `connect`, QR code pairing), Android 8–10 USB-to-Wi-Fi bridge (`adb tcpip 5555` + `adb usb` revert with unencrypted-LAN disclosure), provider-agnostic optional companion helper detection & layered X.509 signer verification (`DF-REQ-08` Option B; never required or bundled), OEM/transport `DeviceQuirkAdvisor`, and allowlisted Developer Quick Toggles & Window Inspector.
- **Phase 2, 8 & 9 — File Manager & Application Manager**:
  - Explorer-style Android storage browser with multi-select, drag-and-drop Copy/Move, image/video thumbnails, file opening, and a SQLite-persisted Transfer Queue with retry/recovery and SHA-256 verification.
  - Application Manager with pure-.NET AXML/ARSC icon & real label extraction (including R8-obfuscated and split APKs), Pre-Install Local APK Inspector for `.apk`/`.apks`/`.xapk`/`.apkm` bundles (with `< API 24` targetSdk warnings), priority selected-app loading, Open App launch, Android 15+ `--archived` filter (gated by SDK level), complete **split-APK `.apks` bundle export** & single `.apk` atomic export, searchable read-only **AppOps summary** (`cmd appops get`), `pm clear` / runtime `pm grant` / `pm revoke`, confirmation-gated uninstall, reversible `--user 0` system package restore (`cmd package install-existing`) via Undo Journal / Advanced Mode UI, curated OEM Debloater Catalog (`Safe`/`Optional`/`Caution`), batch Safe catalog debloat, reusable `DeviceProfile` JSON export/import, Multi-Device Fleet Batch Runner with JSON/CSV reporting, and SQLite Universal Undo Journal rollback.
- **Phase 3 & 9 — Backup, Restore & USB-Only PIM Exporter**:
  - Selective shared-storage backups with versioned `manifest.json`, per-file SHA-256 checksums, incomplete-archive detection, standalone integrity verification, restore previews (`New` vs `Exists`), and confirmation-gated selective restore.
  - Consent-gated, USB-only Contacts, SMS & Call-Log exporter (`PimSyncService`) producing atomic SHA-256 JSON and companion CSV spreadsheets with zero SQLite PII retention.
- **Phase 4 & 8 — Diagnostics, Streaming Logcat, Memory Info, Screenshots, Bugreports & scrcpy**:
  - Multi-point device health reports persisted in SQLite, **read-only RAM & top process diagnostics** (`dumpsys meminfo`) and **frame-jank profiling** (`dumpsys gfxinfo framestats`) included in exported diagnostic bundles (`meminfo.json` + `meminfo.txt`, `frame-jank.txt`), bounded Android 10+ **Perfetto system trace capture** (`.perfetto-trace`), live streaming 10,000-entry `Logcat` ring-buffer viewer with structured filters (`tag:`, `-tag:`, `pid:`, `package:`, `level:`), built-in/saved filter presets, **Crash/ANR diagnostics extraction** (`dumpsys dropbox`, `exit-info`, crash buffer), privacy redaction, lossless PNG screenshots (`exec-out screencap -p`), audited `adb bugreport` `.zip` archives, and external unbundled `scrcpy` mirroring/recording controls (including version-gated `--no-audio` and `--new-display` virtual display options).
- **Phase 5 — Firmware Center**:
  - Local firmware archive library with streaming SHA-256 verification, partition/OTA manifest inspection, an **11-point pre-flash compatibility validator**, allowlisted Fastboot flashing (Advanced Mode + Critical confirmation), and SQLite audit history.
- **Phase 6 — Recovery Center & Bootloader Unlock Center**:
  - Recovery Center with OTA `.zip` SHA-256/payload validation, audited `adb sideload`, `/tmp/recovery.log` inspection, and OEM recovery entry guides.
  - Bootloader Unlock Center with read-only Fastboot lock & `get_unlock_ability` inspection, official OEM unlock policies, and multi-step audited `fastboot flashing unlock` (never bypasses FRP, account locks, screen locks, or MDM).
- **Phase 7 & 9 — Headless CLI, Cross-Platform Packaging & CI Automation**:
  - Headless `droidforge-cli` (`DroidForge.Cli`) supporting `devices`, `info`, `health`, `packages`, `packages-export`, `packages-batch`, `forward`, `meminfo`, `screenshot`, `bugreport`, `install`, `fleet-run`, `files`, `backup`, `payload`, `companion`, `fastboot-layout`, `fastboot-batch`, `firmware-hash`, `firmware-avb`, `profile` (`--jank`), `perfetto`, `ui-dump`, `ui-tap`, `deep-link`, `root`, `odin`, `recovery`, `unlock`, `logs` (`logcat|app|crashes`), `settings`, `wireless`, `preset`, and `pim export` with `--json` parity, `--confirm-destructive` critical/data-loss gates, and deterministic exit codes.
  - Packaging templates and scripts shipping both `DroidForge` and `droidforge-cli` for Windows (`.zip`, WiX v5 `.msi` with optional opt-in user-scoped `PATH` registration, MSIX manifest, Authenticode signing), macOS (`.app` with strict `Contents/Resources` vs `Contents/MacOS` layout, Hardened Runtime entitlements, `notarytool`, `.dmg`), Linux (`.tar.gz`, `.deb`), plus consolidated `.github/workflows/ci.yml` and `release.yml` (stripped `.pdb`s).
- **Command Safety, Auditing & Persistence**:
  - Safe process execution via `ProcessStartInfo.ArgumentList` (`SafeProcessRunner`), explicit `-s <serial>` binding, central `OperationEngine` with per-device locks and modal confirmations, shared `AtomicFileWriter` persistence, versioned SQLite migrations, deferred runtime log sink with legacy fallback alignment, and non-destructive `DroidLab -> DroidForge` migration.

---

## Repository Structure

```text
DroidForge/
├── DroidForge.sln
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
├── src/
│   ├── DroidForge.Core/            # Pure domain models, value objects, Result<T>, port interfaces
│   ├── DroidForge.Platform/        # Windows, macOS, and Linux OS abstractions & legacy path discovery
│   ├── DroidForge.Application/     # OperationEngine, DeviceRegistry, Diagnostics, Settings, UseCases
│   ├── DroidForge.Infrastructure/  # SafeProcessRunner, Adb/Fastboot clients, USB monitors, SQLite, Serilog
│   ├── DroidForge.Modules/         # Feature descriptors & safety boundaries for all 12 sections
│   ├── DroidForge.Desktop/         # Avalonia 11.3 MVVM desktop UI, graphite theme, vector emblem & icons
│   └── DroidForge.Cli/             # Headless CLI automation entrypoint (droidforge-cli)
├── android/DroidForgeCompanion/    # Clean-room Kotlin/AndroidX companion & app_process mirroring APK (Release R8)
├── tests/
│   ├── DroidForge.Core.Tests/
│   ├── DroidForge.Platform.Tests/
│   ├── DroidForge.Application.Tests/
│   ├── DroidForge.Infrastructure.Tests/
│   ├── DroidForge.Integration.Tests/
│   ├── DroidForge.Desktop.Tests/
│   └── DroidForge.Cli.Tests/
├── docs/                           # Architecture, ADRs, protocols, security, testing, release & Phase 2 plan
├── scripts/                        # Local .NET 10 SDK bootstrap & Windows publish scripts
├── tools/                          # Bundled adb/fastboot notes & OS packaging templates/icons
└── .github/workflows/              # Windows, Linux, macOS build & test CI pipelines
```

---

## Quick Start

### 1. Prerequisites

- **.NET 10 SDK** (`10.0.100+`; install locally without admin rights via `./scripts/bootstrap-dotnet.ps1` or `./scripts/bootstrap-dotnet.sh` if needed)
- **Android SDK Platform-Tools** (`adb` / `fastboot` on `PATH`, in standard Android Studio SDK location, or configured in DroidForge **Settings**)

### 2. Build, Test & Run

```bash
dotnet restore DroidForge.sln
dotnet build DroidForge.sln --configuration Release
dotnet test DroidForge.sln --configuration Release
dotnet run --project src/DroidForge.Desktop/DroidForge.Desktop.csproj
dotnet run --project src/DroidForge.Cli/DroidForge.Cli.csproj -- --help
```

---

## Documentation

- [Architecture Overview](docs/architecture/overview.md)
- [ADR 001: SQLite with Microsoft.Data.Sqlite & Dapper](docs/architecture/adr-001-sqlite-dapper.md)
- [Development Setup & Build Guide](docs/development/setup-and-build.md)
- [OS Support, Verification Matrix & Known Limitations](docs/device-support/platform-and-device-matrix.md)
- [ADB, Fastboot & Wireless Debugging Protocol Integration](docs/protocols/adb-and-fastboot.md)
- [Security Architecture](docs/security/security-architecture.md)
- [Testing Strategy](docs/testing/testing-strategy.md)
- [Packaging & Phase 2 Plan](docs/release/packaging-and-phase2-plan.md)
- [v4.0.0 Physical Device & Cross-Host Verification Checklist](docs/release/v4.0.0-physical-verification-checklist.md)

---

## License

Released under the [MIT License](LICENSE).
