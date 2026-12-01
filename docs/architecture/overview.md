# DroidForge Architecture Overview

**DroidForge 0.1.0** (*Control. Diagnose. Engineer.*) is structured as a modular, layered .NET 10 desktop application using Avalonia UI and MVVM.

## Dependency Graph

```text
DroidForge.Desktop ──► DroidForge.Application ──► DroidForge.Core
       │                         ▲                       ▲
       ├──► DroidForge.Modules ──┼───────────────────────┤
       │                         │                       │
       └──► DroidForge.Infrastructure ──► DroidForge.Platform
```

- **`DroidForge.Core`**: Pure domain layer (`net10.0`, zero NuGet dependencies). Contains immutable domain models (`AndroidDevice`, `DeviceInfo`, `FastbootDeviceInfo`, `BatteryInfo`, `StorageInfo`, `DeviceSession`, `DeviceDiagnostic`, `ConnectionState`, `OperationRecord`), value objects (`DeviceSerial`, `NetworkEndpoint`, `PairingCode`, `SerialMasker`), `Result` / `Result<T>`, `OperationStateMachine`, and port interfaces (`IAdbClient`, `IFastbootClient`, `IUsbMonitor`, `IToolLocator`, `IToolRegistry`, `IProcessRunner`, `IOperationRepository`, `IDeviceRepository`, `ISettingsStore`, `IConfirmationService`, `ILogExportService`).
- **`DroidForge.Platform`**: Operating-system abstraction (`IPlatformService`) with `WindowsPlatformService`, `MacOSPlatformService`, and `LinuxPlatformService` covering executable suffixes, safe tool discovery paths, per-user DroidForge storage directories, legacy DroidLab compatibility discovery, USB driver / `udev` guidance, and known OS limitations.
- **`DroidForge.Application`**: Application services and use cases (`OperationEngine`, `DeviceLockManager`, `DeviceRegistryService`, `SettingsService`, `DiagnosticsService`, `DeviceMaintenanceService`, `AutoRefreshCoordinator`, `ConnectionClassifier`, `DeviceInfoMapper`, `LiveLogBuffer`). Contains zero Avalonia, SQLite, or `System.Diagnostics.Process` references.
- **`DroidForge.Infrastructure`**: Concrete adapters (`SafeProcessRunner`, `AdbParsers`, `AdbClient`, `FastbootParsers`, `FastbootClient`, `WindowsUsbMonitor`, `LinuxUsbMonitor`, `PollingFallbackUsbMonitor`, `ToolLocator`, `ToolRegistry`, SQLite `DatabaseMigrator` + Dapper repositories, `LegacyDataMigrator`, `RuntimeStoragePaths`, atomic `JsonSettingsStore`, Serilog + `LiveLogSink`, `ZipLogExportService`, `LogSanitizer`).
- **`DroidForge.Modules`**: Canonical descriptor catalog for all 12 navigation sections, documenting active capabilities, planned roadmap phases, and Android security / scoped-storage constraints.
- **`DroidForge.Desktop`**: Avalonia 11.3 cross-platform desktop UI (`CompiledBindings` enabled by default), futuristic dark graphite workstation theme (`DroidForgePalette.axaml`, `DroidForgeStyles.axaml`), original vector emblem & multi-frame `.ico` icon, MVVM ViewModels (`CommunityToolkit.Mvvm`), shared `WorkspaceContext`, and modal confirmation overlay (`ModalConfirmationService`).

## Legacy Data Compatibility

On startup, `LegacyDataMigrator` checks whether an existing pre-rebranding `DroidLab` user directory exists before initializing `DroidForge` storage. When detected, it performs a verified non-destructive copy (SQLite online `BackupDatabase` + `PRAGMA integrity_check`, validated `settings.json`, and existing `.log` files) while keeping the original `DroidLab` directory intact as a backup. If migration fails (e.g., permission or disk errors), `RuntimeStoragePaths` falls back gracefully to reading the existing legacy directory in place and alerts the user.
