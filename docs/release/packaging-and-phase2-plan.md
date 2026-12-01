# Packaging Architecture & Phase 2 Implementation Plan

## Product Identity & Provisional Application Identifier

- **Official Product Name**: `DroidForge`
- **Tagline**: `Control. Diagnose. Engineer.`
- **Version**: `0.1.0`
- **Provisional Application Identifier**: `io.droidforge.workstation.provisional`
  - *Note*: This identifier is explicitly marked **provisional** because no public reverse-domain name has been registered yet. Replace it with an officially owned reverse-domain identifier before notarizing macOS releases or publishing to OS app stores.

## Platform Packaging & Code-Signing Requirements (Phase 7 Preparation)

DroidForge's `DroidForge.Desktop` project is configured for framework-dependent or self-contained publishing via `dotnet publish -r <rid>` (and `python scripts/build_exe.py` on Windows):

- **Windows (`win-x64`, `win-arm64`)**:
  - Embeds `Assets\droidforge.ico` and `app.manifest` (`asInvoker`).
  - Package as MSIX or MSI (`WiX Toolset v5`) and sign with an EV / OV Authenticode certificate (`signtool` or Azure Trusted Signing).
- **macOS (`osx-arm64`, `osx-x64`)**:
  - Bundle published output into `DroidForge.app/Contents/MacOS` using `tools/packaging/macos/Info.plist.template` and Hardened Runtime entitlements (`com.apple.security.cs.allow-jit` for CoreCLR).
  - Sign with Apple `Developer ID Application`, notarize with `xcrun notarytool`, staple ticket, and package into a signed `.dmg`.
- **Linux (`linux-x64`, `linux-arm64`)**:
  - Package as `.AppImage` and `.deb` using `tools/packaging/linux/droidforge.desktop` and `tools/packaging/icons/droidforge-*.png`, recommending `android-sdk-platform-tools` and `android-udev-rules`.

---

## Completed Milestones

- **Phase 1 — Foundation & Working MVP**: Layered .NET 10 solution, Avalonia dark workstation, central `OperationEngine`, SQLite + Dapper migrations, Serilog logging, and core ADB enumeration.
- **Phase 1.5 — Connection Engine**: Fastboot enumeration & read-only `getvar` inspection (with per-variable fallback), native Windows `WM_DEVICECHANGE` & Linux `/dev/bus/usb` USB hot-plug monitoring with debounced refresh, unified ADB/Fastboot mode classification (`System`, `Recovery`, `Sideload`, `Rescue`, `Bootloader`, `Fastbootd`), Android 11+ Wireless Debugging (`mdns`, `pair`, `connect`, `disconnect`), and expanded connection diagnostics.
- **Product Rebranding (`DroidLab → DroidForge`)**: Full solution/project/namespace rename, dark graphite theme & original geometric vector emblem/icons, packaging metadata, and non-destructive `LegacyDataMigrator` compatibility.

---

## Next Step: Phase 2 — Device Management (File Manager & Application Manager)

1. **File Manager (`DroidForge.Modules.FileManager`)**:
   - Browse accessible shared storage (`/storage/emulated/0`) via structured `ls`/`stat` output parsing with strict path validation.
   - Multi-item upload (`adb push`) and download (`adb pull`) transfer queue backed by `System.Threading.Channels`, `OperationEngine`, and SQLite `transfer_jobs` persistence with byte progress, cancellation, and size verification.
   - Create folder, rename, and confirmation-gated file deletion within accessible storage while respecting Android scoped-storage boundaries.
2. **Application Manager (`DroidForge.Modules.AppManager`)**:
   - Enumerate user-installed and system packages (`pm list packages -f` + version inspection) with search/filter controls.
   - Install single APKs (`adb install`) and split APK bundles (`adb install-multiple`) with progress and `INSTALL_FAILED_*` error translation.
   - Confirmation-gated application uninstallation (protecting system packages) and base APK export where permitted.
