# Reference Repository Technical Audit

> **Inspection Method:** Read-only direct inspection of Git metadata, directory trees, dependency manifests, license notices, core source files, UI components, and test suites on 2026-12-01. Zero files were modified or formatted in any reference repository.
> **Host Toolchain Inventory (for Buildability Assessment):** `.NET 9.0.313` (global) + `.NET 10.0.404` (DroidForge repo-local), `Go 1.26.4`, `rustc/cargo 1.96.0`, `Node v22.23.2` / `npm 10.9.9`, `OpenJDK 17.0.18`, `Python 3.14.7`. `wails` CLI is **not** installed. Disk constraint: `C:\` has ~100 MB free, so builds were assessed statically rather than writing artifacts into reference repositories.

---

## 1. Summary Inventory

| Repository | Remote Origin | Branch | HEAD Commit | Commits | Latest Tag | Last Commit | Maintenance | Completeness | Tests | Host Buildability |
|---|---|---|---|---:|---|---|---|---|---|---|
| **ADBKit** | `Drenzzz/ADBKit` | `main` | `3ed6c8ec` | 415 | `v2.2.0` | 2026-11-29 | Very Active | High (full app) | 73 test files (Go + Vitest) | Partial (`go` 1.26 + `node` 22 present; `wails` v3 CLI missing) |
| **Droidsmith** | `SysAdminDoc/Droidsmith` | `master` | `a56496cc` | 379 | `v0.9.19` | 2026-09-13 | Active | Very High (full app + CLI + MCP) | 46 test files + 4 fuzz targets + 11 OEM fixtures | Ready (`rustc` 1.96 >= MSRV 1.90 + `node` 22 + WebView2) |
| **QADB** | `ludoven/QADB` | `master` | `c80a11b0` | 82 | `v2.1.2` | 2026-08-07 | Active | High (full desktop app) | 13 JUnit/Kotlin tests | Ready (`JDK 17` + Gradle wrapper) |
| **AndroidDeviceToolkit.NET** | `Tarsier-Marianz/AndroidDeviceToolkit.NET` | `main` | `7f2957d2` | 5 | None | 2026-05-08 | Early / Stalled | Low (partial library + WinForms demo) | 0 | Ready (`net8.0` on global `.NET 9` SDK) |
| **adb-manager** | `Electro-Gamma/adb-manager` | `main` | `c72fe851` | 14 | `3.0` | 2025-04-07 | Inactive (>18 mo) | Moderate (basic Tkinter scripts) | 0 | Broken `requirements.txt` (`tkinter==0.1.0` invalid pip pkg; `pillow==9.5.0` stale for Py 3.14) |
| **DroidLink** | `ai2master/DroidLink` | `main` | `a517f244` | 67 | `v2.0.1` | 2026-03-21 | Moderately Active | High (desktop + Android companion) | 7 test files (Vitest + Rust) | Ready for desktop (`rustc` + `node`); Android APK needs Android SDK/Gradle |
| **ADB-Explorer** | `Alex4SSB/ADB-Explorer` | `master` | `93d0ec44` | 2,415 | `v1.1.26111` | 2026-11-30 | Very Active | Very High (mature Windows app) | 51 MSTest suites | Ready for `net10.0-windows10.0.26100.0` (with `.NET 10` SDK + Windows 10/11 SDK) |

---

## 2. Detailed Audits — Primary Reference Set

### 2.1 ADBKit (`D:\ADB_V2\ADBKit`)
- **Identity & Maintenance:** `https://github.com/Drenzzz/ADBKit.git`, `main` @ `3ed6c8ec7249ef60f82f80166586e354850eca05`, 415 commits, tags up to `v2.2.0` (2026-11-29). Very actively maintained with GitHub Actions CI (`.github/workflows/ci.yml`), `nfpm.yaml` Linux packaging, `SECURITY.md`, and `CONTRIBUTING.md`.
- **License:** **GNU General Public License v3.0 (`LICENSE`)** — strong copyleft. Zero source code or assets may be copied or adapted into a non-GPLv3 DroidForge codebase.
- **Stack:** Go `1.26.0` (`go.mod`) + Wails v3 (`v3.1.0`) + React `19.3.1` + TypeScript `~7.0.2` + Tailwind CSS v4 + Zustand + TanStack Query/Virtual + `cmdk` Command Palette + `shogo82148/androidbinary` + `creack/pty`.
- **Verified Capabilities (Source-Confirmed):**
  - **Device Management & Wireless:** `internal/device/list.go`, `monitor.go`, `reboot.go`, `screenshot.go`, `wireless.go` (`connect`, `tcpip`, wireless pairing).
  - **File Operations:** `internal/file/list.go`, `push.go`, `pull.go`, `delete.go`, `classification.go`, `service.go`. Uses `core.RunCommandStreaming` with `OnStderrLine` progress regex (`adbProgressPattern`), transient-error retry loop (`transferRetries`), `validateRemoteMutationPath`, and multi-file push.
  - **Application Management & Debloater:** `internal/package_mgr/list.go` (merges user + system scopes), `service.go` (15-min install timeout, 10-min pull timeout), `apk_preview.go` (parses local `.apk` label/metadata via `androidbinary`), `app_icons.go`, `permissions_service.go`, `pull.go`, `uninstall.go`; `internal/debloater/catalog.go` + `builtin_catalog.json` + `DebloaterConfirmDialog.tsx`.
  - **Fastboot / Flasher:** `internal/flasher/fastboot_service.go`, `flash_plan_service.go`, `methods.go`, `wof.go` — supports flashing plans, wipes, sideload (45-min timeout), and `getvar`.
  - **Developer Tools:** `internal/shell/logcat_service.go` (batched IPC: 256 lines or 80 ms interval to avoid flooding JS main thread), `terminal_service.go` (real PTY via `creack/pty`), `internal/scrcpy/service.go` + `recording.go` + `clipboard.go` + `encoder.go`.
  - **Tool Discovery & Pinned Downloader:** `internal/binary/detect.go`, `lookup_{windows,darwin,linux}.go`; `internal/download/manifest.go` pins exact SHA-256 checksums for Platform-Tools (`37.0.1`) and `scrcpy` (`5.0.1`) per `GOOS`/`GOARCH` — with a candid comment explaining how Google silently rotated a zip hash.
  - **Audit Log:** `internal/audit/audit_log.go` writes debounced JSON (up to 5,000 entries) with regex host-path redaction (`sensitivePathPattern`).
- **Architecture & Code Quality:** Clean Go package decomposition (`internal/*`) and typed Wails bindings (`frontend/bindings/`). Good process execution primitives (`RunCommand`, `RunCommandWithStdin`, `RunCommandStreaming` in `internal/core/executor.go`). **Weakness:** No central per-device lock coordinator or state machine; `internal/file/push.go` stores only a single cancel callback (`s.setCancel(cancel)`), limiting concurrent multi-transfer cancellation granularity.
- **Testing:** Strong (73 test files across Go backend unit tests including `pins_test.go`, `transfer_error_test.go`, `flash_plan_service_test.go`, `logcat_service_test.go` and React/Vitest component/store tests).

---

### 2.2 Droidsmith (`D:\ADB_V2\Droidsmith`)
- **Identity & Maintenance:** `https://github.com/SysAdminDoc/Droidsmith.git`, `master` @ `a56496cc06a88ebf689b3c2f0fd79de12c605285`, 379 commits, tags up to `v0.9.19` (2026-09-13). Exceptionally disciplined engineering repository with explicit policy JSONs (`platform-tools-policy.json`, `scrcpy-policy.json`, `release-policy.json`, `target-lifecycle-policy.json`, `contribution-schema-policy.json`), `deny.toml`, and `third-party-notices.json`.
- **License:** **MIT (`LICENSE`)** with automated `cargo-deny` license allowlist (`deny.toml`: permits only permissive licenses MIT/Apache-2.0/BSD/ISC/MPL-2.0/Unicode-3.0/Unlicense) and explicit `third-party-notices.json`.
- **Stack:** Rust `1.90+` (`src-tauri/Cargo.toml`, `tauri = 2.11.1` with `isolation` feature pinned specifically against CVE-2026-42184) + React + TypeScript + Tailwind CSS + `tauri-specta` byte-checked TS bindings + multiple CLI/lint/MCP binaries (`droidsmith`, `droidsmith-cli`, `droidsmith-mcp`, `droidsmith-pack-lint`, `droidsmith-schema-lint`).
- **Verified Capabilities (Source-Confirmed):**
  - **Device Management & Diagnostics:** `src-tauri/src/adb/device.rs`, `device_info.rs`, `health.rs`, `security_patch.rs`, `users.rs`, `device_identity.rs` (computes stable identity stem beyond raw serial), `host_diagnostics.rs` (`HostDoctor.tsx`), `support_bundle.rs` (double-redacted support export), `diagnostics.rs` (panic hook + rotating `crash.log`).
  - **Wireless ADB:** `src-tauri/src/adb/wireless.rs` + `src/routes/Wireless.tsx` + `wirelessRisk.ts` (mDNS `_adb-tls-pairing._tcp` & `_adb-tls-connect._tcp`, pairing, connect, QR support, and explicit transport trust warnings).
  - **Fastboot (Read-Only):** `src/routes/Fastboot.tsx` invokes `callLocateFastboot`, `callListFastbootDevices`, `callFastbootGetvar` for curated read-only vars (`product`, `variant`, `serialno`, `secure`, `unlocked`, `current-slot`, `slot-count`, `max-download-size`, `battery-voltage`). No flashing.
  - **Application Management & Split APK Install:** `src-tauri/src/adb/packages.rs` (1,465 lines: two-pass `pm list packages -e -f -U -i` & `-d -f -U -i`, system heuristic, installer attribution, **Android 15+ archived app detection**, lazy icon/label fetching); `src-tauri/src/install.rs` (1,311 lines: `.apk`/`.apks`/`.xapk`/`.apkm` untrusted-ZIP extraction with hard caps `MAX_ARCHIVE_ENTRIES=4096`, `MAX_APK_FILES=256`, `MAX_APK_BYTES=2GB`, `MAX_TOTAL_APK_BYTES=8GB`, `PackageInstaller` session commits so partial splits never commit, Android Advanced Protection Mode check); `apk_analysis.rs`, `apk_metadata.rs`, `apk_signing.rs` (`x509-parser`), `apkDiff.ts`.
  - **Debloating, OEM Quirks & Universal Undo Journal:** `packs/*.yaml` (10 OEM packs) + `quirks/*.yaml` (10 OEM quirk sheets) validated by JSON Schema; `src-tauri/src/journal/mod.rs` writes per-device append-only JSONL keyed by `DeviceIdentity` with both in-process mutex and cross-process OS advisory file locks (`LockFileEx` on Windows, `flock` on Unix) so GUI and CLI never race! Supports **Recovery Baselines** (`recovery_baseline.rs`) and **universal undo**.
  - **Reusable Profiles & Multi-Device Fleet Execution:** `profile.rs`, `fleet.rs` (screens all devices before probing so offline/unauthorized/untrusted devices become reportable skips rather than aborting batch), `fleet_report.rs` (shared JSON schema across GUI and `droidsmith-cli`).
  - **Capability-Gated Backup:** `src-tauri/src/backup.rs` (954 lines) makes APK export the dependable default and strictly gates deprecated `adb backup` behind `LegacyEligibilityEvidence` (`device_sdk`, `target_sdk`, `debuggable`, `allow_backup`) + uncompressed TAR validation.
  - **Remote File Management:** `src-tauri/src/remote_files.rs` (499 lines) + `FileManager.tsx` — strict canonical mutation planner allowlisting only `mkdir`, `mv -n`, `rm -f`, `rm -rf` with POSIX quoting and shell metacharacter rejection (`argv_has_shell_control_metacharacter`). Functional, though narrower than ADB-Explorer (no drag-drop, multi-lane queues, thumbnails, or conflict panels).
  - **Developer Diagnostics & Mirroring:** `Logcat.tsx`, `bugreport.rs`, `perfetto.rs`, `scrcpy.rs` (2,274 lines with presets, encoder/display probe, recovery), `gnirehtet.rs`, `LayoutInspector.tsx`, `NetworkInspector.tsx`, `ProcessManager.tsx`, `Console.tsx`.
- **Testing:** Industry-leading (46 Vitest/Rust test files, `proptest` property tests, 4 `cargo-fuzz` targets `adb_text`/`journal_jsonl`/`scrcpy_text`/`yaml_documents`, `fake_tool_contract.rs`, and 11 recorded OEM ADB transcript fixtures covering AOSP/Samsung/Xiaomi/OnePlus/Oppo/Realme/Motorola/Nothing/Amazon/Android 17).

---

### 2.3 QADB (`D:\ADB_V2\QADB`)
- **Identity & Maintenance:** `https://github.com/ludoven/QADB.git`, `master` @ `c80a11b0d67e70f66a7a558228ed5dd9b5ee22a9`, 82 commits, latest tag `v2.1.2` (2026-08-07). Active solo-developer project with GitHub Actions desktop release workflow (`.github/workflows/desktop-release.yml`) and VitePress docs.
- **License:** **MIT (`LICENSE`)**, **HOWEVER** the repository directly commits precompiled binaries under `composeApp/src/desktopMain/appResources/` and `resources/adb/` including `scrcpy.exe`, `adb.exe`, `SDL2.dll`, FFmpeg (`avcodec-61.dll`, `avformat-61.dll`, `avutil-59.dll`, `swresample-5.dll`), and `libusb-1.0.dll` (`scrcpy-NOTICE.txt` references scrcpy v3.3.4). Redistributing FFmpeg (LGPL/GPL) and `libusb` (LGPL-2.1) binaries imposes separate license compliance duties.
- **Stack:** Kotlin `2.1.21` + Compose Multiplatform `1.8.1` Desktop + Coroutines `1.10.2` + `qadb-icon-helper` Java subproject.
- **Verified Capabilities (Source-Confirmed):**
  - **Home Dashboard & Diagnostics:** `HomeScreen.kt`, `DiagnosticsScreen.kt`, `Charts.kt` (real-time charts), `DeviceRepository.kt`.
  - **Application Manager:** `AppScreen.kt`, `AppViewModel.kt` (1,292 lines: install, uninstall, clear & restart, reset permissions & restart, export APK, real icon extraction via `qadb-icon-helper` / `AppIconHelperClient.kt` with concurrency `Semaphore`).
  - **File Browser:** `FileBrowserScreen.kt`, `FileBrowserViewModel.kt` (527 lines: quick paths, sort, stale-result cancellation guard `fileListLoadShouldApply`).
  - **Logcat:** `LogScreen.kt`, `LogViewModel.kt` (396 lines: `MAX_LOG_ENTRIES = 10_000` `ArrayDeque` ring buffer, UI batching every 40 entries or 100 ms, debounced filter).
  - **Interactive Terminal with Autocomplete:** `domain/terminal/TerminalController.kt` + 4 completion providers (`CommandCompletionProvider`, `DeviceCompletionProvider`, `FilePathCompletionProvider`, `PackageCompletionProvider`).
  - **Device Control & Mirroring:** `KeyEventScreen.kt`, `DeviceControlScreen.kt`, `ProcessScreen.kt`, `DeviceMirrorViewModel.kt` (launches bundled/system `scrcpy`).
  - **Fastboot:** **Missing** (zero Fastboot support).
- **Architecture & Code Quality:**
  - **Good Pattern:** `util/ChildProcessRegistry.kt` tracks all spawned `Process` instances in a `ConcurrentHashMap` and terminates every child gracefully (`destroy()` -> 1.5s wait -> `destroyForcibly()`) on shutdown; `domain/adb/AdbCommandExecutor.kt` exposes a Kotlin `Flow<CommandOutput>` with clean `awaitClose` process cleanup.
  - **Anti-Pattern:** `util/AdbTool.kt` (897 lines) is a global mutable `object` singleton holding `var selectDeviceId: String?` and a single `@Volatile private var deviceMirrorProcess: Process?`, creating shared-state hazards in multi-device scenarios. No central operation engine or SQLite audit trail.
- **Testing:** Moderate (13 JUnit test files covering parser, path manager, `ChildProcessRegistry`, `SecurityAndPerformanceFixesTest`, `TerminalControllerPerformanceTest`, `DeviceMirrorTest`, and `SidebarNavigationStateTest`).

---

### 2.4 AndroidDeviceToolkit.NET (`D:\ADB_V2\AndroidDeviceToolkit.NET`)
- **Identity & Maintenance:** `https://github.com/Tarsier-Marianz/AndroidDeviceToolkit.NET.git`, `main` @ `7f2957d24535a7aef798b11e39823130bd718496`, 5 commits total (May 6–8, 2026), no releases/tags, no CI. Early-stage wrapper library with minimal activity since initial push.
- **License:** **MIT (`LICENSE`)**.
- **Stack:** C# / `.NET 8.0` class library (27 `.cs` files) + minimal WinForms Demo (`AndroidDeviceToolkit.NET.Demo`).
- **Verified Capabilities (Source-Confirmed):**
  - Thin wrappers around `adb` (`Adb/Adb.cs`, `AdbDevice.cs`, `AdbLogcatOptions.cs`), `pm` (`PackageManager.cs` — list, install, uninstall, enable/disable, grant/revoke, users), `am` (`ActivityManager.cs` — start/instrument), `sdkmanager` (`SdkManager.cs`), and `JdkLocator.cs`.
  - **Missing:** No Fastboot, no Wireless pairing/mDNS, no File Manager, no UI app (only a bare WinForms form), no persistence, no operation engine, no streaming progress.
- **Architecture & Anti-Patterns:**
  - `ProcessRunner.cs` uses `process.StartInfo.Arguments = builder.ToString()` (raw string concatenation rather than `ArgumentList`), blocks synchronously (`WaitForExit()`), lacks timeouts, buffers stdout/stderr in unbounded `List<string>`, never disposes `CancellationTokenRegistration`, and throws exceptions on every non-zero exit code.
- **Testing:** **None (0 test files)**.

---

## 3. Detailed Audits — Additional Reference Repositories

### 3.1 adb-manager (`D:\ADB_V2\adb-manager`)
- **Identity & Maintenance:** `https://github.com/Electro-Gamma/adb-manager.git`, `main` @ `c72fe8516c3a7f22ac16a651d622cce6bcb716ae`, 14 commits, tag `3.0`, last commit 2025-04-07 (unmaintained >18 months).
- **License:** **MIT (`LICENSE`)** for Python code, **HOWEVER** `tools/ACBridge/acbridge.apk` is a precompiled third-party/opaque APK with **no source code and no license file** — unacceptable for reuse or redistribution.
- **Stack:** Python 3 + Tkinter (`app.py`, 7 modules in `adb_manager/`) + Pillow (`requirements.txt` contains an invalid `tkinter==0.1.0` PyPI line and outdated `pillow==9.5.0`).
- **Verified Capabilities:** Basic 5-tab Tkinter utility: File Manager (`file_manager.py`), APK Manager (`apk_manager.py`), Network toggles & legacy `adb tcpip 5555` (`network_manager.py`), quick hardware buttons / screenshot / screenrecord / `scrcpy` launcher (`tools.py`), and pseudo-terminal (`terminal.py`).
- **Severe Anti-Patterns (Study as Cautionary Examples Only):**
  - `adb_manager/utils.py:L10` executes `subprocess.Popen(command, shell=True)` with raw interpolated f-strings (`f"adb -s {device_serial} shell getprop ..."`), and `apk_manager.py:L301–L347` runs `shell=True` commands — classic OS command injection vulnerabilities.
  - Most calls in `file_manager.py` and `apk_manager.py` omit `-s <serial>` (`["adb", "install", filepath]`, `["adb", "shell", "pm", "uninstall", ...]`), failing whenever 2+ devices are connected.
  - Wraps remote paths in literal double quotes inside argv (`["adb", "shell", "rm", "-r", f'"{full_path}"']`), breaking paths with `$`, `` ` ``, or `"` and introducing device-shell injection.
  - Exports APKs by copying to `/storage/emulated/0/{pkg}.apk` first instead of pulling directly or staging safely.
- **Testing:** **None (0 test files)**.

---

### 3.2 DroidLink (`D:\ADB_V2\DroidLink`)
- **Identity & Maintenance:** `https://github.com/ai2master/DroidLink.git`, `main` @ `a517f24475df33555777ea64fa5925359f68711c`, 67 commits, latest tag `v2.0.1` (2026-03-21). Includes GitHub Actions CI (`build.yml`, `test.yml`).
- **License:** **MIT (`LICENSE`)**.
- **Stack:** Rust + Tauri 2 + React 19 + TypeScript + `rusqlite` (bundled SQLite) + `xxhash-rust` + `notify` + **Android Kotlin Companion App** (`android/app/`, targeting API 31+, zero `INTERNET` permission).
- **Verified Capabilities (Source-Confirmed):**
  - **Zero-Network USB Companion Architecture:** Explicitly prohibits `adb forward` and device network sockets (`src-tauri/src/lib.rs`, `src-tauri/src/adb/mod.rs`). Desktop triggers companion app via `adb shell am broadcast -a com.droidlink.EXPORT_* --es output_path /data/local/tmp/...` (`DataExportReceiver.kt`), then pulls JSON via `adb pull`.
  - **Local PIM Sync & SQLite Persistence:** Syncs Contacts, SMS, and Call Logs into local SQLite (`src-tauri/src/db/mod.rs`, `src-tauri/src/sync/mod.rs`) with `xxh3` content hashing.
  - **Folder Sync & File Versioning:** `src-tauri/src/transfer/mod.rs` + `version/mod.rs` support `.droidlinkignore`, local `.droidlink_versions` snapshots, and `VersionDiffView.tsx`.
  - **Clipboard Bridge & IME:** `ClipboardActivity.kt` (transparent activity workaround for Android 10+ background clipboard restrictions) + `DroidLinkIME.kt`.
  - **File Manager, Mirroring, Terminal:** `filemanager/mod.rs`, `scrcpy/mod.rs`, `Terminal.tsx`.
  - **Missing:** No App Manager, no Fastboot, no Wireless ADB, no Logcat/Bugreport.
- **Notable Engineering & Security Findings:**
  - **Interesting Optimization (High Risk):** `src-tauri/src/adb/mod.rs` maintains a `PersistentShell` pool (long-lived `adb shell` per device, splitting responses via `___DROIDLINK_CMD_DONE___` sentinel). While cutting fork+exec latency 3–5×, sentinel framing over a shared stateful shell risks output spoofing (if file/SMS text contains the delimiter), wedged state on hung commands, and harder per-command cancellation compared to direct ADB daemon socket streams.
  - **Security Caveats:** `android/droidlink-companion.p12` signing keystore is committed directly in Git; staging Contacts/SMS/Call Logs as plaintext JSON in `/data/local/tmp/` transiently exposes sensitive user PII to any `shell`-privileged reader on the device.
- **Testing:** Light (7 test files: Vitest unit tests + Rust tests in CI).

---

### 3.3 ADB-Explorer (`D:\ADB_V2\ADB-Explorer`)
- **Identity & Maintenance:** `https://github.com/Alex4SSB/ADB-Explorer.git`, `master` @ `93d0ec446ba35e5af34cedd1b0eccba0ba4f1e0d`, **2,415 commits**, latest tag `v1.1.26111` (2026-11-30). Extremely mature, actively translated (Weblate), production-hardened Windows desktop application.
- **License:** **MIT (`LICENSE`)** for application code, **HOWEVER** `licences/` contains 7 third-party licenses including **LGPLv3**, **Apache 2.0**, **CC BY-SA 3.0**, **Android Robot CC-BY 3.0**, **Fluent System Icons**, **Icons8**, and **Vecteezy** attribution requirements, plus forked precompiled DLLs (`Libs/AdvancedSharpAdbClient/AdvancedSharpAdbClient.dll`, `Libs/Emoji.Wpf/Emoji.Wpf.dll`).
- **Stack:** C# / **`.NET 10.0`** (`net10.0-windows10.0.26100.0`) + WPF + `ADB Explorer.Core` + forked `AdvancedSharpAdbClient` (with `stat_v2` time-offset fix) + MSTest (`ADB_Test`).
- **Verified Capabilities (Source-Confirmed):**
  - **Gold-Standard File Manager:** Tabbed + split-view Explorer (`ExplorerTabsViewModel`, `ExplorerListHost.*`), breadcrumbs, virtualized wrap/list/details views, inline rename, drag-and-drop (`VirtualFileDataObject`), conflict resolution panels (`ConflictResolutionPanel.xaml`), device trash (`TrashHelper.cs`), archive browsing/create/extract (`ArchiveExtract.*.cs`), thumbnails & media preview (`ThumbnailService.*.cs`), file permissions editor (`PermissionsEditViewModel.cs`), search (`AdbService.Search.cs`).
  - **Direct ADB Sync Protocol (In-Process):** `Services/ADB/AdbService.Sync.cs` executes `LIST`/`LIS2` and `STAT`/`LST2` directly over pooled ADB daemon TCP sockets (max 4 pooled `SyncService` per device) — zero `adb.exe` or device shell spawn per `stat`/`ls`!
  - **Adaptive Multi-Lane Transfer Scheduler:** `Services/FileOperation/TransferLanes.cs` + `SharedStorageRates.cs` + `FileOperationQueue.cs` schedule transfers across USB + Wi-Fi simultaneously, start oversized USB-only files first, and **learn each phone's MediaProvider file-creation rate** in shared storage while recognizing that `Android/data` and `Android/obb` are unindexed (~5× faster for small files).
  - **Drive & Mount Restrictions Model:** `Models/Drive/DriveRestrictions.cs` + `MountTable.cs` inspect mount flags (`ro`, `noexec`, `noatime`) to accurately gate symlinks, invalid filenames, read-only mounts, and APK execution before operations fail.
  - **Wireless Pairing & QR:** `Services/ADB/WiFiPairingService.cs` + `MdnsService.cs` + `QrGenerator.cs` (`WIFI:T:ADB;S:<service>;P:<password>;;`).
  - **App Package Drive & Pure-C# APK Parser:** `PackageInstallOperation.cs`, `AppBackupOperation.cs`, `AppRestoreOperation.cs`, plus pure-C# binary AndroidManifest/ARSC parsers (`AxmlManifestReader.cs`, `ArscResourceResolver.cs`, `ApkVectorIconRenderer.cs`).
  - **Windows-Only Deep Integrations:** Cloud Files virtual drive mount (`DeviceMount\*`), MTP fallback (`MtpDevice.cs`), WMI child process kill (`Win32_Process` in `ProcessHandling.cs`).
  - **Missing:** No Fastboot, no Logcat, no Bugreport, no scrcpy, no cross-platform UI (strictly Windows WPF, though `ADB Explorer.Core/Platform/Linux/` shows early exploratory Linux shell abstractions).
- **Testing:** Mature (51 MSTest suites in `ADB_Test/` including `TransferLanes`, `FileMergeHelperTests`, `FileNameEncodingTests`, `IllegalNameSubstitutionTests`, `DeviceMountStressTests`, `AppBackupTests`, `ArchiveTests`).
