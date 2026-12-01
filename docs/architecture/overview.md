# DroidLab Architecture Overview

DroidLab 0.1.0 is structured as a modular, layered .NET 10 desktop application using Avalonia UI and MVVM.

## Dependency Graph

```text
DroidLab.Desktop  ──► DroidLab.Application ──► DroidLab.Core
       │                       ▲                     ▲
       ├──► DroidLab.Modules ──┼─────────────────────┤
       │                       │                     │
       └──► DroidLab.Infrastructure ──► DroidLab.Platform
```

- **`DroidLab.Core`**: Pure domain layer (`net10.0`, zero NuGet dependencies). Contains immutable domain models (`AndroidDevice`, `DeviceInfo`, `BatteryInfo`, `StorageInfo`, `DeviceSession`, `DeviceDiagnostic`, `ConnectionState`, `OperationRecord`), value objects (`DeviceSerial`, `SerialMasker`), `Result` / `Result<T>`, `OperationStateMachine`, and external port interfaces (`IAdbClient`, `IToolLocator`, `IToolRegistry`, `IProcessRunner`, `IOperationRepository`, `IDeviceRepository`, `ISettingsStore`, `IConfirmationService`, `ILogExportService`).
- **`DroidLab.Platform`**: Operating-system abstraction (`IPlatformService`) with dedicated `WindowsPlatformService`, `MacOSPlatformService`, and `LinuxPlatformService` implementations covering executable suffixes, safe tool discovery paths, per-user storage locations, USB driver / `udev` guidance, and known OS limitations.
- **`DroidLab.Application`**: Application services and use cases (`OperationEngine`, `DeviceLockManager`, `DeviceRegistryService`, `SettingsService`, `DiagnosticsService`, `DeviceMaintenanceService`, `AutoRefreshCoordinator`, `ConnectionClassifier`, `DeviceInfoMapper`, `LiveLogBuffer`). Contains zero Avalonia, SQLite, or `System.Diagnostics.Process` references.
- **`DroidLab.Infrastructure`**: Concrete adapters (`SafeProcessRunner`, `AdbParsers`, `ToolLocator`, `ToolRegistry`, `AdbClient`, SQLite `DatabaseMigrator` + Dapper repositories, atomic `JsonSettingsStore`, Serilog + `LiveLogSink`, `ZipLogExportService`, `LogSanitizer`).
- **`DroidLab.Modules`**: Canonical descriptor catalog for all 12 navigation sections, documenting active Phase 1 functionality, planned roadmap phases, and Android security / scoped-storage constraints.
- **`DroidLab.Desktop`**: Avalonia 11.3 cross-platform desktop UI (`CompiledBindings` enabled by default), dark workstation theme (`DroidLabPalette.axaml`, `DroidLabStyles.axaml`), MVVM ViewModels (`CommunityToolkit.Mvvm`), shared `WorkspaceContext` (Normal / Advanced Mode + serial masking), and modal confirmation overlay (`ModalConfirmationService`).

## Unified Normal Mode & Advanced Mode

Normal Mode and Advanced Mode share a single `IDeviceRegistry`, `IOperationEngine`, and `IWorkspaceContext`. Toggling modes updates `IWorkspaceContext.IsAdvancedMode` in-place so the user never loses the selected device, current navigation view, or running operation state.
