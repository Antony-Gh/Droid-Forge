# Packaging Architecture & Phase 2 Implementation Plan

## Product Identity & Provisional Application Identifier

- **Official Product Name**: `DroidForge`
- **Tagline**: `Control. Diagnose. Engineer.`
- **Version**: `5.3.0` (defined in `Directory.Build.props`; release tag-driven via `release.yml`)
- **Provisional Application Identifier**: `io.droidforge.workstation.provisional`
  - *Note*: This identifier is explicitly marked **provisional** because no public reverse-domain name has been registered yet. Replace it with an officially owned reverse-domain identifier before notarizing macOS releases or publishing to OS app stores.

## Platform Packaging & Code-Signing Tooling (Phase 7 — Active)

DroidForge's `DroidForge.Desktop` project is packaged across all three desktop operating systems via dedicated scripts and `.github/workflows/release.yml`:

- **Windows (`win-x64`, `win-arm64`)**:
  - `scripts/package-windows.ps1` + `tools/packaging/windows/Package.wxs` (WiX Toolset v5 `.msi`) + `AppxManifest.xml.template` (MSIX) + optional `signtool` Authenticode signing + `SHA256SUMS.txt`.
- **macOS (`osx-arm64`, `osx-x64`)**:
  - `scripts/package-macos.sh` + `tools/packaging/macos/Info.plist.template` + `entitlements.plist` (CoreCLR Hardened Runtime) + optional `codesign` / `xcrun notarytool` / `stapler` + `.dmg` + `SHA256SUMS.txt`.
- **Linux (`linux-x64`, `linux-arm64`)**:
  - `scripts/package-linux.sh` + `tools/packaging/linux/droidforge.desktop` + `DEBIAN/control.template` (`.deb` + portable `.tar.gz`) + `SHA256SUMS.txt`.

---

## Completed Roadmap Milestones (Phases 1–9, `v3.0.0`, `v4.0.0`, `v5.0.0`, `v5.1.0`, `v5.2.0` & `v5.3.0`)

- **Phase 1 — Foundation & Working MVP**: Layered .NET 10 solution, Avalonia dark workstation, central `OperationEngine`, SQLite + Dapper migrations, Serilog logging, and core ADB enumeration.
- **Phase 1.5 — Connection Engine**: Fastboot enumeration & `getvar` inspection, native Windows/Linux/macOS (`MacOsIokitUsbMonitor`) USB hot-plug monitoring, unified ADB/Fastboot mode classification, and Android 11+ Wireless Debugging.
- **Phase 2 — Device Management**: File Manager (Explorer parity, Transfer Queue with recovery & SHA-256 verification, image/video thumbnails) and Application Manager (AXML/ARSC icon & real label extraction, split APK support, Open App launch, install/export/manage).
- **Phase 3 — Backup & Restore Center**: Selective shared-storage backups with per-file SHA-256 manifests, archive verification, incomplete-archive detection, restore preview, and selective restore.
- **Phase 4 — Diagnostics & Repair Center**: Multi-point device health reports, privacy-filtered `logcat` & crash-buffer capture, diagnostics export, and documented non-destructive maintenance workflows.
- **Phase 5 — Firmware Center**: Local firmware library, SHA-256 verification, partition/OTA inspection, 11-point pre-flash compatibility validator, and audited Fastboot flashing.
- **Phase 6 — Recovery & Bootloader Unlock Centers**: OTA validation + audited `adb sideload`, recovery log inspection, OEM entry guides, Fastboot lock/`get_unlock_ability` inspection, and multi-step audited `fastboot flashing unlock`.
- **Phase 7 — Cross-Platform Packaging & Release Automation**: Windows, macOS, and Linux packaging scripts, installer/entitlement templates, and tag-triggered GitHub release workflow.
- **Phases 8–9 — Companion Automation, CLI & Localization Foundations (`1.1.0` / `2.0.0-alpha.1`)**: Local APK/bundle inspector, live streaming Logcat, Wireless QR pairing, `Ctrl+K` Global Command Palette, event-driven `host:track-devices-l` tracking, SQLite `DatabaseMigrator` v3 (`undo_records` + fleet profiles), USB-only `PimSyncService`, `DroidForge.Cli` (`droidforge-cli`) bundled in Windows/Linux/macOS packages, and `.resx` localization packs.
- **`v3.0.0` — Clean-Room Android Companion (`DroidForgeCompanion`), `DFCP/1` & Embedded Mirroring**: Kotlin/AndroidX `DroidForgeCompanion` APK (`versionCode = 2`, `versionName = "3.0.0"`, Debug + R8 Release APK artifacts via `package-android-companion` in `.github/workflows/release.yml`), mutual HMAC-SHA256 `DFCP/1` transport, `MirrorServerMain` H.264/H.265 embedded mirroring, and on-demand LGPL-2.1 FFmpeg decoder integration.
- **`v4.0.0` — Live Audio Mirroring, Reactive Localization, UI/UX Polish & Release Hardening**: `DroidForgeCompanion` (`versionCode = 3`, `versionName = "4.0.0"`), opt-in Android 10+ `MEDIA_KIND_AUDIO` AAC-LC ADTS forwarding with out-of-process `FfmpegPipeAudioDecoder` and cross-platform `IMirrorAudioSink` host playback (`WindowsWaveOutAudioSink`, `LinuxAudioSink`, `MacOsAudioQueueAudioSink`), live zero-restart `.resx` reactive localization + Arabic RTL workspace flow (`LocalizationService`, `LocalizeExtension`), `DFCP/1` & audio serial/stderr redaction hardening, expanded automated verification, and the 5-gate [v4.0.0 Physical Device & Cross-Host Verification Checklist](v4.0.0-physical-verification-checklist.md).
- **`v5.0.0` — Hidden-Folder Transfer Reliability, Pop-Out Mirroring, Dynamic Diagnostics, Folder Batch Queue & Android Companion Enhancements**: `DroidForgeCompanion` (`versionCode = 50000`, `versionName = "5.0.0"`), hidden-folder (`.AME` / dotfile) selection & transfer destination hardening, DFCP socket separation (`acceptExecutor`/`clientExecutor`) with idle timeout & `companion.logs` RPC pulled into Repair diagnostics bundles, dynamic `ILogLevelController` verbose Debug toggle with live log severity/search filters, resizable `MirrorPopoutWindow` with live FPS/codec/resolution telemetry & direct error log navigation, collapsible destination-folder batch grouping in Transfer Queue, persisted Android SAF backup folder grants & battery-optimization readiness UI, and unified multi-platform `build_and_publish.py` + `release.yml` automation.
- **`v5.1.0` — Mirror Stream Freeze Fix, PC/Phone Audio Output Selector & Full Screen Mode**: `DroidForgeCompanion` (`versionCode = 50100`, `versionName = "5.1.0"`), removed `-fflags nobuffer` from `FfmpegPipeVideoDecoder` (`-flags low_delay -fpsprobesize 0 -probesize 2048 -flush_packets 1`) and added `KEY_REPEAT_PREVIOUS_FRAME_AFTER` (`100 ms`) in `MirrorServerMain` to eliminate frame-freeze stalls, added live PC Speakers vs. Phone Speaker audio routing hot-switch (`SetMirrorAudioOutputCommand`), and added borderless Full Screen mode (`F11` / `Esc`) across Device Manager and `MirrorPopoutWindow`.
- **`v5.2.0` — Embedded Mirror Pointer Capture, Companion Auto-Upgrade & Touch Synchronization**: `DroidForgeCompanion` (`versionCode = 50200`, `versionName = "5.2.0"`), updated `EmbeddedMirrorSetupService` + `DeviceManagerViewModel` so stale verified Companions automatically trigger `UpgradeAndPinLocalApk` when a newer local Release APK exists, switched `MirrorTouchControlMessage` target sizing to the device's physical/override display resolution (oriented to portrait/landscape video streams), extracted shared `MirrorPointerSession` with pointer capture and capture-loss cleanup, and added `WindowManagerGlobal` fallback + touch clamping in `MirrorServerMain`.
- **`v5.3.0` — Multi-Language / Arabic Keyboard Input, Shift+Enter Messaging & Taskbar-Preserving Fullscreen**: `DroidForgeCompanion` (`versionCode = 50300`, `versionName = "5.3.0"`), wired OS-layout `TextInput` forwarding with `MirrorServerMain.partitionTextForInjection` (`KeyCharacterMap` ASCII + synchronized `KEYCODE_PASTE` Arabic/Unicode segments), accurate `Enter` vs. `Shift + Enter` modifier simulation, authentic key down timestamps, and unowned `WindowState.Maximized` + `SystemDecorations.Full` Fullscreen mode keeping the Windows title bar and taskbar visible without minimize overlap.
