# Packaging Architecture & Phase 1.5 / Phase 2 Implementation Plan

## Platform Packaging & Code-Signing Requirements (Phase 7 Preparation)

DroidLab's `DroidLab.Desktop` project is configured for framework-dependent or self-contained publishing via `dotnet publish -r <rid>`:

- **Windows (`win-x64`, `win-arm64`)**:
  - Publish single-directory or MSIX/MSI installer (`WiX Toolset v5` or MSIX Packaging).
  - Sign `DroidLab.exe` and installer with an EV / OV Authenticode certificate (`signtool` or Azure Trusted Signing).
  - Application manifest (`app.manifest`) enforces `requestedExecutionLevel level="asInvoker"`.
- **macOS (`osx-arm64`, `osx-x64`)**:
  - Bundle published output into `DroidLab.app/Contents/MacOS` with `Info.plist` and hardened runtime entitlements (`com.apple.security.cs.allow-jit` for CoreCLR).
  - Sign with Apple `Developer ID Application`, notarize with `xcrun notarytool`, staple ticket, and package into a signed `.dmg`.
- **Linux (`linux-x64`, `linux-arm64`)**:
  - Package as `.AppImage` and Debian `.deb` archive declaring `libice6`, `libsm6`, `libfontconfig1`, and recommending `android-sdk-platform-tools` + `udev` rules (`android-udev-rules`).

---

## Roadmap: Next Phases

### Phase 1.5 — Connection Engine Expansion
1. **Fastboot Client (`IFastbootClient`)**: Implement `fastboot devices -l`, bootloader transport classification, and read-only `fastboot -s <serial> getvar` queries (`product`, `variant`, `unlocked`, `slot-count`, `current-slot`).
2. **USB Monitoring Abstraction (`IUsbMonitor`)**: Event-driven OS notifications behind `DroidLab.Platform` (`WMI`/`WM_DEVICECHANGE` on Windows, `IOKit` on macOS, `udev` netlink on Linux) triggering debounced `IDeviceRegistry.RefreshAsync` instead of fixed-interval polling alone.
3. **Wireless ADB Pairing UI**: Interactive Android 11+ `adb pair <host:port>` pairing-code dialog and manual `adb connect <host:port>` / `adb disconnect` controls in Connection Center without storing pairing codes on disk.

### Phase 2 — Device Management (File Manager & Application Manager)
1. **File Manager (`DroidLab.Modules.FileManager`)**:
   - Browse accessible shared storage (`/storage/emulated/0`) via `adb -s <serial> shell ls -la` / `stat` parser with strict path normalization.
   - Queued upload (`adb push`) and download (`adb pull`) service backed by `System.Threading.Channels` and SQLite `transfer_jobs` table with byte progress, cancellation, and post-transfer size verification.
   - Scoped-storage boundary enforcement (explicitly distinguishing shared storage from restricted `/data/data` and system partitions).
2. **Application Manager (`DroidLab.Modules.AppManager`)**:
   - Package inventory (`pm list packages -f -3` / `-s` + `dumpsys package` version metadata) separating user and system apps.
   - Single APK (`adb install`) and split APK bundle (`adb install-multiple`) installation with accurate failure-reason parsing (`INSTALL_FAILED_*`).
   - Confirmation-gated app uninstallation and permitted base APK export (`pm path` + `adb pull`).
