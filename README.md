<p align="center">
  <img src="docs/assets/droidforge-logo.svg" alt="DroidForge emblem" width="96" height="96" />
</p>

# DroidForge

**Control. Diagnose. Engineer.**

A modern cross-platform Android device management and engineering workstation built with **.NET 10** and **Avalonia UI**.

DroidForge is an independent software product designed for everyday Android users, servicing technicians, and engineers who need reliable, transparent, security-first device diagnostics and maintenance powered by official Android Platform-Tools (`adb` and `fastboot`).

---

## Implemented Capabilities (v1.0.0-rc.1 — Release Candidate; All 12 Modules Active)

- **Unified Dual-Mode Workstation**:
  - **Normal Mode** (default): Dark graphite workstation UI (`#090D14` / `#101724`) with electric cyan/blue/violet accents, collapsible sidebar, multi-device cards, guided empty/unauthorized/offline states, auto-dismiss toasts, and confirmation-gated actions.
  - **Advanced Mode**: Instant header switch exposing resolved tool paths, ADB protocol version, USB hot-plug monitor status, searchable `getprop` & `fastboot getvar` inspector, technical error details, live structured log stream, and guarded servicing operations (Fastboot flashing / audited bootloader unlock).
- **Phase 1 & 1.5 — Unified ADB, Fastboot & Wireless Connection Engine**:
  - Automatic discovery and validation for `adb` and `fastboot`, unified ADB/Fastboot enumeration (`System`, `Recovery`, `Sideload`, `Rescue`, `Bootloader`, `Fastbootd`), native Win32/Linux USB hot-plug monitoring, Android 11+ Wireless Debugging (`mdns`, `pair`, `connect`, `disconnect`), and full device telemetry.
- **Phase 2 — File Manager & Application Manager**:
  - Explorer-style Android storage browser with multi-select, drag-and-drop Copy/Move, image/video thumbnails, file opening, and a SQLite-persisted Transfer Queue with retry/recovery and SHA-256 verification.
  - Application Manager with pure-.NET AXML/ARSC icon & real label extraction (including R8-obfuscated and split APKs), priority selected-app loading, Open App launch, single/split APK install, APK export, force-stop, disable, and uninstall.
- **Phase 3 — Backup & Restore Center**:
  - Selective shared-storage backups with versioned `manifest.json`, per-file SHA-256 checksums, incomplete-archive detection, standalone integrity verification, restore previews (`New` vs `Exists`), and confirmation-gated selective restore.
- **Phase 4 — Diagnostics & Repair Center**:
  - Multi-point device health reports persisted in SQLite, authorized `logcat` & crash-buffer capture with built-in privacy redaction (emails, IPs, tokens, IMEIs, serials), diagnostics export, and documented non-destructive maintenance workflows.
- **Phase 5 — Firmware Center**:
  - Local firmware archive library with streaming SHA-256 verification, partition/OTA manifest inspection, an **11-point pre-flash compatibility validator**, allowlisted Fastboot flashing (Advanced Mode + Critical confirmation), and SQLite audit history.
- **Phase 6 — Recovery Center & Bootloader Unlock Center**:
  - Recovery Center with OTA `.zip` SHA-256/payload validation, audited `adb sideload`, `/tmp/recovery.log` inspection, and OEM recovery entry guides.
  - Bootloader Unlock Center with read-only Fastboot lock & `get_unlock_ability` inspection, official OEM unlock policies, and multi-step audited `fastboot flashing unlock` (never bypasses FRP, account locks, screen locks, or MDM).
- **Phase 7 — Cross-Platform Packaging & Release Automation**:
  - Packaging templates and scripts for Windows (`.zip`, WiX v5 `.msi`, MSIX manifest, Authenticode signing), macOS (`.app`, Hardened Runtime entitlements, `notarytool`, `.dmg`), Linux (`.tar.gz`, `.deb`), and `.github/workflows/release.yml`.
- **Command Safety, Auditing & Persistence**:
  - Safe process execution via `ProcessStartInfo.ArgumentList` (`SafeProcessRunner`), explicit `-s <serial>` binding, central `OperationEngine` with per-device locks and modal confirmations, versioned SQLite migrations, rolling Serilog logs, and non-destructive `DroidLab -> DroidForge` migration.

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
│   └── DroidForge.Desktop/         # Avalonia 11.3 MVVM desktop UI, graphite theme, vector emblem & icons
├── tests/
│   ├── DroidForge.Core.Tests/
│   ├── DroidForge.Platform.Tests/
│   ├── DroidForge.Application.Tests/
│   ├── DroidForge.Infrastructure.Tests/
│   ├── DroidForge.Integration.Tests/
│   └── DroidForge.Desktop.Tests/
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

---

## License

Released under the [MIT License](LICENSE).
