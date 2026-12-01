# Changelog

All notable changes to **DroidLab** are documented in this file.

## [0.1.0] — 2026-12-01 (Phase 1: Foundation & Working MVP)

### Added

- **Architecture & Build**: Layered .NET 10 solution (`DroidLab.Core`, `DroidLab.Platform`, `DroidLab.Application`, `DroidLab.Infrastructure`, `DroidLab.Modules`, `DroidLab.Desktop`) with Central Package Management, deterministic builds, `TreatWarningsAsErrors`, and `NuGetAudit`.
- **Avalonia Desktop UI**: Original dark technical workstation theme, 12-section sidebar navigation, unified Normal Mode and Advanced Mode toggle, active device context header pill, status bar, and modal confirmation overlay.
- **ADB Engine**: Safe `System.Diagnostics.Process` runner using `ProcessStartInfo.ArgumentList`, multi-location ADB & Fastboot discovery, version validation, `adb devices -l` enumeration, explicit `-s <serial>` command targeting, property inspection (`getprop`), battery (`dumpsys battery`), user storage (`df -k /data`), device name, uptime, and confirmation-gated reboot actions.
- **Central Operation Engine**: Enforced lifecycle state machine (`Created -> Validating -> WaitingForConfirmation -> Running -> Verifying -> Completed / Failed / Cancelled`), per-device shared/exclusive locks, timeout and cancellation support, and SQLite persistence.
- **Persistence & Logging**: SQLite schema migration runner (`Microsoft.Data.Sqlite` + Dapper), persisted operation history and known-device metadata, atomic JSON settings store, Serilog rolling file logs, live structured log buffer, and `.zip` diagnostic bundle export.
- **Testing**: Automated unit, platform, SQLite repository, mock ADB pipeline integration, and headless Avalonia UI test suites.
