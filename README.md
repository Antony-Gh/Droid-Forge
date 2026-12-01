<p align="center">
  <img src="docs/assets/droidforge-logo.svg" alt="DroidForge emblem" width="96" height="96" />
</p>

# DroidForge

**Control. Diagnose. Engineer.**

A modern cross-platform Android device management and engineering workstation built with **.NET 10** and **Avalonia UI**.

DroidForge is an independent software product designed for everyday Android users, servicing technicians, and engineers who need reliable, transparent, security-first device diagnostics and maintenance powered by official Android Platform-Tools (`adb` and `fastboot`).

---

## Implemented Capabilities (v0.1.0 — Phase 1 & Phase 1.5)

- **Unified Dual-Mode Workstation**:
  - **Normal Mode** (default): Dark graphite workstation UI (`#090D14` / `#101724`) with electric cyan/blue/violet accents, multi-device cards, guided empty/unauthorized/offline states, and confirmation-gated quick actions.
  - **Advanced Mode**: Instant header switch exposing resolved tool paths, ADB protocol version, USB hot-plug monitor status, searchable `getprop` & `fastboot getvar` inspector, technical error details, and a live structured log stream—without losing the selected device or current page.
- **Unified ADB, Fastboot & Wireless Connection Engine**:
  - Automatic discovery and version validation for `adb` and `fastboot` across configured overrides, bundled `tools/`, `ANDROID_HOME`/`ANDROID_SDK_ROOT`, `PATH`, and standard OS SDK directories.
  - Unified enumeration across **ADB** (`adb devices -l`) and **Fastboot** (`fastboot devices -l`), classifying `System`, `Recovery`, `Sideload`, `Rescue`, `Bootloader`, and userspace `Fastbootd` alongside `Online`, `Unauthorized`, `Offline`, and `NoPermissions` states.
  - **Native USB Hot-Plug Monitoring**: Win32 `WM_DEVICECHANGE` (`HWND_MESSAGE`) listener on Windows and `/dev/bus/usb` `inotify` watcher on Linux trigger debounced (400 ms) scans; macOS uses configurable periodic polling until native `IOKit` monitoring is added.
  - **Android 11+ Wireless Debugging**: mDNS LAN service discovery (`adb mdns services`), one-time pairing-code workflow (`adb pair` with ephemeral redacted secrets never stored on disk or logged), and verified `adb connect` / `adb disconnect`.
  - **Device Telemetry**: Hardware model/manufacturer/brand, Android version, SDK level, security patch, bootloader lock/verified-boot state, active A/B slot, baseband, Linux kernel release, battery telemetry (`dumpsys battery`), `/data` + `/storage/emulated` storage, uptime, and read-only Fastboot `getvar` metadata—representing unavailable properties honestly as `"Unavailable"`.
- **Command Safety, Auditing & Persistence**:
  - Safe process execution via `System.Diagnostics.Process` + `ProcessStartInfo.ArgumentList` (`SafeProcessRunner`), rejecting shell intermediaries (`cmd.exe`, `powershell`, `sh`, `bash`), relative executable paths, and NUL arguments.
  - Explicit `-s <serial>` binding on every device command using validated `DeviceSerial` identifiers.
  - Central `OperationEngine` enforcing lifecycle states (`Created -> Validating -> WaitingForConfirmation -> Running -> Verifying -> Completed / Failed / Cancelled`), per-device shared/exclusive locks, timeouts, cancellation, and modal confirmation dialogs.
  - Versioned SQLite migrations (`Microsoft.Data.Sqlite` + `Dapper`), rolling Serilog logs, `.zip` diagnostic bundle export, and **automatic non-destructive migration from legacy pre-rebranding `DroidLab` user data**.

### Planned Modules (Not Yet Implemented)
The sidebar includes roadmap modules explicitly marked as **Planned** (with zero fake controls): File Manager & Application Manager (**Phase 2**), Backup & Restore (**Phase 3**), Repair Center (**Phase 4**), Firmware Center (**Phase 5**), and Recovery & Bootloader Unlock Centers (**Phase 6**).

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
