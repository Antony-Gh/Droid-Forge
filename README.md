# DroidLab 0.1.0

**Professional Cross-Platform Android Management, Diagnostics, Repair, Recovery & Firmware Workstation**

DroidLab is an original, modular, security-focused desktop workstation built with **C#**, **.NET 10**, and **Avalonia UI** for managing, inspecting, and servicing Android devices using official Android Platform-Tools (`adb` and `fastboot`).

---

## Phase 1 Highlights (v0.1.0)

- **Unified Dual-Mode Workstation**:
  - **Normal Mode** (default): Clean dark interface (`#0B1018` / `#111A27`), clear status badges, multi-device cards, guided empty/unauthorized/offline states, and confirmation-gated quick actions.
  - **Advanced Mode**: Instant header switch exposing resolved tool binaries, ADB protocol version, transport metadata, searchable `getprop` system property inspector, technical error details, and a live structured log stream—without losing the selected device or current view.
- **Real ADB Discovery & Multi-Device Engine**:
  - Discovers and validates `adb` and `fastboot` across user-configured overrides, bundled `tools/`, `ANDROID_HOME`/`ANDROID_SDK_ROOT`, `PATH`, and standard OS SDK locations.
  - Enumerates zero, one, or multiple devices (`adb devices -l`), accurately classifying `Online`, `Unauthorized`, `Authorizing`, `Offline`, `Recovery`, `Sideload`, `Bootloader`, and Linux `NoPermissions` states.
  - Queries hardware identity, Android release, SDK level, security patch, build fingerprint, battery telemetry (`dumpsys battery`), `/data` storage usage (`df -k /data`), user device name, and kernel uptime—representing unavailable fields honestly as `"Unavailable"`.
- **Strict Command & Device Safety**:
  - Executes external binaries strictly via `System.Diagnostics.Process` + `ProcessStartInfo.ArgumentList` (`SafeProcessRunner`), blocking shell intermediaries (`cmd.exe`, `powershell`, `sh`, `bash`), relative paths, and NUL-byte arguments.
  - Every device-targeted command binds explicitly via `-s <serial>` using validated `DeviceSerial` identifiers.
  - Central `OperationEngine` enforces lifecycle transitions (`Created -> Validating -> WaitingForConfirmation -> Running -> Verifying -> Completed / Failed / Cancelled`), shared/exclusive per-device locks (`DeviceLockManager`), timeouts, cancellation, and modal user confirmation (`ModalConfirmationService`).
- **SQLite Persistence & Structured Logging**:
  - Versioned SQLite migrations (`Microsoft.Data.Sqlite` + `Dapper`) persisting operation history, audit logs, and non-sensitive known-device timestamps.
  - Rolling Serilog file logs, live log buffer, `.zip` log bundle export, and serial number privacy masking (`SerialMasker`).

---

## Repository Structure

```text
DroidLab/
├── DroidLab.sln
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
├── src/
│   ├── DroidLab.Core/            # Pure domain models, value objects, Result<T>, port interfaces
│   ├── DroidLab.Platform/        # Windows, macOS, and Linux OS abstractions
│   ├── DroidLab.Application/     # OperationEngine, DeviceRegistry, Diagnostics, Settings, UseCases
│   ├── DroidLab.Infrastructure/  # SafeProcessRunner, AdbClient/Parsers, SQLite/Dapper, Serilog
│   ├── DroidLab.Modules/         # Feature descriptors & roadmap boundaries for all 12 sections
│   └── DroidLab.Desktop/         # Avalonia 11.3 MVVM desktop application & dark workstation theme
├── tests/
│   ├── DroidLab.Core.Tests/
│   ├── DroidLab.Platform.Tests/
│   ├── DroidLab.Application.Tests/
│   ├── DroidLab.Infrastructure.Tests/
│   ├── DroidLab.Integration.Tests/
│   └── DroidLab.Desktop.Tests/
├── docs/                         # Architecture, ADRs, protocols, security, testing, release & Phase 2 plan
├── scripts/                      # Local .NET 10 SDK bootstrap scripts
├── tools/                        # Optional bundled adb/fastboot & packaging directories
└── .github/workflows/            # Windows, Linux, macOS build & test CI pipelines
```

---

## Quick Start

### 1. Prerequisites
- **.NET 10 SDK** (`10.0.100+`; install locally without admin rights via `./scripts/bootstrap-dotnet.ps1` or `./scripts/bootstrap-dotnet.sh` if needed)
- **Android SDK Platform-Tools** (`adb` on `PATH`, in default Android Studio SDK location, or configured in DroidLab **Settings**)

### 2. Build, Test & Launch

```bash
dotnet restore DroidLab.sln
dotnet build DroidLab.sln --configuration Release
dotnet test DroidLab.sln --configuration Release
dotnet run --project src/DroidLab.Desktop/DroidLab.Desktop.csproj
```

---

## Documentation

- [Architecture Overview](docs/architecture/overview.md)
- [ADR 001: SQLite with Microsoft.Data.Sqlite & Dapper](docs/architecture/adr-001-sqlite-dapper.md)
- [Development Setup & Build Guide](docs/development/setup-and-build.md)
- [OS Support & Known Limitations](docs/device-support/platform-and-device-matrix.md)
- [ADB & Fastboot Protocol Integration](docs/protocols/adb-and-fastboot.md)
- [Security Architecture](docs/security/security-architecture.md)
- [Testing Strategy](docs/testing/testing-strategy.md)
- [Packaging & Phase 2 Plan](docs/release/packaging-and-phase2-plan.md)

---

## License

Released under the [MIT License](LICENSE).
