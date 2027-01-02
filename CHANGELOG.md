# Changelog

All notable changes to **DroidForge** are documented in this file.

## [8.6.0] — 2027-01-02 (Comprehensive Hardening, Two-Tier CLI Destructive Safety, SQLite v4 & Stage 7 Diagnostics / Wireless / Presets)

- **Reliability, Mirroring & Android Companion Lifecycle (`CleanMirrorService`, `MirrorSocketCoordinator`, `FfmpegPipeVideoDecoder`, `MirrorPopoutWindow`, `CompanionForegroundService`, `MirrorServerMain.kt`)**:
  - Serialized single-view vs multi-device mirror sockets cleanly, fixed encoder/decoder disposal & child process tracking (`IChildProcessRegistry`), eliminated hot-path LOH allocations via `ArrayPool`, enforced non-blocking accept/client recovery and removed command-line secret exposure in Android Companion, added Android 14–15 foreground timeout & visual media access handling, and removed advertised unsupported Opus codec coercion.
- **Root Toolkit, Fastboot Batch & Samsung Native Loke Protocol Hardening (`RootMaintenanceClient`, `FirmwareCenterService`, `BootPatchStagingService`, `FastbootBatchProfileService`, `PayloadBinExtractor`, `LokeProtocolCodec`, `PlatformLokeUsbChannelFactory`)**:
  - Enforced strict tar extraction containment and protected system root guards (`/data/user/0`, `/data/adb`), live board compatibility enforcement, `magisk_patched` boot staging with Root capability cache invalidation, live PIT verification carry-through in `FlashOdinPackagesAsync`, overlapped WinUSB I/O + 64-bit >4 GiB chunking, and strict `--confirm-destructive` second-factor safety gate alongside `--yes` for critical/data-loss CLI actions (`--ack-wipe` on bootloader unlock).
- **Transfer Queue, Backup Integrity, App Manager, SQLite v4 & Desktop UX (`TransferQueueService`, `BackupService`, `AppManagerViewModel`, `DatabaseMigrator`, `Desktop` Views/Resources, `CliCommandDispatcher`)**:
  - Fixed `Pause`/`Resume` CTS generation races, error/abort propagation, wrong-password fast fail, case-collision detection, and `BatchId`-correlated Undo Journal rollbacks; added `DatabaseMigrator` v4 performance indexes (`004_PerformanceIndexes`), cancellation-token propagation, batch log inserts, LRU disk cache eviction (`DiskCacheEvictor`), root `ls` device-node/BusyBox parsing, synchronous startup theme hydration, `Light` palette `<Color>` tokens, cancelable `BusyOverlay`, adaptive KPI/scrollbars, Arabic RTL icon mirroring, opt-in Windows user `PATH` registration (`WixUI_FeatureTree` `CliPathFeature`), macOS `Contents/Resources` bundle layout cleanup, optional macOS signing/notarization workflow hooks, PDB pruning, and consolidated CI (`ci.yml`).
- **Stage 7 Approved Enhancements (`DF-RES-01`, `DF-RES-02`, `DF-RES-04`, `DF-RES-05`)**:
  - **Wireless ADB (`DF-RES-01`)**: Post-pair `_adb-tls-connect._tcp` mDNS auto-connect handoff (`TryConnectDiscoveredHostAsync`), one-click **Connect** buttons on mDNS cards, active-section mDNS scanning, and `droidforge-cli wireless`.
  - **Live Logcat & Crash/ANR (`DF-RES-04`)**: Structured query filtering (`tag:`, `-tag:`, `pid:`, `package:`, `level:`, `-exclude`), built-in/saved Logcat filter presets (`AppSettings.LogcatFilterPresets`), and privacy-redacted DropBox/`exit-info`/crash-buffer extraction (`ExtractCrashAnrDiagnosticsAsync`, `droidforge-cli logs crashes`).
  - **Frame-Jank & Perfetto (`DF-RES-02`)**: `dumpsys gfxinfo framestats` percentile/jank profiler (`CaptureFrameJankAsync`, `profile --jank`) and allowlisted bounded Android 10+ `.perfetto-trace` capture (`CapturePerfettoTraceAsync`, `perfetto`) with cancelable `BusyOverlay` and guaranteed remote temp cleanup.
  - **Workstation Presets (`DF-RES-05`)**: Schema-versioned allowlisted JSON preset export/import (`IWorkstationPresetService`, `SettingsView`, `droidforge-cli preset`) preserving local tool paths and Companion signer pins while automating non-destructive device onboarding toggles (`versionCode = 80600`, `versionName = "8.6.0"`).

## [8.5.0] — 2027-01-02 (Incremental Diff Backups, App Manager Batch Operations & Transfer Queue Throughput / ETA / Pause-Resume)

- **Incremental Diff Backups (`BackupModels`, `IBackupService`, `BackupService`, `BackupRestoreViewModel`, `BackupRestoreView`, `CliCommandDispatcher.Backup`)**:
  - Added `CreateIncrementalBackupAsync` with baseline `manifest.json` unchanged-file matching (`SizeBytes` + `ModifiedAt` + verified local SHA-256) copying unchanged files directly into standalone, self-verifiable archives (`BaseBackupId`, `DeduplicatedFilesCount`, `DeduplicatedBytes`) without pulling unchanged data over ADB.
  - Added **Incremental Diff vs. Selected Baseline** toggle in Backup & Restore Center and `--incremental-from <ID_OR_PATH>` flag in `droidforge-cli backup create`.
- **App Manager Batch Security Audit, Re-Enable (`--user 0`) & Batch Rollback (`AppManagerViewModel.BatchOperations`, `AppManagerView`, `CliCommandDispatcher.BatchPackages`)**:
  - Added multi-select `AuditBatchSelectedCommand` (sensitive permission grants, sideloaded installers, legacy `< API 24` targets, `DEBUGGABLE` flags with copyable findings), reversible `EnableBatchSelectedCommand`, and `RollbackLastBatchCommand` (reverting Undo Journal entries from recent batch disables) alongside `droidforge-cli packages-batch <audit|enable|disable|rollback>`.
- **Transfer Queue Smoothed Throughput (`MB/s`), Live ETA & Pause/Resume (`TransferEnums`, `TransferQueueService`, `TransferQueueViewModel`, `TransferQueueView`)**:
  - Added `TransferJobState.Paused`, `PauseJobAsync` / `ResumeJobAsync` / `PauseAllAsync` / `ResumeAllAsync` safely cancelling/re-queuing transfers without marking temporary `.part` failures, EMA-smoothed `MB/s` throughput + live `ETA` per job and aggregate active throughput bar, 5-culture localizations (`Strings.*.resx`), comprehensive unit/Desktop/CLI tests, and version promotion (`versionCode = 80500`, `versionName = "8.5.0"`).

## [8.4.0] — 2027-01-02 (Simultaneous Multi-Device Mirror Grid, Synchronized Broadcast Input & Batch Fastboot `flash-all` Orchestrator)

- **Simultaneous Multi-Device Mirror Grid & Synchronized Broadcast Input (`IMultiDeviceMirrorService`, `MultiDeviceMirrorService`, `DeviceManagerViewModel.MirrorGrid.cs`, `DeviceManagerView`)**:
  - Added `MultiDeviceMirrorService` managing up to 6 concurrent DFCP/1 video+input sessions with independent H.264/H.265 `IMirrorVideoDecoder` pipelines, plus `BroadcastControlAsync`, proportional resolution-scaled `BroadcastNormalizedTouchAsync`, and 4-step interpolated `BroadcastNormalizedScrollAsync` across heterogeneous phone resolutions.
  - Added collapsible **Multi-Device Mirror Grid & Broadcast Control** panel in Device Manager with per-tile Start/Stop & Sync selection checkboxes, batch Start All / Stop All, broadcast hardware keys, text/paste injection, display power controls, live tile resolution/frame HUDs, and responsive 5-culture localization (`Strings.*.resx`).
- **Batch Fastboot `flash-all` Profile Orchestrator (`FastbootBatchModels`, `IFastbootBatchService`, `FastbootBatchProfileService`, `FirmwareCenterViewModel.Batch.cs`, `FirmwareCenterView`, `CliCommandDispatcher.BatchFlash.cs`)**:
  - Added `FastbootBatchProfileService` safely parsing `flash-all.bat` / `flash-all.sh` and multi-partition `.img` folders without invoking a host shell, enforcing `FirmwareArchiveInspector.IsAllowlistedPartitionName` + `LocalDestinationGuard` path containment, blocking `-w`/wipe flags and non-allowlisted partitions, supporting JSON profile save/load, and executing `IOperationEngine` sequences with live unlocked/board/SHA-256 anti-TOCTOU checks and immediate halt on first failure.
  - Added **Batch Flash-All** mode in Firmware Center alongside `droidforge-cli fastboot-batch inspect` and `--yes`-gated `fastboot-batch run`, comprehensive unit/Desktop/CLI tests, and version promotion (`versionCode = 80400`, `versionName = "8.4.0"`).

## [8.3.0] — 2027-01-02 (Interactive UI Automator Click-to-Tap Bridge & Clean-Room Virtual Display Mirroring)

- **Interactive UI Automator Click-to-Tap Bridge (`AppProfilerAndUiParser`, `AdbDiagnosticsClient`, `RepairCenterService`, `RepairCenterViewModel.DeveloperV2`, `RepairCenterView`, `CliCommandDispatcher`)**:
  - Added pure-.NET `AppProfilerAndUiParser.TryParseBoundsCenter` computing exact tap coordinates from `[x1,y1][x2,y2]` UI bounds with malformed/inverted rect rejection, allowlisted `IAdbDiagnosticsClient.InjectTapAsync` (`input tap X Y`), `RepairCenterService.TapUiNodeAsync`/`TapUiCoordinateAsync`, inline **Tap** buttons per inspected UI node row in Repair Center v2 (`Strings.*.resx`), and `droidforge-cli ui-tap --serial <SERIAL> --x <INT> --y <INT> --yes`.
- **Clean-Room Headless Virtual Display Mirroring (`CleanMirrorStartOptions`, `AdbMirrorSessionClient`, `MirrorServerMain.kt`, `DeviceManagerViewModel`, `DeviceManagerView`)**:
  - Added `CleanMirrorStartOptions.VirtualDisplaySpec` (`auto` or `WxH[/dpi]`), safe regex validation in `AdbMirrorSessionClient`, independent Android `VirtualDisplay` provisioning (`VIRTUAL_DISPLAY_FLAG_PUBLIC | OWN_CONTENT_ONLY | DESTROY_CONTENT_ON_REMOVAL`) with `InputEvent.setDisplayId` targeting in `MirrorServerMain.kt`, compact **Virtual Display** toggle & resolution input in Device Manager, JUnit + Desktop + CLI unit tests, and version promotion (`versionCode = 80300`, `versionName = "8.3.0"`).

## [8.2.0] — 2027-01-02 (Pure-.NET OTA `payload.bin` `REPLACE_ZSTD`, Incremental `SOURCE_COPY` & AVB `vbmeta` Inspector)

- **Pure-.NET RFC 8878 Zstandard Decoder & Incremental `SOURCE_COPY` Support (`PureZstdDecoder`, `PayloadBinExtractor`, `FirmwareModels`, `FirmwareCenterService`)**:
  - Implemented zero-dependency `PureZstdDecoder` (raw/RLE/compressed blocks, 1-stream & 4-stream Huffman literals, predefined/custom/RLE/repeat FSE sequence tables, repeat offsets, and XXH64 content checksum verification) unlocking modern Android 14–16 `ZSTD` (`opType = 14`) OTA extraction in both seekable `payload.bin` and streaming `.zip` paths.
  - Added optional base-images directory support (`PayloadBaseImagesDirectory` / `--base-dir`) decoding `src_extents` and `src_sha256_hash` for incremental `SOURCE_COPY` (`opType = 4`) OTA extraction cleanly in Firmware Center and `droidforge-cli payload extract`.
- **Android Verified Boot (`AVB0` / `AVBf`) Header & Rollback Inspector (`AvbVBMetaInspector`, `AvbModels`, `FirmwareCenterViewModel`, `FirmwareCenterView`, `CliCommandDispatcher.DiagnosticsV2`)**:
  - Added pure-.NET `AvbVBMetaInspector` inspecting standalone `vbmeta.img` (`AVB0`) and trailing 64-byte `AVBf` footers (`boot.img`, `init_boot.img`, `vendor_boot.img`, `recovery.img`) for algorithm type, `rollback_index`, `HASHTREE_DISABLED` / `VERIFICATION_DISABLED` flags, descriptors, and security warnings.
  - Wired **Inspect AVB0 (.img)** (`InspectLocalImageAvbCommand`) + incremental Base `.img` directory controls into Firmware Center with 5-culture localization (`Strings.*.resx`), added `droidforge-cli firmware-avb`, and promoted version metadata (`versionCode = 80200`, `versionName = "8.2.0"`).

## [8.1.0] — 2027-01-02 (CI/CD Node 24 Modernization, ARM64 Multi-Arch Release Matrix & Zero-Warning Kotlin Mirror Server)

- **GitHub Actions Node.js 24 Upgrade & Windows/Linux ARM64 Packaging (`.github/workflows/release.yml`, `ci.yml`, `test.yml`, `build-*.yml`)**:
  - Upgraded all workflow action references across all 6 GitHub Actions workflows to Node 24-compatible major releases (`actions/checkout@v7`, `actions/setup-dotnet@v6`, `actions/setup-java@v6`, `actions/upload-artifact@v7`, `actions/download-artifact@v8`, `android-actions/setup-android@v4`, `gradle/actions/setup-gradle@v6`, `softprops/action-gh-release@v3`), eliminating Node 20 deprecation warnings.
  - Extended `release.yml` `package-windows` and `package-linux` jobs to build and checksum both `x64` (`win-x64`, `linux-x64`) and `ARM64` (`win-arm64` `.zip`/`.msi`/`.7z`, `linux-arm64` `.deb`/`.tar.gz`/`.7z`) alongside macOS Universal ARM64 + x64 and Android Companion releases.
- **Android Companion Zero-Warning Build (`MirrorServerMain.kt`)**:
  - Removed deprecated `MediaCodec.INFO_OUTPUT_BUFFERS_CHANGED` handling in `MirrorServerMain` (`minSdk = 26` uses `getOutputBuffer(index)` directly), eliminating the last Kotlin deprecation compiler warning alongside version promotion (`versionCode = 80100`, `versionName = "8.1.0"`).

## [8.0.0] — 2026-12-30 (Live Fleet Telemetry & Comparison, Encrypted AES-256-GCM Backups, Dynamic `super` Layout, App Profiler & UI Dump v2)

- **Workstation Fleet Telemetry, Side-by-Side Device Comparison & Multi-Mirror Switching (`DeviceDiffAdvisor`, `DashboardViewModel.TelemetryAndComparison.cs`, `DashboardView`, `DeviceManagerViewModel`, `DeviceManagerView`)**:
  - Added pure-.NET `DeviceDiffAdvisor` comparing hardware, SDK, security patch, baseband/kernel, AVB/unlock state, A/B slot, battery, and internal/shared storage side by side on Dashboard with a Differences-Only toggle, live Fleet Telemetry cards (`DFCP/1` + ADB fallback), quick section navigation jumps, and instant multi-device Embedded Mirror target switching (`SwitchEmbeddedMirrorTargetCommand`).
- **AES-256-GCM Encrypted Backups & Batch Multi-App APK Export (`BackupArchiveCrypto`, `BackupService`, `BackupRestoreViewModel`, `AppManagerViewModel`, `CliCommandDispatcher`)**:
  - Added streaming 64 KiB chunked `DFENC1` AES-256-GCM + PBKDF2-SHA256 archive encryption/verification/restore (`--password` / GUI passphrase) preserving plaintext SHA-256 manifests and rejecting wrong keys or truncated chunks, plus batch multi-package APK/bundle export in Application Manager (`ExportBatchSelectedApksCommand`) and `droidforge-cli packages-export`.
- **Fastboot Dynamic `super` Partition Inspector & SHA-256/SHA-512 Firmware Verification (`DynamicPartitionAndHashAdvisor`, `FirmwareCenterViewModel`, `FirmwareCenterView`, `CliCommandDispatcher.DiagnosticsV2`)**:
  - Added `DynamicPartitionAndHashAdvisor` (`ParseFromFastbootVariables`, `TryExtractChecksumFromManifestText`, `VerifyFileAgainstChecksumTextAsync`), Fastboot/`super` slot & logical partition layout inspection, `.sha256`/`.sha512` sidecar file loading and streaming verification in Firmware Center, and `droidforge-cli fastboot-layout` / `firmware-hash`.
- **App Runtime Profiler, XXE-Safe UI Automator Dump & Deep-Link Launcher v2 (`AppProfilerAndUiParser`, `AdbDiagnosticsClient`, `RepairCenterService`, `RepairCenterViewModel.DeveloperV2.cs`, `CliCommandDispatcher.DiagnosticsV2`)**:
  - Added allowlisted `ProfileAppAsync` (PSS/Java/Native/Views/CPU/Net), `DumpUiHierarchyAsync` (strict `XmlReader` DTD-prohibited `uiautomator dump` parser with clickable filter), shell-safe validated `LaunchDeepLinkAsync`, tabbed Repair Center v2 inspector, `droidforge-cli profile` / `ui-dump` / `deep-link`, 5-culture localization (`Strings.*.resx`), and version promotion (`versionCode = 80000`, `versionName = "8.0.0"`).

## [7.11.0] — 2026-12-30 (Full Headless `droidforge-cli` Parity: Root Private Data/Security, Files/Transfers, Backups, `payload.bin` & Companion RPCs)

- **Headless CLI Storage, Transfer, Backup, Payload & Companion Parity (`Program`, `CliCommandDispatcher`, `CliCommandDispatcher.Files`, `CliCommandDispatcher.Backup`, `CliCommandDispatcher.PayloadAndCompanion`, `CliCommandDispatcher.Root`)**:
  - Extended `root` with `security` (AVB/slot diagnostics + `--yes` Zygisk/DenyList), `read-pref`, `sqlite-schema`, `ls`, and `restore-app`.
  - Added full top-level command families with `--json` output, `LocalDestinationGuard`/`RemotePath` validation, and `--yes` mutation gates: `files <roots|ls|mkdir|get|put>` (backed by `IFileManagerService` and SHA-256 `ITransferQueueService`), `backup <list|presets|create|verify|preview|restore>` (`IBackupService`), `payload <inspect|extract>` (`PayloadBinExtractor`), and `companion <telemetry|clipboard-get|clipboard-set>` (`ICompanionSessionService` over `DFCP/1`) alongside version promotion (`versionCode = 71100`, `versionName = "7.11.0"`).

## [7.10.0] — 2026-12-30 (Cross-Platform `libusb-1.0` Native Loke Backend + Magisk Zygisk / DenyList & AVB / Boot-Slot Diagnostics)

- **Cross-Platform `libusb-1.0` Native Samsung Loke/Odin Backend (`PlatformLokeUsbChannelFactory`, `ILibUsbNativeApi`, `SamsungDownloadFlashClient`, `SamsungFirmwareSafetyParser`)**:
  - Extended `PlatformLokeUsbChannelFactory` beyond Windows WinUSB with dynamic zero-NuGet `NativeLibrary.TryLoad` bindings (`ILibUsbNativeApi`) to `libusb-1.0` on Linux (`libusb-1.0.so.0`/`libusb-1.0.so`) and macOS (`libusb-1.0.0.dylib`/`libusb-1.0.dylib`/Homebrew paths), probing Samsung Download Mode devices (`VID_04E8`, `PID_685D`/`6601`/`68C3`), scanning active configuration interfaces for Bulk IN/OUT endpoints, detaching active kernel drivers (`cdc_acm`), claiming interfaces, streaming bulk transfers, and surfacing OS-specific udev/macOS/libusb guidance.
- **Magisk Zygisk / DenyList & AVB / Boot-Slot Diagnostics (`RootSecurityDiagnostics`, `RootSecurityDiagnosticsParser`, `RootMaintenanceClient`, `RootAccessService`, `DeviceManagerViewModel`, `DeviceManagerView`)**:
  - Added read-only **Inspect Zygisk / AVB / Slot** inspection collecting Android Verified Boot (`ro.boot.verifiedbootstate`, `vbmeta.device_state`, `veritymode`, `flash.locked`) and A/B dynamic-partition slot telemetry over ADB plus verified-root Magisk Zygisk/DenyList & `bootctl` state (`magisk --sqlite`, `magisk --denylist status`, `magisk --denylist ls`, ZygiskNext/ReZygisk module checks) with 5-culture localization (`Strings.*.resx`) alongside version promotion (`versionCode = 71000`, `versionName = "7.10.0"`).

## [7.9.0] — 2026-12-30 (Bi-Directional `DFCP/1` Companion Clipboard Sync & Live Battery/Thermal/Storage Telemetry)

- **`DFCP/1` Telemetry & Clipboard Protocol Extensions (`CompanionProtocol`, `ICompanionRpcClient`, `AdbCompanionRpcClient`, `DroidForgeCompanion`)**:
  - Added allowlisted `companion.telemetry` (`DeviceLockMode.Shared`), `clipboard.get` (`DeviceLockMode.Shared`), and `clipboard.set` (`DeviceLockMode.Exclusive`, 64 KiB cap) RPC verbs in both C# Core/Infrastructure and Kotlin `CompanionProtocol` / `CompanionDataExporter` / `CompanionForegroundService`, exposing battery percentage/temperature/voltage/plugged source, Android 10+ `PowerManager` thermal status, screen interactivity, battery-optimization readiness, storage free/total bytes, and main-looper `ClipboardManager` sync.
- **Desktop Companion Bridge UI (`DeviceManagerViewModel.CompanionTelemetry.cs`, `DeviceManagerView`, `ClipboardService`)**:
  - Extended `IClipboardService` with `GetTextAsync()`, added one-click **Refresh Telemetry**, **Pull Phone Clipboard -> PC**, **Push PC Clipboard -> Phone**, and optional **Live Telemetry (5s)** auto-polling inside Device Manager with full 5-culture localization (`Strings.*.resx`) alongside version promotion (`versionCode = 70900`, `versionName = "7.9.0"`).

## [7.8.0] — 2026-12-30 (Embedded Clean-Room Mirror Recording `.mp4`/`.mkv` & Instant PNG Snapshot Capture)

- **Embedded Clean-Room Mirror Recording (`IMirrorVideoRecorder`, `FfmpegMirrorRecorder`, `CleanMirrorService`)**:
  - Added out-of-process FFmpeg muxing (`-c:v copy` to fragmented `.mp4` or Matroska `.mkv`) directly from live `DFCP/1` H.264/H.265 mirror packets without re-encoding overhead, priming cached `ConfigPacket` extradata so mid-stream recording starts initialize cleanly, degrading non-fatally if muxing fails, and auto-finalizing recordings when mirroring stops.
- **Instant Lossless PNG Snapshot & Synchronized Controls (`DeviceManagerViewModel`, `DeviceManagerView`, `MirrorPopoutWindow`)**:
  - Added 1-click **Snapshot PNG** capture from live `EmbeddedMirrorBitmap` (`WriteableBitmap.Save`), **Record Stream** / **Stop Recording** controls, and live `REC` status chips across both inline and pop-out/fullscreen viewports with full 5-culture localization (`Strings.*.resx`) alongside version promotion (`versionCode = 70800`, `versionName = "7.8.0"`).

## [7.7.0] — 2026-12-29 (Pure-.NET AOSP `payload.bin` `CrAU` OTA Manifest & Partition Extractor)

- **Pure-.NET `CrAU` / `DeltaArchiveManifest` Parser & Partition Extractor (`PayloadBinExtractor`, `PureXzDecoder`, `PureBzip2Decoder`, `ProtobufWireReader`)**:
  - Parses AOSP `payload.bin` (`CrAU` v1/v2) manifests directly from standalone `.bin` files or streaming `.zip` entries without external tools or extra NuGet dependencies, decoding `REPLACE`, `REPLACE_XZ` (pure-.NET XZ/LZMA2), `REPLACE_BZ` (pure-.NET BZip2), `ZERO`, and `DISCARD` operations with per-operation and full-partition SHA-256 verification and `LocalDestinationGuard` containment.
- **Firmware Center & Guided Boot Patching Integration (`FirmwareArchiveInspector`, `BootPatchStagingService`, `FirmwareCenterService`, `FirmwareCenterViewModel`)**:
  - Populates exact partition lists (`init_boot`, `boot`, `vendor_boot`, etc.) during OTA `.zip` and standalone `payload.bin` inspection, adds **Extract Boot/Recovery (.img)** to **Firmware Center** (`Strings.*.resx`), and allows **Guided Boot Patching** (`DeviceManagerViewModel`) to extract stock `init_boot`/`boot`/`vendor_boot` directly from OTA `.zip`, standalone `payload.bin`, or Fastboot `.zip` archives alongside version promotion (`versionCode = 70700`, `versionName = "7.7.0"`).

## [7.6.0] — 2026-12-29 (Transfer Queue Shutdown Race Fix, Per-Chunk Samsung Odin Progress & ViewModel Partials)

- **Transfer Queue Shutdown Synchronization (`TransferQueueService`)**:
  - Serialized `DisposeAsync` SQLite `MarkRunningAsInterruptedAsync` calls inside `_persistGate` unconditionally and added `_shutdownInterruptedSealed` / `_disposed` re-checks inside `_stateLock` and `_persistGate` before saving `Running` state transitions, eliminating the CI shutdown race with concurrent enqueues.
- **Per-Chunk Samsung Odin Flash Progress (`SamsungFlashProgress`, `LokeProtocolCodec`, `SamsungDownloadFlashClient`, `SamsungOdinService`, `FirmwareCenterViewModel`)**:
  - Added streaming byte/percentage `SamsungFlashProgress` notifications across Native Loke USB chunks and Heimdall transfers, surfaced live inside Firmware Center's busy overlay.
- **Desktop ViewModel Maintainability Splits (`DeviceManagerViewModel.RootAndBootPatching.cs`, `AppManagerViewModel.RootPrivateData.cs`)**:
  - Split Root Toolkit & guided boot-patching state/commands out of `DeviceManagerViewModel.cs` and `/data/user/0` SharedPreferences/SQLite inspection & backup commands out of `AppManagerViewModel.cs` into cohesive partial files alongside version promotion (`versionCode = 70600`, `versionName = "7.6.0"`).

## [7.5.0] — 2026-12-29 (Headless CLI `droidforge-cli` Root & Samsung Odin Automation Parity)

- **Headless CLI Root Automation (`droidforge-cli root ...`)**:
  - Added subcommands `probe`, `verify`, `modules`, `module-enable`, `module-disable`, `dump-boot`, `backup-app`, `app-inspect`, and `dmesg` (`CliCommandDispatcher.Root.cs`), with non-intrusive `probe`, `--yes` privilege authorization gating on `verify`/mutations, deterministic exit codes (`0`/`2`/`3`/`4`), `LocalDestinationGuard` path containment, privacy redaction by default on `dmesg`, and full `--json` parity.
- **Headless CLI Samsung Odin & Boot Patch Packaging (`droidforge-cli odin ...`)**:
  - Added subcommands `info` (CSC/Knox/SW REV readout), `detect`, `pit`, `inspect`, `validate`, `flash`, and `wrap-boot` (`CliCommandDispatcher.Odin.cs`) with selectable `--transport auto|heimdall|loke`, offline/online 7-point pre-flash validation, `--yes` flash authorization gate, and pure-.NET `.tar.md5` boot wrapping alongside version promotion (`versionCode = 70500`, `versionName = "7.5.0"`).

## [7.4.0] — 2026-12-29 (Pure-C# Native Samsung Loke/Odin USB Protocol Codec, Binary PIT `0x12349876` Parser & Transport Mode)

- **Pure-C# Samsung Binary PIT (`0x12349876`) Parser (`SamsungBinaryPitParser`, `SamsungTarMd5Inspector`, `SamsungOdinService`)**:
  - Parses 28-byte binary PIT headers and 132-byte partition entries directly from local `.pit` slots or Download Mode PIT dumps (`Identifier`, `PartitionName`, `FlashFileName`, `BlockSizeOrCount`) with zero external tool dependency, enabling offline Check `#7` PIT Partition Diff against loaded `.pit` files.
- **Native Loke/Odin USB Codec & Windows WinUSB Channel (`LokeProtocolCodec`, `LokeNativeSessionRunner`, `PlatformLokeUsbChannelFactory`)**:
  - Implements 1024-byte Samsung Download Mode Loke framing (`ODIN` -> `LOKE` handshake, Session Begin `0x64`, File Part Size, TotalBytes, PIT Transfer `0x65`, File Transfer `0x66`, End Session `0x67`), Windows SetupAPI + `winusb.dll` Bulk IN/OUT endpoint transport (`VID_04E8`), and `SamsungOdinTransportMode` (`Auto` / `HeimdallCli` / `NativeLokeUsb`) selectable directly inside **Firmware Center** (`Strings.*.resx` + version promotion `versionCode = 70400`, `versionName = "7.4.0"`).

## [7.3.0] — 2026-12-29 (Guided `init_boot` / `boot.img` Magisk & KernelSU Patching Helper + Odin/Fastboot Staging)

- **Pure-.NET Boot Image Inspector & Samsung AP Partition Extraction (`BootImageInspector`, `SamsungTarMd5Inspector`)**:
  - Validates AOSP `ANDROID!` (v0–v4) and `VNDRBOOT` binary headers, computes streaming SHA-256 checksums, detects Magisk/KernelSU/APatch signatures (`LooksPatchedByRootManager`), and recommends the right partition (`init_boot` vs `boot`) + slot syntax (`_a`/`_b` vs Odin) per connected device API level and manufacturer.
  - Adds selective `ExtractSpecificPartitionsAsync` (for extracting stock `init_boot.img`/`boot.img` from verified `AP_*.tar.md5` archives without full system extraction) and `CreateSingleImageOdinTarAsync` to wrap patched `.img` outputs back into valid `AP_PATCHED_*.tar.md5` containers.
- **End-to-End 4-Step Boot Patching Staging Helper (`IBootPatchStagingService`, `DeviceManagerViewModel`, `DeviceManagerView`)**:
  - Orchestrates stock `.img`/Samsung `AP_*.tar.md5` staging -> push to `/sdcard/Download` (`ITransferQueueService`) -> pulling newest `*patched*.img` back from `/sdcard/Download` -> wrapping as Samsung Odin `.tar.md5` or importing directly into **Firmware Center** (`IFirmwareCenterService`) for 11-point pre-flash verification, with full 5-culture localization (`Strings.*.resx`) and version promotion (`versionCode = 70300`, `versionName = "7.3.0"`).

## [7.2.0] — 2026-12-29 (App Manager Root Private Data Integration & Read-Only Prefs/SQLite Schema Inspector)

- **App Manager ↔ Root Private Data (`/data/user/0`) Integration (`RootAccessService`, `AppManagerViewModel`, `AppManagerView`)**:
  - Connects `IRootAccessService` directly into **Application Manager** with inline `Verify Root`, `Backup APK + /data`, `Restore /data Backup`, and `Inspect /data/user/0` workflows synchronized with global root session state (`CapabilitiesChanged`).
- **Pure-.NET Read-Only SharedPreferences & SQLite Schema Inspector (`RootAppPrivateDataParser`)**:
  - Safely enumerates `/data/user/0/<pkg>/shared_prefs/*.xml` and `/data/user/0/<pkg>/databases/*` (filtering out `-wal`/`-shm`/`-journal` sidecars) behind strict Advanced Mode + verified-root + `/data/user/0/` path scoping.
  - Adds XXE-safe `ParseSharedPrefsXml` (`<map>` entry type/key/value table with binary AXML guard) and pure-.NET in-memory SQLite 3 header & `sqlite_schema` B-tree parser (`InspectSqliteHeaderAndSchema`, supporting page sizes, UTF-8/UTF-16 encodings, WAL mode, `user_version`, and `CREATE TABLE`/`INDEX` schema objects) alongside full 5-culture localization (`Strings.*.resx`) and version promotion (`versionCode = 70200`, `versionName = "7.2.0"`).

## [7.1.0] — 2026-12-28 (Samsung Bootloader `SW REV` Anti-Rollback Protection, Live PIT Partition Diff & Heimdall Readiness Advisor)

- **Samsung `SW REV` Anti-Rollback Protection (`SamsungFirmwareSafetyParser`, `SamsungTarMd5Inspector`, `SamsungOdinService`)**:
  - Parses Samsung bootloader/package `SW REV` binary revision bits (`0..9` / `A..Z`, e.g., `S928BXXU3AXE1` -> `U3`, `BL_S928BXXS4BX12...` -> `S4`, `G998BXXSAHVK1` -> `UA`) across loaded `BL`/`AP`/`CP` slots and live ADB `ro.boot.bootloader` / `ro.build.PDA` diagnostics.
  - Displays detected `SW REV U<n>` badges directly on loaded Odin slot summaries and **hard-blocks** (`FirmwareCheckStatus.Block`) pre-flash validation & flashing whenever a loaded package revision binary is strictly lower than the active bootloader binary.
- **Live `heimdall print-pit` Parser & Partition Table Cross-Check (`SamsungPitPartitionEntry`)**:
  - Parses structured `heimdall print-pit` output blocks (`Identifier`, `Partition Name`, `Flash Filename`, `Partition Block Count`) and cross-checks allowlisted `.tar`/`.tar.md5` partition payloads against captured PIT entries in Check `#7` (`PIT Partition Table Diff`), blocking completely mismatched device PITs and warning on unlisted aliases.
- **Cross-Platform Heimdall & Download Mode USB Readiness Advisor (`FirmwareCenterViewModel`, `FirmwareCenterView`)**:
  - Adds a localized `OdinReadinessTitle` advisor panel surfacing live OS-specific driver/install setup guidance (Windows Zadig WinUSB replacement for `VID_04E8`, macOS Homebrew, Linux `udev` rules) updated dynamically during `Detect Download Mode` and `Print PIT` checks, alongside version promotion across Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 70100`, `versionName = "7.1.0"`).

## [7.0.0] — 2026-12-28 (Opt-In Root Toolkit, Samsung Odin / Download-Mode Flasher & Interactive WiX v5 Setup Wizard)

- **Opt-In Root Toolkit (`IRootAccessService`, `IRootMaintenanceClient`, `RootAccessService`, `RootMaintenanceClient`)**:
  - **Non-Intrusive Root Probing & Explicit User Verification**: Probes `su`, Magisk, KernelSU (`ksud`), and APatch presence without triggering superuser popups on connected phones; runs explicit `su -c id` verification only when initiated by the user and strictly gates all root state changes behind Advanced Mode + `RiskLevel.High` `ConfirmationRequest` + `DeviceLockMode.Exclusive`.
  - **Magisk / KernelSU Module Management & Partition Extraction**: Lists `/data/adb/modules` (`disable` / `remove` / `update` markers), toggles module enable/removal flags, installs module `.zip`s via `magisk --install-module` / `ksud module install`, and extracts live `boot` / `init_boot` / `vendor_boot` / `recovery` images from `/dev/block/by-name/` with host SHA-256 verification.
  - **Full App + Private `/data/user/0` Backup & Restore, Root File Browser & Kernel `dmesg`**: Backs up APK + private `/data/user/0/<pkg>` tarballs with SHA-256 manifests and restores ownership (`chown -R`) + SELinux labels (`restorecon -R`); adds confirmation-gated Root Browser mode to `FileManagerViewModel` and redacted kernel `dmesg` diagnostics capture + export attachment in `RepairCenterViewModel`.
- **Samsung Odin / Download-Mode Firmware Center & Windows MSI Wizard (`ISamsungOdinService`, `SamsungTarMd5Inspector`, `Lz4FrameDecoder`, `Package.wxs`)**:
  - **Pure-.NET `.tar` / `.tar.md5` / `.lz4` Inspector & Heimdall Integration**: Streams Samsung `BL`, `AP`, `CP`, `CSC` (factory wipe warning) / `HOME_CSC` (data-preserving), `USERDATA`, and `PIT` containers with embedded MD5 verification, path-traversal protection, and streaming LZ4 Frame extraction; wraps Heimdall cleanly alongside read-only CSC/Bootloader/Baseband/Knox ADB diagnostics and `adb reboot download` (strictly excluding FRP/lock-screen bypasses).
  - **Interactive WiX v5 Setup Wizard**: Upgraded Windows `.msi` packaging with `WixToolset.UI.wixext` (`WixUI_InstallDir` Welcome -> MIT License -> Install Folder -> Progress -> Finish + Launch DroidForge), `-arch x64`, `DesktopShortcut`, `AllowSameVersionUpgrades="yes"`, and promoted Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 70000`, `versionName = "7.0.0"`) to `7.0.0`.

## [6.0.0] — 2026-12-28 (Dynamic Mirror Rotation, Smooth Scroll, Viewport Drag-and-Drop, Determinate Downloads & Full Busy Localization)

- **Embedded Mirroring Polish (`MirrorServerMain`, `DeviceManagerViewModel`, `MirrorInputHelper`, `DeviceManagerView`, `MirrorPopoutWindow`)**:
  - **Dynamic Orientation Reset**: `MirrorServerMain.streamEncodedVideo` now monitors live logical display geometry changes (`1080×2400` ↔ `2400×1080`) every 250 ms and automatically reconfigures `MediaCodec` + mirror display surface with fresh `MEDIA_FLAG_CONFIG` / keyframe packets, matched seamlessly by self-describing BMP decoding in `FfmpegPipeVideoDecoder` and dynamic bitmap/input-resolution updates on Desktop.
  - **Interpolated Smooth Scroll Gestures**: `DeviceManagerViewModel.SendEmbeddedScrollGestureAsync` now interpolates 4 timed `MirrorTouchAction.Move` steps between `Down` and `Up` for realistic list/browser scroll momentum.
  - **Mirror Viewport Drag-and-Drop**: Dragging host `.apk`/`.apks`/`.xapk`/`.apkm` packages or regular files onto `EmbeddedMirrorViewportFocusHost` or `PopoutMirrorFocusHost` now routes APKs to audited installation (`IAppManagerService`) and media/documents directly into `/sdcard/Download` via `ITransferQueueService`.
- **Determinate Download Progress, 5-Culture Localization & `v6.0.0` Release**:
  - Updated `PlatformToolsDownloader` and `FfmpegToolManager` to emit byte/percentage progress (`0–95%` download, `96%` checksum, `98%` extract) parsed via `WorkspaceContext.TryExtractProgressPercent` into `BusyOverlay`'s determinate `ProgressBar`.
  - Localized all global busy/loading overlay titles and step messages in `Strings.cs` and across all 5 resource packs (`en`, `es`, `fr`, `de`, `ar`), and promoted Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 60000`, `versionName = "6.0.0"`) to `6.0.0`.

## [5.4.0] — 2026-12-28 (Global Animated Loading Dialog & Windows WiX v5 Discovery)

- **Global Animated Loading Dialog & Stacked Busy Scopes (`WorkspaceContext`, `MainWindow`, `DroidForgeStyles`)**:
  - Added `IWorkspaceContext.BeginBusyOperation(...)` nested busy-operation scopes and `MainWindow` animated orbital-spinner loading overlay (`BusyOverlay`, yielding cleanly during `ModalConfirmationService` prompts) across Companion installation, embedded mirroring startup, audio routing switches, FFmpeg/Platform-Tools downloads, APK installation, backups/restores, diagnostics/bugreports, firmware flashing, sideloading, and bootloader unlock flows.
- **Windows WiX v5 Auto-Discovery & Version Promotion (`build_and_publish.py`, `package-windows.ps1`, `release.yml`)**:
  - Updated `build_and_publish.py`, `scripts/package-windows.ps1`, and `.github/workflows/release.yml` to resolve WiX v5 (`wix.exe`) from `.dotnet/tools` and Windows PATH registry entries even when `.dotnet/tools` is missing from the current shell `PATH`, and promoted Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 50400`, `versionName = "5.4.0"`) to `5.4.0`.

## [5.3.0] — 2026-12-28 (Multi-Language / Arabic Keyboard Input, Shift+Enter Messaging & Taskbar-Preserving Fullscreen)

- **International / Arabic Keyboard Typing & Full PC Keyboard Simulation (`MirrorInputHelper`, `DeviceManagerViewModel`, `MirrorServerMain`)**:
  - Updated `MirrorInputHelper` with OS-layout `TextInput` forwarding (`HandleTextInput` + `FilterInjectableText`) while preserving raw Android `KeyEvent` dispatch (`KeyDown`/`KeyUp`) for `Enter` (send), `Shift + Enter` (newline, with `META_SHIFT_ON | META_SHIFT_LEFT_ON`), `Backspace`, `Delete`, `Tab`, navigation keys, modifier keys, function keys, and `Ctrl`/`Meta` shortcuts (excluding `AltGr` `Control + Alt`).
  - Added `SendEmbeddedDirectTextAsync` in `DeviceManagerViewModel` and wired `TextInput="OnMirrorTextInput"` on both `EmbeddedMirrorViewportFocusHost` and `PopoutMirrorFocusHost`.
  - Updated `MirrorServerMain.injectText` (`partitionTextForInjection`) to combine native `KeyCharacterMap` key events for ASCII with synchronized `INJECT_INPUT_EVENT_MODE_WAIT_FOR_FINISH` (`2`) `KEYCODE_PASTE` clipboard injection for Arabic, accented, and emoji segments, and tracked authentic `ACTION_DOWN` timestamps in `injectKey`.
- **Taskbar & Title-Bar Preserving Fullscreen Window & Clean Minimize (`MirrorPopoutWindow`, `DeviceManagerView`)**:
  - Updated `MirrorPopoutWindow.SetFullScreen` to use `WindowState.Maximized` with `SystemDecorations.Full` and `ExtendClientAreaToDecorationsHint = false`, keeping the Windows title bar and taskbar visible and synchronizing native Maximize/Restore transitions via `OnPropertyChanged`.
  - Switched `EnsurePopoutWindow()` from owned `win.Show(owner)` to independent top-level `win.Show()` (with `owner.Closed` cleanup) so minimizing goes cleanly to the Windows taskbar without leaving a floating owned-window bar overlapping the PC screen, and promoted Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 50300`, `versionName = "5.3.0"`) to `5.3.0`.

## [5.2.0] — 2026-12-28 (Embedded Mirror Pointer Capture, Companion Auto-Upgrade & Touch Synchronization)

- **Embedded Mirror Touch Coordinate & Companion Version Sync Fixes (`DeviceManagerViewModel`, `EmbeddedMirrorSetupService`, `MirrorInputHelper`, `MirrorServerMain`)**:
  - Fixed `EmbeddedMirrorSetupService.InspectPrerequisitesAsync` and `FindMatchingLocalApkAsync` to select the highest signed `VersionCode` across local Companion APKs and flag stale Verified Companions (`4.0.0` / `5.0.0`) for `UpgradeAndPinLocalApk`, and wired `DeviceManagerViewModel.StartEmbeddedMirrorCoreAsync` to check the installed Companion version and automatically install same-signer newer APKs before starting mirroring.
  - Updated `DeviceManagerViewModel.SendEmbeddedPointerAsync` and `SendEmbeddedScrollGestureAsync` to resolve and send the phone's true physical/override display resolution (adapting automatically to portrait/landscape video stream orientation) instead of sending the downscaled video frame size (`576×1280`).
  - Extracted shared `MirrorPointerSession` with Avalonia `Pointer.Capture`, `PointerCaptureLost` release synthesis, `e.Handled = true` scroll isolation, and verified non-letterbox hit gating across both `DeviceManagerView` and `MirrorPopoutWindow`.
  - Added multi-source Android display dimension queries (`DisplayManagerGlobal` + `WindowManagerGlobal` fallback), out-of-bounds clamping, and standard `TOOL_TYPE_FINGER` (`buttonState = 0`) `MotionEvent` injection in `MirrorServerMain`, and promoted Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 50200`, `versionName = "5.2.0"`) to `5.2.0`.

## [5.1.0] — 2026-12-28 (Embedded Mirror Freeze Fix, PC/Phone Audio Output Selector & Full Screen Mode)

- **Embedded Video Stream Freeze Fix (`FfmpegPipeVideoDecoder` & `MirrorServerMain`)**:
  - Identified and fixed root cause of video viewport stalling at early frames: removed `-fflags nobuffer` (which caused FFmpeg `Lavf62` pipe demuxer to drop raw Annex-B frames) in favor of `-flags low_delay -fpsprobesize 0 -probesize 2048 -analyzeduration 0 -flush_packets 1`, and added `KEY_REPEAT_PREVIOUS_FRAME_AFTER` (`100 ms`) in `MirrorServerMain` for immediate flush and live telemetry on static screens.
- **PC Speakers vs. Phone Speaker Audio Routing (`SetMirrorAudioOutputCommand`)**:
  - Added segmented `Sound: PC Speakers | Phone Speaker` selector across both inline Device Manager mirror bar and `MirrorPopoutWindow` with live hot-switching mid-session so sound can stream to PC speakers or remain natively on the phone speaker without manual restarts.
- **Borderless Full Screen Mirroring, Touch Accuracy & UI Polish**:
  - Added **Full Screen** / **Exit Full Screen** controls (`F11` toggle, `Esc` exit) to inline Device Manager and `MirrorPopoutWindow`, full 5-culture `.resx` localization, regression tests (`FfmpegMirrorDecoderTests`, `Stage5EnhancementsTests`), and promoted Desktop, CLI, packaging metadata, docs, and `DroidForgeCompanion` (`versionCode = 50100`, `versionName = "5.1.0"`) to `5.1.0`.
  - Fixed mirror mouse/touch click offset by normalizing pointer coordinates against the exact `Uniform`-fitted bitmap rectangle (`MirrorInputHelper.TryNormalizePointerPosition`) and mapping normalized coordinates to the phone's live logical display resolution inside `MirrorServerMain.DisplayController`, removed the tight viewport `MaxHeight` clamp causing bottom-border clipping, and widened `Max Size`, `Max FPS`, and `Mbps` `NumericUpDown` inputs so numeric values display cleanly.

## [5.0.0] — 2026-12-27 (Full Audit Hardening, Pop-Out Mirroring, Folder Batch Queue & Android Companion Enhancements)

- **Version Promotion & Release Automation**:
  - Promoted shared workstation version metadata (`Directory.Build.props`, `AppVersionResolver.FallbackVersion`, `app.manifest`), `DroidForgeCompanion` (`versionCode = 50000`, `versionName = "5.0.0"`, `CompanionDataExporter`, `MainActivity`), packaging scripts (`package-windows.ps1`, `package-linux.sh`, `package-macos.sh`), `.github/workflows/release.yml` (with tag-triggered `publish-github-release` upload job), `build_and_publish.py` multi-platform build/compress/publish orchestrator, `README.md`, and architecture/matrix docs to `5.0.0`.
- **Reliability, Hidden-Folder Selection & SQLite Test Stabilization**:
  - Fixed dot-prefixed hidden folder (e.g. `.AME`) selection & download enablement in File Manager so valid hidden directories on local and Android storage resolve and transfer reliably without silent button disabling.
  - Resolved DFCP ADB forward premature EOF race with retry + comprehensive on-device & host DFCP logging (`CompanionForegroundService` log buffer & log UI card).
  - Hardened pooled SQLite migration handles (`DefaultTimeout = 15s`) and serialized SQLite integration suites via `[Collection("SqliteSerialCollection")]`.
- **DFCP Socket Concurrency, Diagnostics Pull & Dynamic Verbose Logging**:
  - Separated `acceptExecutor` and `clientExecutor` with `120s` idle socket timeout in `CompanionForegroundService`, added allowlisted `companion.logs` DFCP/1 RPC (`CompanionLockMode.Shared`), and integrated redacted `companion-dfcp-logs.txt` collection into `RepairCenterService.ExportDiagnosticsBundleAsync`.
  - Introduced `ILogLevelController` (`SerilogLogLevelController`) and `AppSettings.VerboseDiagnosticsLogging` for live zero-restart Debug logging toggles in **Settings** and **Logs & History**, paired with live log severity filter pills and full-text search.
- **Pop-Out Mirroring Viewport & Folder-Grouped Transfer Queue**:
  - Extracted shared Avalonia input mapping into `MirrorInputHelper`, added standalone resizable `MirrorPopoutWindow`, live mirror FPS/codec/resolution telemetry HUD, and contextual session-error banners with direct **View Logs** navigation.
  - Upgraded `TransferQueueViewModel` & `TransferQueueView` with collapsible destination-folder batch cards (`TransferBatchGroupViewModel`), aggregate byte/file progress bars, preserved collapse state across byte ticks, batch-level Cancel/Retry controls, and a `Group by folder` toggle across all 5 localization cultures.
- **Android Companion Application Overhaul (`DroidForgeCompanion` v5.0.0)**:
  - Integrated custom adaptive launcher icon & Material XML UI polish, persisted Storage Access Framework (`ACTION_OPEN_DOCUMENT_TREE`) folder backup permissions wired into `backup.roots` / `backup.stream`, real-time battery-optimization exemption readiness indicator (`PowerManager.isIgnoringBatteryOptimizations`) with 1-tap settings shortcut, and `All` / `Warn & Err` filterable & expandable DFCP log viewer.

## [4.0.0] — 2026-12-17 (Live Audio Mirroring, Reactive Localization, UI/UX Polish & Release Hardening)

- **Version Promotion & Physical Verification Readiness (`REQ-08`)**:
  - Promoted shared workstation version metadata (`Directory.Build.props`, `AppVersionResolver.FallbackVersion`, `app.manifest`), `DroidForgeCompanion` (`versionCode = 3`, `versionName = "4.0.0"`, `CompanionDataExporter`), packaging scripts (`package-windows.ps1`, `package-linux.sh`, `package-macos.sh`), `.github/workflows/release.yml`, `README.md`, and architecture/matrix docs to `4.0.0`.
  - Added the actionable 5-gate `docs/release/v4.0.0-physical-verification-checklist.md` covering R8 Release Companion APK, `DFCP/1` mirroring & acceleration, Android 10–15 `REMOTE_SUBMIX` audio capture + OEM fallback, cross-host audio sinks & installers, and live i18n / Arabic RTL / theme polish.
- **Technical Debt & Toolchain Alignment (Phase 1 — `REQ-01`, `REQ-02`)**:
  - Removed stale `2.0.0` version fallbacks via `AppVersionResolver`, updated stale architecture/USB-monitor docstrings (`docs/architecture/overview.md`, `PollingFallbackUsbMonitor`), aligned `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties` with CI (`8.10.2`), and audited CI workflows and helper scripts (`Phase1BaselineTests`).
- **Opt-In Clean-Room `DFCP/1` Audio Forwarding & Cross-Host Playback (Phase 2 — `REQ-03`, `REQ-04`)**:
  - Implemented opt-in Android 10+ `MEDIA_KIND_AUDIO` (`REMOTE_SUBMIX`) AAC-LC ADTS capture and non-fatal OEM/legacy capability reporting in `MirrorServerMain` (`--audio` / `--no-audio` / `--audio-codec=aac`).
  - Added video/audio `DFCP/1` packet demuxing in `AdbMirrorSessionClient`, out-of-process PCM decoding via user-installed LGPL-2.1 FFmpeg (`FfmpegPipeAudioDecoder`, `IMirrorAudioDecoder`), cross-platform host playback (`IMirrorAudioSink` via `WindowsWaveOutAudioSink`, `LinuxAudioSink`, `MacOsAudioQueueAudioSink`, and `NullMirrorAudioSink`), and bounded `CleanMirrorService` audio channel isolation with live mute/unmute, volume scaling, and non-fatal fallback.
- **Live Reactive 5-Culture Localization, Arabic RTL & UI/UX Polish (Phase 3 — `REQ-05`, `REQ-06`)**:
  - Replaced startup-only lookups with live zero-reflection reactive localization (`LocalizationService`, `LocalizeExtension`) across `en`, `es`, `fr`, `de`, and `ar` (`Strings.resx` & `Strings.{es,fr,de,ar}.resx`) with zero-restart switching, Arabic `RightToLeft` workspace flow, and `LeftToRight` technical surface pinning (mirror viewport, QR canvas, `.mono` paths/endpoints, and brand medallions).
  - Added embedded audio status chip, live mute/unmute toggle, and `0%`–`100%` volume slider in Device Manager alongside Dark/Light contrast and narrow-window responsive UI refinements.
- **Security Hardening & Verification Expansion (Phase 4 — `REQ-07`)**:
  - Hardened `SerialMasker` masking and `LogSanitizer` sanitization across `DFCP/1` companion/mirror RPC transports, `CleanMirrorService`, `FfmpegPipeAudioDecoder`, and `LinuxAudioSink` stderr/exception messages.
  - Expanded `.NET 10` (`Application`, `Infrastructure`, `Desktop`) and Android JVM test suites covering `--no-audio`, live mute/unmute & volume clamping, mid-stream decoder fallback, 5-culture `.resx` placeholder/RTL parity, and `v4.0.0` packaging template invariants.

## [3.0.0] — 2026-12-15 (Clean-Room Android Companion, Embedded Mirroring & v3.0.0 Release)

- **Version Promotion to `3.0.0`**: Promoted shared workstation version metadata (`Directory.Build.props`, `DroidForgeCompanion` `versionCode = 2` / `versionName = 3.0.0`, packaging scripts, and `release.yml`) from `2.0.0-alpha.1` to `3.0.0`.
- **Clean-Room Companion & Mirroring Protocol (`DFCP/1`, Amended `ADR-003` / `ADR-008` & New `ADR-009`)**:
  - Defined mutual HMAC-SHA256 `localabstract` framing (`CompanionProtocol`, `CompanionToken`), host RPC transport (`DfcpSessionAuthenticator`, `AdbCompanionRpcClient`, `CompanionSessionService`), and mirror session transport (`AdbMirrorSessionClient`, `CleanMirrorService`).
  - Integrated verified DFCP/1 acceleration into `PimSyncService` (Contacts/SMS/Call-Logs) and `BackupService` (`backup.roots` + SHA-256 `backup.stream`), preserving standard ADB (`content query` / `IAdbSyncClient`) as the automatic zero-dependency fallback.
- **Kotlin, AndroidX & Release-Only R8 Companion APK (`android/DroidForgeCompanion`)**:
  - Built and migrated `DroidForgeCompanion` to Kotlin (`2.0.21`) + AndroidX (`core-ktx`, `appcompat`, `activity-ktx`) with `ActivityResultContracts` permission flows, `MainActivity` X.509 SHA-256 display, `CompanionForegroundService`, and `CompanionDataExporter`.
  - Enabled R8 code and resource shrinking for `release` builds only (`623.6 KB` release APK vs `3.4 MB` debug APK) with explicit `proguard-rules.pro` keep rules for `MirrorServerMain.main`, validated by `build-android-companion` CI across Debug + R8 Release.
- **Embedded Clean-Room Screen Mirroring & On-Demand LGPL-2.1 FFmpeg**:
  - Implemented `MirrorServerMain` (`app_process` `SurfaceControl`/`MediaCodec` H.264/H.265 encoder + compact binary touch, keyboard, navigation, display power, and `IClipboard` binder paste injection) paired with `FfmpegPipeVideoDecoder` (`BGRA32` pipe) and `FfmpegToolManager` (opt-in HTTPS + 64-hex SHA-256 verified LGPL-2.1 binary installer).
  - Added embedded Avalonia mirror viewport controls in Device Manager (H.264/H.265 codec selector, bitrate slider, direct keyboard forwarding, right-click Back, mouse-wheel scroll gestures, and Set & Paste clipboard sync), plus on-demand LGPL FFmpeg download UI in Settings and one-click Companion APK inspect/install/pin workflows in Settings & Connection Center.

## [2.0.0-alpha.1] — 2026-12-15 (Branch `v2.0` — Cross-Platform Companion, Automation & Localization)

- **Version Promotion**: Converted active development branch from `dev/v1.1` to `v2.0` and updated assembly metadata to `2.0.0-alpha.1`.
- **Host-Only Companion Detection & Layered Signer Verification (`DF-REQ-08` Option B)**: Added provider-agnostic optional `AppSettings.CompanionProfile`, `dumpsys package` DER X.509 certificate extraction + opt-in `base.apk` inspection, and Connection Center / Settings status controls with zero bundled APKs (`ADR-003`).
- **Android 14+ Legacy Target SDK Bypass (`PROP-04`)**: Added Advanced Mode-gated `--bypass-low-target-sdk-block` APK installation with `RiskLevel.High` disclosure confirmation, `< API 24` local inspector warnings, and `INSTALL_FAILED_DEPRECATED_SDK_VERSION` translation.
- **Legacy USB-to-Wi-Fi Bridge (`PROP-05`)**: Added `adb tcpip` (`5555` default) + `adb usb` revert workflow with unencrypted-LAN confirmation warnings in Connection Center.
- **Diagnostics, AppOps, Port Forwarding, scrcpy, CLI & Localization**: Included redacted `meminfo.json` / `meminfo.txt` in Repair Center diagnostic bundles, added AppOps search filtering, persistent/built-in port forwarding presets with Advanced Mode auto-refresh, version-gated external `scrcpy` `--no-audio` & `--new-display` controls, read-only `packages` / `forward` / `meminfo` CLI subcommands with `--json` parity, cross-platform `.resx` localization foundation (`Strings.resx` + `LocalizeExtension`), `.gitattributes` LF checkout enforcement, and `macos-latest` CI runner updates.

## [1.1.0-alpha.1] — 2026-12-08 (Branch `dev/v1.1` — Usability, Automation & Packaging)

### Added in Phase 9 (`v1.1.0` Expansion)

- **Headless CLI Packaging**: Updated `scripts/package-windows.ps1`, `scripts/package-linux.sh`, and `scripts/package-macos.sh` to publish `droidforge-cli` alongside `DroidForge`, Authenticode-sign `droidforge-cli.exe` on Windows, and symlink `/usr/bin/droidforge-cli` in Debian `.deb` packages.
- **App Manager Batch Debloat & Profile Export**: Added row selection checkboxes (blocking protected OS components), **Select Safe** OEM catalog shortcut, **Save as Profile...**, and confirmation-gated **Disable Selected...** backed by `IFleetExecutionService` undo records.
- **USB-Only PIM Exporter (`PimSyncService`)**: Added strict allowlisted `adb shell content query` (`PimContentQueryParser` & `IAdbClient.QueryContentProviderAsync`) for Contacts, SMS, and Call Logs with USB-only enforcement, explicit privacy confirmation, and atomic SHA-256 JSON export in Backup & Restore.
- **Cross-Platform CI & ViewModel Coverage**: Added `.github/workflows/ci.yml` (`ubuntu-latest`, `windows-latest`, `macos-latest`) running full Release builds, tests, and CLI/SQLite v3 smoke checks, plus `Phase9DesktopViewModelTests`.
- **Version Promotion**: Updated shared assembly metadata on `dev/v1.1` to `1.1.0-alpha.1` and resolved startup banner version dynamically from `AssemblyInformationalVersionAttribute`.

### Added in Phase 8 (`v1.1.0`)

- **Application Manager Bundle Installer & Local APK Inspector**: Added pure-.NET `LocalApkInspector` (`ILocalApkInspector`) inspecting local `.apk`, split `.apk` sets, and packed `.apks` / `.xapk` / `.apkm` archives (app icon, label, package ID, version/SDK targets, native ABIs, permissions, v1 PKCS#7 and v2/v3 `APK Sig Block 42` signing certificates, and ZIP-slip/bomb validation) inside a Pre-Install Inspector modal overlay before installation, plus ABI-aware staging extraction for `.apks`/`.xapk`/`.apkm` bundles.
- **Application Manager Runtime Controls & Android 15 Archived Filter**: Added `pm clear` confirmation-gated app data clearing, strict validated per-permission runtime `pm grant` / `pm revoke` toggles in Package Inspector, and Android 15+ `pm list packages --archived` enumeration with an **Archived** scope filter pill and badge.
- **Instant Screenshots & Full Bugreports**: Added `IAdbClient.CaptureScreenshotAsync` (`exec-out screencap -p` with PNG signature verification) and `CaptureBugreportAsync` (`adb bugreport <zip>` streaming progress + privacy disclosure confirmation), surfaced in Device Manager and Diagnostics & Repair Center.
- **External Unbundled `scrcpy` Integration**: Added optional `ToolKind.Scrcpy` auto-discovery (`PATH`, WinGet/Scoop/Chocolatey/Homebrew) and `ScrcpyPathOverride` setting, `ScrcpyProcessLauncher` (`--serial`, `--max-size`, `--max-fps`, `--stay-awake`, `--turn-screen-off`, `--no-control`, `--always-on-top`, `--record`), per-device session tracking in `ChildProcessRegistry`, and start/record/stop controls in Device Manager (zero bundled binaries or FFmpeg).
- **Live Streaming Logcat Viewer**: Added `IAdbDiagnosticsClient.StreamLogcatAsync` (`logcat -T 200 -v threadtime`), `LogcatRingBuffer` (10,000-entry circular buffer, 80 ms UI batching, real-time `LogcatPrivacyRedactor`), **All** buffer support, **Pause/Resume/Clear**, and minimum severity (`V+`/`D+`/`I+`/`W+`/`E+`) + keyword filtering in Repair Center.
- **Wireless QR Code Pairing**: Added zero-dependency ISO/IEC 18004 `QrCodeMatrixEncoder` + ephemeral `WIFI:T:ADB;S:...;P:...;;` payload generator with live `_adb-tls-pairing._tcp` mDNS auto-pairing and automatic secret discard/3-minute expiry in Connection Center.
- **Global Command Palette (`Ctrl+K`)**: Added `MainWindowViewModel` global command palette (`Ctrl+K` / header pill, `↑`/`↓`/`Enter`/`Esc`) to jump to any of the 12 sections, trigger quick device/diagnostic actions, or switch connected devices.
- **Event-Driven ADB Device Tracking & Session Persistence**: Added `IAdbDeviceTracker` / `AdbDeviceTracker` subscribing to daemon `host:track-devices-l` with exponential backoff and 120 ms debounced refreshes in `AutoRefreshCoordinator`, plus SQLite `device_sessions` persistence across connects/disconnects exposed in Logs & History.
- **OEM Debloater Catalogs & Device Quirk Advisor**: Added curated safety-tiered `OemCatalogService` (Samsung, Xiaomi/MIUI/HyperOS, OnePlus/OPPO/Realme, Motorola, Google/partner stubs with protected core OS guardrails) and OEM/transport `DeviceQuirkAdvisor` surfaced in App Manager and Connection Center.
- **Reusable Device Profiles, Multi-Device Fleet Runner & Universal Undo Journal**: Added SQLite migration v3 (`undo_records`), `DeviceIdentityHasher`, JSON `DeviceProfile` validation/export/import, multi-device pre-screened `FleetExecutionService`, deterministic per-action rollback, and UI controls in Device Manager.
- **Guided Platform-Tools Downloader & Native USB Hot-Plug Monitors**: Added license-gated HTTPS `PlatformToolsDownloader` with size + cryptographic checksum verification before atomic staging/extraction, upgraded `LinuxUsbMonitor` to kernel `AF_NETLINK` (`NETLINK_KOBJECT_UEVENT`) with `inotify` fallback, and added native macOS `MacOsIokitUsbMonitor` (`IOKit` + `CFRunLoop`).
- **Developer Quick Toggles & Window Inspector**: Added strictly allowlisted `IAdbClient` quick toggles (`stay_on_while_plugged_in`, `0x`/`0.5x`/`1x` animation scales, `debug.layout` bounds, `wm size`/`wm density` reset, top resumed activity inspector) surfaced in Device Manager.
- **Headless CLI (`DroidForge.Cli` / `droidforge-cli`)**: Added headless CLI automation entrypoint supporting `devices`, `info`, `health --json`, `screenshot`, `bugreport`, `install`, and `fleet-run --profile` with deterministic exit codes.

## [1.0.0-rc.1] — 2026-12-02 (Release Candidate 1 — Phases 2–7 + Security Audit Hardening)

### Security & Release Candidate Hardening (`1.0.0-rc.1`)

- **Backup & Restore**: Added strict manifest relative-path containment (`TryResolveContainedArchivePath`), host symlink/reparse-point blocking, and post-restore remote byte-size verification.
- **Diagnostics & Repair**: Expanded `LogcatPrivacyRedactor` to cover URL credentials, query secrets, multiline HTTP Authorization/Cookie/API-key headers, JSON/KV secrets, MAC addresses, and IPv6; enforced mandatory redaction on exported diagnostic bundles.
- **Firmware Center**: Added ZIP path-traversal and decompression-bomb guards, fail-closed checks for non-allowlisted partitions (`efs`/`persist`/etc.), missing board manifests, bootloader version mismatches, and invalid A/B slot configurations, plus live anti-TOCTOU Fastboot identity & SHA-256 revalidation immediately before flashing.
- **Recovery & Bootloader Unlock**: Added OTA ZIP traversal/bomb guards, explicit OEM-signature and irreversibility disclosures, and live anti-TOCTOU Fastboot product/lock/`get_unlock_ability` revalidation immediately before unlocking.
- **Qualification Report**: Added `docs/release/rc1-security-audit.md` and adversarial regression suite (`ReleaseCandidateSecurityTests`).

### Added in Phase 7 (Cross-Platform Packaging & Release Automation)

- **Windows Packaging**: Added WiX Toolset v5 installer template (`tools/packaging/windows/Package.wxs`), MSIX manifest template (`AppxManifest.xml.template`), and `scripts/package-windows.ps1` (self-contained publish, portable `.zip`, optional WiX `.msi`, optional Authenticode signing, and `SHA256SUMS.txt`).
- **macOS Packaging**: Added CoreCLR Hardened Runtime entitlements (`tools/packaging/macos/entitlements.plist`) and `scripts/package-macos.sh` (`.app` bundle assembly, `codesign`, `notarytool`, `.dmg`, and `SHA256SUMS.txt`).
- **Linux Packaging**: Added Debian package control template (`tools/packaging/linux/DEBIAN/control.template`) and `scripts/package-linux.sh` (`.tar.gz`, `.deb`, and `SHA256SUMS.txt`).
- **Release CI Pipeline**: Added `.github/workflows/release.yml` for tag-triggered cross-platform build, test verification, and artifact publishing.

### Added in Phase 6 (Recovery Center & Bootloader Unlock Center)

- **Recovery Center**: Added OTA `.zip` SHA-256 & payload/metadata validator, confirmation-gated `adb sideload`, controlled Recovery/Sideload reboot transitions, `/tmp/recovery.log` inspection, and official OEM hardware recovery entry guides.
- **Bootloader Unlock Center**: Added read-only Fastboot lock and `flashing get_unlock_ability` inspection, official OEM unlock policy/portal guidance, and multi-step audited `fastboot flashing unlock` (Advanced Mode + data-erasure acknowledgment + Critical confirmation; never bypasses FRP/MDM/locks).

### Added in Phase 5 (Firmware Center)

- **Local Firmware Library & Inspector**: SQLite-backed `firmware_packages` and `firmware_history`, streaming SHA-256 verification, and pure-.NET `.zip`/`.img` manifest & partition inspector (`android-info.txt`, `META-INF/com/android/metadata`, `payload.bin`).
- **11-Point Pre-Flash Compatibility Validator & Audited Flasher**: Enforces 11 hard/advisory checks (archive integrity, allowlisted partitions, device binding, manufacturer/model/board match, variant, region, anti-rollback, battery >= 50%, unlocked Fastboot state) before allowing Advanced Mode + Critical confirmation Fastboot flashing.

### Added in Phase 4 (Diagnostics & Repair Center)

- **Multi-Point Device Health Report**: Evaluates `/data` & `/sdcard` storage thresholds, battery level/thermal state, Package Manager responsiveness, uptime, and security patch age with SQLite persistence (`diagnostic_reports`).
- **Privacy-Filtered Logcat & Maintenance**: Added `IAdbDiagnosticsClient`, `LogcatPrivacyRedactor` (masks emails, non-loopback IPs, tokens, IMEIs, and serials), bundle export, and confirmation-gated non-destructive maintenance workflows (`pm trim-caches`, ADB restart, controlled reboots).

### Added in Phase 3 (Backup & Restore Center)

- **Verified Selective Shared-Storage Backups**: Preset and custom `/sdcard` backup jobs with streaming per-file SHA-256 manifests (`manifest.json`), canonical root hashing, `.droidforge-incomplete` interruption markers, SQLite persistence (`backups` / `backup_files`), standalone archive integrity verification, restore previews (`New` vs `Exists`), and confirmation-gated selective restore (`SkipExisting` / `OverwriteExisting`).

### Added in Phase 2 (File Manager & Application Manager)

- **File Manager & Transfer Queue**: Explorer-style Android storage browser, multi-selection, drag-and-drop Copy/Move, image/video thumbnails, file opening, SQLite-persisted transfer queue with disconnect recovery & SHA-256 verification.
- **Application Manager**: User/system package management, pure-.NET AXML/ARSC icon & real label extraction (including R8-obfuscated and split APKs with priority selected-app loading), `dumpsys` inspector, Open App launch, single/split APK install, export, disable, force-stop, and uninstall.

## [0.1.0] — 2026-12-01 (Rebrand to DroidForge + Phase 1 & Phase 1.5)

### Rebranding (DroidLab → DroidForge)

- **Official Product Identity**: Rebranded the solution, all 12 projects/namespaces (`DroidForge.*`), executable (`DroidForge`), CI artifacts, packaging templates, and documentation to **DroidForge** (*Control. Diagnose. Engineer.*).
- **Visual Identity & Assets**: Created original geometric vector emblem (`droidforge-logo.svg`), multi-size PNGs (`16`–`512`), native multi-frame `droidforge.ico`, refined dark graphite + cyan/blue/violet workstation theme, and About DroidForge section.
- **Backward-Compatible User Data Migration**: Added `LegacyDataMigrator` (SQLite online `BackupDatabase` + `PRAGMA integrity_check`) and `DROIDFORGE_DATA_DIR` / `DROIDLAB_DATA_DIR` compatibility so existing pre-rebranding DroidLab databases, settings, and logs transition safely without deleting legacy backups.

### Added in Phase 1.5 (Connection Engine)

- **Fastboot Engine (`IFastbootClient`)**: Implemented `FastbootParsers` and `FastbootClient` for `fastboot devices -l` enumeration, Bootloader vs. userspace `Fastbootd` classification, read-only `getvar all` + per-variable fallback queries across `stderr`/`stdout`, and confirmation-gated `fastboot -s <serial> reboot [bootloader]`.
- **USB Hot-Plug Monitoring (`IUsbMonitor`)**: Implemented `WindowsUsbMonitor` (`Win32 WM_DEVICECHANGE` via `HWND_MESSAGE` + `RegisterDeviceNotificationW`), `LinuxUsbMonitor` (`/dev/bus/usb` `inotify` watcher), and `AutoRefreshCoordinator` 400 ms event debouncing.
- **Wireless Debugging & Network ADB**: Added `NetworkEndpoint` and redacted `PairingCode` value objects, `adb mdns check` / `adb mdns services` LAN discovery, ephemeral `adb pair` workflow, and verified `adb connect` / `adb disconnect` controls in Connection Center.
- **Expanded Device Telemetry & Diagnostics**: Added bootloader lock state, verified boot state, OEM unlock support, active A/B slot, baseband, Linux kernel release, `/storage/emulated` shared storage, and Fastboot/USB/mDNS diagnostics.

### Added in Phase 1 (Foundation & Working MVP)

- **Architecture & Build**: Layered .NET 10 solution (`Core`, `Platform`, `Application`, `Infrastructure`, `Modules`, `Desktop`) with Central Package Management, deterministic builds, `TreatWarningsAsErrors`, and `NuGetAudit`.
- **Avalonia Desktop UI**: Dark workstation theme, 12-section sidebar navigation, unified Normal Mode and Advanced Mode toggle, active device context header pill, status bar, and modal confirmation overlay.
- **ADB Engine & Central Operation Engine**: Safe `SafeProcessRunner`, multi-location tool discovery, `adb devices -l`, explicit `-s <serial>` targeting, lifecycle state machine, per-device locks, SQLite + Dapper persistence, Serilog rolling file logs, and `.zip` diagnostic export.
