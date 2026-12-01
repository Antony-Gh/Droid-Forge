# Packaging Architecture & Phase 2 Implementation Plan

## Platform Packaging & Code-Signing Requirements (Phase 7 Preparation)

DroidLab's `DroidLab.Desktop` project is configured for framework-dependent or self-contained publishing via `dotnet publish -r <rid>`:

- **Windows (`win-x64`, `win-arm64`)**: MSIX/MSI installer (`WiX Toolset v5`), Authenticode signing (`signtool` / Azure Trusted Signing), `asInvoker` manifest.
- **macOS (`osx-arm64`, `osx-x64`)**: `DroidLab.app` bundle with `Info.plist`, Hardened Runtime entitlements, Apple `Developer ID Application` signature, `notarytool` notarization, and `.dmg`.
- **Linux (`linux-x64`, `linux-arm64`)**: `.AppImage` and `.deb` package recommending `android-sdk-platform-tools` and `android-udev-rules`.

---

## Completed Milestones

- **Phase 1 — Foundation & Working MVP**: Layered .NET 10 solution, Avalonia dark workstation, central `OperationEngine`, SQLite + Dapper migrations, Serilog logging, and core ADB enumeration.
- **Phase 1.5 — Connection Engine**: Fastboot enumeration & read-only `getvar` inspection (with per-variable fallback), native Windows `WM_DEVICECHANGE` & Linux `/dev/bus/usb` USB hot-plug monitoring with debounced refresh, unified ADB/Fastboot mode classification (`System`, `Recovery`, `Sideload`, `Rescue`, `Bootloader`, `Fastbootd`), Android 11+ Wireless Debugging (`mdns`, `pair`, `connect`, `disconnect`), and expanded connection diagnostics.

---

## Next Step: Phase 2 — Device Management (File Manager & Application Manager)

1. **File Manager (`DroidLab.Modules.FileManager`)**:
   - Browse accessible shared storage (`/storage/emulated/0`) via structured `ls`/`stat` output parsing with strict path validation.
   - Multi-item upload (`adb push`) and download (`adb pull`) transfer queue backed by `System.Threading.Channels`, `OperationEngine`, and SQLite `transfer_jobs` persistence with byte progress, cancellation, and size verification.
   -Create folder, rename, and confirmation-gated file deletion within accessible storage while respecting Android scoped-storage boundaries.
2. **Application Manager (`DroidLab.Modules.AppManager`)**:
   - Enumerate user-installed and system packages (`pm list packages -f` + version inspection) with search/filter controls.
   - Install single APKs (`adb install`) and split APK bundles (`adb install-multiple`) with progress and `INSTALL_FAILED_*` error translation.
   - Confirmation-gated application uninstallation (protecting system packages) and base APK export where permitted.
