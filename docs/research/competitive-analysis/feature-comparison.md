# Competitive Feature Comparison Matrix

> **Evidence Standard:** Every cell below is grounded in inspected source files (not README claims). UI placeholders (`PlannedModuleView`) are marked `PLANNED`, never `COMPLETE`.
> **Status Legend:**
> - `COMPLETE` — Implemented and verified via source code + automated tests (or live host/device verification where noted).
> - `PARTIAL` — Core workflow implemented, but missing key sub-features, platform coverage, or production hardening.
> - `EXPERIMENTAL` — Implemented with known reliability, security, or platform limitations.
> - `PLANNED` — Explicitly scaffolded/declared in roadmap or module catalog, not yet implemented.
> - `MISSING` — Not implemented in source code.
> - `UNKNOWN` — Insufficient source evidence.

---

## 1. Comprehensive 38-Capability Matrix

| Capability | DroidForge | ADBKit | Droidsmith | QADB | AndroidDeviceToolkit.NET | adb-manager | DroidLink | ADB-Explorer | Key Source References |
|---|---|---|---|---|---|---|---|---|---|
| **1. USB device discovery** | `COMPLETE` *(Win native + Linux inotify + macOS poll)* | `COMPLETE` | `COMPLETE` | `COMPLETE` | `PARTIAL` *(poll/manual)* | `PARTIAL` *(manual)* | `COMPLETE` | `COMPLETE` *(Win native + poll)* | `DroidForge:WindowsUsbMonitor.cs`; `ADB-Explorer:NativeMethods.Usb.cs`; `Droidsmith:adb/device.rs` |
| **2. Multi-device inventory & selection** | `COMPLETE` | `COMPLETE` | `COMPLETE` | `PARTIAL` *(global `selectDeviceId`)* | `PARTIAL` *(per-instance serial)* | `MISSING` *(omits `-s`)* | `PARTIAL` | `COMPLETE` | `DroidForge:DeviceRegistryService.cs`; `QADB:AdbTool.kt`; `adb-manager:apk_manager.py` |
| **3. Wireless ADB (mDNS + Pair + Connect)** | `COMPLETE` *(IPv4/IPv6/zone + mDNS + pair)* | `COMPLETE` | `COMPLETE` *(+ QR + risk UI)* | `PARTIAL` *(connect/tcpip)* | `PARTIAL` *(connect/disconnect)* | `PARTIAL` *(legacy tcpip 5555 only)* | `MISSING` *(USB-only by design)* | `COMPLETE` *(+ QR + mDNS)* | `DroidForge:AdbClient.cs`; `Droidsmith:adb/wireless.rs`; `ADB-Explorer:WiFiPairingService.cs` |
| **4. Fastboot enumeration & inspection** | `COMPLETE` *(read-only `getvar all` + fallback + Fastbootd)* | `COMPLETE` | `PARTIAL` *(read-only `getvar` list)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `DroidForge:FastbootClient.cs`; `ADBKit:flasher/fastboot_service.go`; `Droidsmith:Fastboot.tsx` |
| **5. Device mode classification** | `COMPLETE` *(System/Recovery/Sideload/Rescue/Bootloader/Fastbootd)* | `COMPLETE` | `PARTIAL` *(ADB + Fastboot)* | `PARTIAL` *(ADB states)* | `PARTIAL` *(ADB states)* | `MISSING` | `PARTIAL` *(ADB online)* | `PARTIAL` *(ADB/Recovery/Sideload)* | `DroidForge:AdbParsers.cs`, `FastbootParsers.cs` |
| **6. Device telemetry & info** | `COMPLETE` *(verified on live `SM-G780F`)* | `COMPLETE` | `COMPLETE` | `COMPLETE` | `PARTIAL` | `PARTIAL` *(12 props)* | `PARTIAL` | `PARTIAL` *(battery/drives)* | `DroidForge:DeviceInfoMapper.cs`; `Droidsmith:adb/device_info.rs`; `QADB:HomeScreen.kt` |
| **7. Connection & host diagnostics** | `COMPLETE` | `PARTIAL` *(BinaryStatusCard)* | `COMPLETE` *(HostDoctor + support bundle)* | `COMPLETE` *(DiagnosticsScreen)* | `MISSING` | `MISSING` | `PARTIAL` | `PARTIAL` | `DroidForge:DiagnosticsService.cs`; `Droidsmith:host_diagnostics.rs` |
| **8. Device property (`getprop`) browser** | `COMPLETE` *(searchable in Advanced Mode)* | `COMPLETE` | `COMPLETE` | `PARTIAL` | `PARTIAL` | `MISSING` | `MISSING` | `MISSING` | `DroidForge:DeviceManagerViewModel.cs`; `ADBKit:DeviceInspector.tsx` |
| **9. File browsing & navigation** | `PLANNED` | `COMPLETE` | `PARTIAL` | `COMPLETE` | `MISSING` | `EXPERIMENTAL` | `COMPLETE` | `COMPLETE` *(tabs, split, sync v2)* | `ADB-Explorer:AdbService.Sync.cs`, `DirectoryLister.cs`; `ADBKit:internal/file/list.go` |
| **10. File upload/download w/ progress & cancel** | `PLANNED` | `COMPLETE` *(stderr regex + retry)* | `PARTIAL` | `PARTIAL` | `PARTIAL` *(sync push/pull, no progress)* | `EXPERIMENTAL` *(no `-s`)* | `COMPLETE` | `COMPLETE` *(multi-lane queue)* | `ADB-Explorer:FileOperationQueue.cs`, `TransferLanes.cs`; `ADBKit:internal/file/push.go` |
| **11. Remote file mutations (mkdir/rename/delete)** | `PLANNED` | `COMPLETE` | `COMPLETE` *(canonical allowlist)* | `PARTIAL` | `MISSING` | `EXPERIMENTAL` *(unsafe quoting)* | `COMPLETE` | `COMPLETE` *(+ trash, chmod, archives)* | `Droidsmith:remote_files.rs`; `ADB-Explorer:FileDeleteOperation.cs` |
| **12. Storage mount & scoped-storage awareness** | `PARTIAL` *(`/data` + `/storage/emulated` df)* | `PARTIAL` | `PARTIAL` | `MISSING` | `MISSING` | `MISSING` | `PARTIAL` *(FAT32 note)* | `COMPLETE` *(MountTable + DriveRestrictions)* | `ADB-Explorer:DriveRestrictions.cs`, `MountTable.cs` |
| **13. Installed application inventory** | `PLANNED` | `COMPLETE` | `COMPLETE` *(+ Android 15 archived)* | `COMPLETE` *(+ icon helper)* | `PARTIAL` *(`pm list`)* | `EXPERIMENTAL` *(no `-s`)* | `MISSING` | `COMPLETE` *(Package Drive + AXML)* | `Droidsmith:adb/packages.rs`; `ADBKit:package_mgr/list.go`; `QADB:AppViewModel.kt` |
| **14. APK installation (single)** | `PLANNED` | `COMPLETE` | `COMPLETE` | `COMPLETE` | `PARTIAL` | `EXPERIMENTAL` *(no `-s`)* | `MISSING` | `COMPLETE` | `Droidsmith:install.rs`; `ADBKit:package_mgr/service.go`; `ADB-Explorer:PackageInstallOperation.cs` |
| **15. Split APK (`.apks`/`.xapk`/`.apkm`) install** | `PLANNED` | `PARTIAL` | `COMPLETE` *(bounded ZIP + session)* | `PARTIAL` | `MISSING` | `MISSING` | `MISSING` | `PARTIAL` | `Droidsmith:install.rs` |
| **16. APK uninstall / disable / enable / force-stop** | `PLANNED` | `COMPLETE` | `COMPLETE` *(+ undo journal)* | `COMPLETE` | `PARTIAL` | `EXPERIMENTAL` *(no `-s`)* | `MISSING` | `PARTIAL` *(uninstall)* | `Droidsmith:adb/actions.rs`; `ADBKit:package_mgr/uninstall.go` |
| **17. App permissions inspection / grant / revoke** | `PLANNED` | `COMPLETE` | `COMPLETE` | `PARTIAL` *(reset perms)* | `PARTIAL` *(grant/revoke)* | `MISSING` | `MISSING` | `MISSING` | `ADBKit:package_mgr/permissions_service.go`; `Droidsmith:PermissionsPanel.tsx` |
| **18. APK export (pull installed APK)** | `PLANNED` | `COMPLETE` | `COMPLETE` *(default backup)* | `COMPLETE` | `MISSING` | `EXPERIMENTAL` *(copies via `/sdcard`)* | `MISSING` | `COMPLETE` *(AppBackupOperation)* | `Droidsmith:backup.rs`; `ADB-Explorer:AppBackupOperation.cs` |
| **19. Local APK static inspection / signing check** | `MISSING` | `COMPLETE` *(`androidbinary`)* | `COMPLETE` *(+ `x509` + APK diff)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `COMPLETE` *(AXML/ARSC reader)* | `Droidsmith:apk_analysis.rs`, `apk_signing.rs`; `ADB-Explorer:AxmlManifestReader.cs` |
| **20. Curated OEM debloater / quirk database** | `MISSING` | `COMPLETE` *(`builtin_catalog.json`)* | `COMPLETE` *(10 OEM packs + quirks)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `Droidsmith:packs/*.yaml`, `quirks/*.yaml`; `ADBKit:debloater/catalog.go` |
| **21. Logcat viewer** | `MISSING` | `COMPLETE` *(batched IPC)* | `COMPLETE` | `COMPLETE` *(10k ring + batch)* | `PARTIAL` *(options model)* | `MISSING` | `MISSING` | `MISSING` | `ADBKit:shell/logcat_service.go`; `QADB:LogViewModel.kt`; `Droidsmith:Logcat.tsx` |
| **22. Bugreport collection** | `MISSING` | `MISSING` | `COMPLETE` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `Droidsmith:bugreport.rs` |
| **23. Perfetto / Layout / Network / Process tools** | `MISSING` | `PARTIAL` *(PerformancePanel)* | `COMPLETE` | `PARTIAL` *(ProcessScreen)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `Droidsmith:perfetto.rs`, `LayoutInspector.tsx`, `ProcessManager.tsx` |
| **24. Screenshot capture** | `MISSING` | `COMPLETE` | `PARTIAL` | `COMPLETE` | `MISSING` | `EXPERIMENTAL` | `MISSING` | `MISSING` | `ADBKit:device/screenshot.go`; `QADB:AdbTool.kt` |
| **25. Screen recording** | `MISSING` | `COMPLETE` *(via scrcpy)* | `PARTIAL` *(via scrcpy)* | `PARTIAL` | `MISSING` | `EXPERIMENTAL` | `MISSING` | `MISSING` | `ADBKit:scrcpy/recording.go` |
| **26. Screen mirroring (`scrcpy` integration)** | `MISSING` | `COMPLETE` *(managed download + presets)* | `COMPLETE` *(2,274-line policy/presets)* | `COMPLETE` *(bundled binaries)* | `MISSING` | `EXPERIMENTAL` *(external launch)* | `COMPLETE` | `MISSING` | `Droidsmith:scrcpy.rs`; `ADBKit:scrcpy/service.go`; `QADB:DeviceMirrorViewModel.kt` |
| **27. Interactive Terminal / Shell** | `MISSING` *(intentionally disallowed arbitrary shell)* | `COMPLETE` *(PTY)* | `COMPLETE` *(guarded Console)* | `COMPLETE` *(4 autocompleters)* | `MISSING` | `EXPERIMENTAL` | `COMPLETE` | `COMPLETE` | `ADBKit:terminal_service.go`; `QADB:TerminalController.kt`; `Droidsmith:console.rs` |
| **28. Reboot options (System/Bootloader/Recovery/Sideload)** | `COMPLETE` *(confirmation-gated ADB & Fastboot)* | `COMPLETE` | `COMPLETE` | `COMPLETE` | `PARTIAL` | `EXPERIMENTAL` | `MISSING` | `PARTIAL` | `DroidForge:AdbClient.cs`, `FastbootClient.cs`, `DeviceMaintenanceService.cs` |
| **29. Recovery / Sideload / Bootloader flashing** | `PLANNED` *(zero flash/erase in Phase 1.5)* | `COMPLETE` *(flash plans, wipe, sideload)* | `MISSING` *(intentionally read-only Fastboot)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `ADBKit:flasher/flash_plan_service.go`, `wof.go` |
| **30. Device backup / restore** | `PLANNED` *(SQLite tables created)* | `PARTIAL` *(debloat restore + APK pull)* | `COMPLETE` *(capability-gated APK + legacy TAR)* | `PARTIAL` *(APK export)* | `MISSING` | `PARTIAL` *(pull `/sdcard`)* | `PARTIAL` *(PIM + folder sync)* | `PARTIAL` *(app backup/restore)* | `Droidsmith:backup.rs`; `DroidForge:DatabaseMigrator.cs` |
| **31. PIM Sync (Contacts/SMS/Call Logs) & Companion App** | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `COMPLETE` *(Kotlin companion)* | `MISSING` | `DroidLink:sync/mod.rs`, `DataExportReceiver.kt` |
| **32. Operation engine, locking & persistent audit history** | `COMPLETE` *(SQLite + state machine + DeviceLockManager)* | `PARTIAL` *(JSON audit log, no lock engine)* | `COMPLETE` *(JSONL WAL + OS advisory lock + undo)* | `MISSING` | `MISSING` | `MISSING` | `PARTIAL` *(SQLite sync state)* | `PARTIAL` *(in-memory FileOperationQueue)* | `DroidForge:OperationEngine.cs`, `DeviceLockManager.cs`; `Droidsmith:journal/mod.rs` |
| **33. Confirmation-gated safety & Normal/Advanced Mode** | `COMPLETE` | `PARTIAL` *(dialogs)* | `COMPLETE` *(apply preview + risk badges)* | `PARTIAL` | `MISSING` | `MISSING` | `PARTIAL` | `PARTIAL` *(conflict & delete dialogs)* | `DroidForge:OperationEngine.cs`, `ModalConfirmationService.cs` |
| **34. Batch operations & multi-device fleet control** | `MISSING` | `PARTIAL` *(batch apps/files on 1 device)* | `COMPLETE` *(Fleet runner + JSON schema report)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `PARTIAL` *(batch files/apps on 1 device)* | `Droidsmith:fleet.rs`, `fleet_report.rs` |
| **35. Reusable device profiles & automation CLI/MCP** | `MISSING` | `MISSING` | `COMPLETE` *(YAML profiles + CLI + MCP)* | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `MISSING` | `Droidsmith:profile.rs`, `droidsmith_cli.rs`, `droidsmith_mcp.rs` |
| **36. Managed Platform-Tools discovery / downloader** | `COMPLETE` *(multi-tier discovery; no downloader yet)* | `COMPLETE` *(SHA-256 pinned downloader)* | `COMPLETE` *(policy-checked resolver)* | `COMPLETE` *(bundled ADB)* | `PARTIAL` *(SDK home)* | `MISSING` *(assumes PATH)* | `PARTIAL` | `COMPLETE` *(discovery + download)* | `DroidForge:ToolLocator.cs`; `ADBKit:download/manifest.go` |
| **37. Cross-platform native desktop architecture** | `COMPLETE` *(Avalonia Win/Linux/macOS; Win verified)* | `COMPLETE` *(Wails Win/Linux/macOS)* | `COMPLETE` *(Tauri Win/Linux/macOS)* | `COMPLETE` *(Compose JVM Win/Linux/macOS)* | `PARTIAL` *(.NET lib; WinForms demo)* | `PARTIAL` *(Tkinter)* | `COMPLETE` *(Tauri Win/Linux/macOS)* | `MISSING` *(Windows WPF only)* | `DroidForge.Platform/*`; `ADB-Explorer.csproj` |
| **38. Automated test suite & CI rigor** | `COMPLETE` *(62/62 tests, 6 test projects)* | `COMPLETE` *(73 test files + CI)* | `COMPLETE` *(46 tests + 4 fuzzers + 11 OEM fixtures)* | `PARTIAL` *(13 tests)* | `MISSING` *(0 tests)* | `MISSING` *(0 tests)* | `PARTIAL` *(7 tests + CI)* | `COMPLETE` *(51 MSTest suites)* | `tests/DroidForge.*.Tests/*`; `Droidsmith:src-tauri/tests/*` |

---

## 2. Per-Competitor Strategic Analysis

### 2.1 ADBKit
1. **What it does better than DroidForge:** Ships complete end-user workflows today (File Manager with progress/retry, App Manager + local APK preview + permissions, Logcat with IPC batching, scrcpy recording/mirroring, Fastboot flashing plans, SHA-256 pinned binary downloader, command palette).
2. **What DroidForge does better:** Clean C#/.NET 10 native desktop (no WebView2/JS runtime overhead), central `OperationEngine` state machine with per-device shared/exclusive locks, relational SQLite audit trail + schema migrations, native Win32/Linux USB hot-plug monitoring, strict `PairingCode` redaction and `DeviceSerial`/`NetworkEndpoint` value objects.
3. **Missing from DroidForge:** File Manager, App Manager, APK preview, Logcat, Screenshot, `scrcpy`, pinned Platform-Tools installer, Command Palette.
4. **Not worth implementing (for now):** Built-in arbitrary interactive PTY shell (violates DroidForge's safe-by-default engineering guardrails) and unguarded partition wiping/flashing until Phase 3 firmware verification exists.
5. **Engineering approaches worth studying (conceptually — GPL-3.0 prohibits copying):** `RunCommandWithStdin` for secret delivery, `RunCommandStreaming` with `OnStderrLine` progress parsing, 256-line/80ms Logcat UI batching, and SHA-256 checksum-pinned tool download manifest.
6. **Approaches to avoid:** Copying any code/assets (GPL-3.0 copyleft); single-slot transfer cancellation callback (`s.setCancel`) instead of per-operation cancellation IDs.

### 2.2 Droidsmith
1. **What it does better than DroidForge:** Deepest domain engineering for real Android servicing — split-APK `.apks`/`.xapk`/`.apkm` installation via `PackageInstaller` sessions with untrusted-ZIP bounds, Android 15+ archived app detection, OEM quirk & curated debloat packs, universal undo via `DeviceIdentity`-keyed journal, capability-gated backups, Bugreport & Perfetto capture, Fleet profile execution, and 11-OEM ADB transcript fixtures + fuzz testing.
2. **What DroidForge does better:** Relational SQLite persistence across devices/operations/transfers, native Avalonia UI without WebView2 memory footprint, deeper Fastboot inspection (`getvar all` + 10-var fallback + `Fastbootd` classification + confirmation-gated Fastboot reboot), native Win32/Linux USB hot-plug monitoring, and structured 12-section modular navigation with Normal/Advanced Mode separation.
3. **Missing from DroidForge:** Full App Manager + split-APK installer + APK analyzer, DeviceIdentity-based undo/recovery baselines, Bugreport/Logcat/scrcpy, Fleet batch execution, OEM quirk hints, and recorded multi-OEM ADB transcript test corpus.
4. **Not worth implementing (in Phase 2):** Gnirehtet reverse tethering, Perfetto UI/capture, MCP server binary, and full OEM debloat catalog curation (defer debloat packs & fleet profiles to Phase 3).
5. **Engineering approaches worth studying:** `DeviceIdentity` stem (avoiding serial collisions), untrusted-ZIP extraction caps (`MAX_ARCHIVE_ENTRIES`, `MAX_APK_FILES`, ZIP-slip rejection), canonical remote-file mutation allowlist (`mkdir`, `mv -n`, `rm -f`, `rm -rf`), capability-gated backup evidence model, and OEM ADB transcript test corpus.
6. **Approaches to avoid:** Relying on Tauri/WebView2 + prerelease `specta` pins; burying File Manager inside a small sub-tab instead of a first-class workspace module.

### 2.3 QADB
1. **What it does better than DroidForge:** Ready-to-use developer ergonomics — Logcat ring buffer (`10,000` lines + 40-line/100ms UI batching), File Browser, App Manager with real app icon extraction (`qadb-icon-helper`), KeyEvent remote control, Process viewer, `scrcpy` launcher, and `ChildProcessRegistry` clean shutdown.
2. **What DroidForge does better:** Thread-safe multi-device architecture (zero global mutable `selectDeviceId`), Fastboot enumeration, mDNS Wireless pairing, SQLite audit history, confirmation-gated operations, and clean supply chain (no committed LGPL/GPL binary blobs).
3. **Missing from DroidForge:** `ChildProcessRegistry` for long-lived spawned processes, Logcat viewer, App icon extraction, File Browser, `scrcpy` integration.
4. **Not worth implementing:** Bundling precompiled `adb`/`scrcpy`/FFmpeg/`libusb` DLLs inside the Git repository; global singleton device state.
5. **Engineering approaches worth studying:** `ChildProcessRegistry` (`terminateAll` with graceful destroy -> timeout -> forcible kill on app exit), `fileListLoadShouldApply` stale-async-response guard, and Logcat bounded ring buffer + UI batching.
6. **Approaches to avoid:** Global mutable `object AdbTool` holding `selectDeviceId` and a single `deviceMirrorProcess`; committing third-party LGPL/GPL binaries directly in repo.

### 2.4 AndroidDeviceToolkit.NET
1. **What it does better than DroidForge:** Has initial C# method signatures for `pm` (`PackageManager.cs`), `am` (`ActivityManager.cs`), and `sdkmanager` (`SdkManager.cs`).
2. **What DroidForge does better:** Almost everything — `.NET 10` async-first architecture, `ArgumentList`-only `SafeProcessRunner`, bounded stdout/stderr draining, timeouts, cancellation, Fastboot, Wireless ADB, USB hot-plug, SQLite, Avalonia UI, and 62 automated tests (vs. 0).
3. **Missing from DroidForge:** Only higher-level `pm`/`am` wrappers (which DroidForge will build cleanly on `IAdbClient` / `SafeProcessRunner`).
4. **Not worth implementing:** `SdkManager` / `JdkLocator` (IDE responsibilities, not Android servicing workstation core).
5. **Engineering approaches worth studying:** Enum modeling of `pm list packages` filters (`PackageManager.Enums.cs`) as a quick reference for C# API ergonomics.
6. **Approaches to avoid:** `ProcessStartInfo.Arguments` string concatenation, synchronous `WaitForExit()`, unbounded `List<string>` output buffers, missing timeouts, and undisposed `CancellationTokenRegistration`.

### 2.5 adb-manager
1. **What it does better than DroidForge:** Provides quick one-click device toggles (Wi-Fi/Bluetooth/Mobile Data/Airplane mode via `svc`/`cmd`), screenshot/screenrecord buttons, and basic APK/file tabs.
2. **What DroidForge does better:** Security, reliability, architecture, multi-device safety, Fastboot, Wireless mDNS pairing, UI polish, testing, and maintainability — by orders of magnitude.
3. **Missing from DroidForge:** Screenshot/screenrecord, File/APK tabs, quick hardware/network toggles (optional P2).
4. **Not worth implementing:** `ACBridge` opaque binary APK helper, Tkinter UI patterns, `/sdcard` temporary copy during APK export.
5. **Engineering approaches worth studying:** Minimal — only confirms common technician quick-action expectations (screenshot, launch app, clear app data).
6. **Approaches to avoid:** `subprocess.Popen(..., shell=True)` with f-strings (command injection), omitting `-s <serial>`, quoting remote paths as `f'"{path}"'`, bundling unlicensed APKs.

### 2.6 DroidLink
1. **What it does better than DroidForge:** Local USB-only Contacts/SMS/Call Log synchronization via an Android companion app (`DataExportReceiver`), folder sync with `.droidlinkignore` and local version history/diffing, and cross-device clipboard bridge.
2. **What DroidForge does better:** Zero-companion-app servicing (works immediately on any ADB/Fastboot device), Fastboot + Wireless ADB, central `OperationEngine` with per-device locks, strict security hygiene (no committed signing keystore, no PII staged in `/data/local/tmp/`).
3. **Missing from DroidForge:** Folder sync/versioning and PIM (Contacts/SMS/Call Logs) backup — both belong to Phase 3 Backup module, not Phase 2.
4. **Not worth implementing (in Phase 2):** Companion Android APK + IME + transparent clipboard activity (high maintenance & Play Protect/permission friction; defer to Phase 3+ if user demand validates it).
5. **Engineering approaches worth studying:** Strict no-network USB-only privacy principle for personal data backup, `xxh3` fast change hashing, and SQLite-backed sync state.
6. **Approaches to avoid:** Delimiter-framed persistent `adb shell` pool (spoofing/wedging risks vs. ADB daemon sockets), committing `.p12` keystores to Git, staging plaintext PII in `/data/local/tmp/`.

### 2.7 ADB-Explorer
1. **What it does better than DroidForge:** Best-in-class Android File Manager in .NET 10 — direct in-process ADB Sync protocol (`LIST`/`LIS2`/`STAT`/`LST2`), multi-lane USB+Wi-Fi transfer scheduler with adaptive MediaProvider rate learning, `FileOperationQueue` with pause/resume/cancel/conflict resolution, `DriveRestrictions` mount-flag inspection, pure-C# binary `AxmlManifestReader`/`ArscResourceResolver` APK metadata parser, QR wireless pairing, and 51 battle-tested file-edge-case unit tests.
2. **What DroidForge does better:** Cross-platform Avalonia UI (Windows + Linux + macOS vs. Windows-only WPF/Win32), Fastboot enumeration & inspection, central `OperationEngine` across all non-file modules, SQLite audit persistence, Normal/Advanced safety gating, and clean IP/licensing posture (no forked binary DLLs or mixed LGPLv3/CC-BY-SA/Icons8 assets).
3. **Missing from DroidForge:** Full File Manager, Transfer Queue, Mount/Drive restriction detection, QR code wireless pairing, direct ADB Sync protocol (for high-performance directory listing/stat), and pure-C# APK AXML/ARSC inspection.
4. **Not worth implementing:** Windows Cloud Files API virtual drive mounting (`DeviceMount`), MTP fallback, Win32 WMI process killing, or WPF-coupled UI controls.
5. **Engineering approaches worth studying:** Direct ADB Sync v2 (`LIS2`/`LST2`) over local TCP `127.0.0.1:5037` (eliminates `ls -la` parsing fragility and subprocess overhead), `DriveRestrictions` (`ro`/`noexec`/`noatime` mount parsing), `FileOperationQueue` states (`Waiting`/`InProgress`/`Completed`/`Failed`/`Canceled`), pure-C# `AxmlManifestReader`, and QR pairing string (`WIFI:T:ADB;S:...;P:...;;`).
6. **Approaches to avoid:** Coupling core services to WPF `Dispatcher` or Win32 APIs; checking forked third-party `.dll` binaries into Git; mixing LGPLv3/CC-BY-SA/attribution-encumbered icons into the main application bundle.
