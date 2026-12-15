# Architectural Decision Records (Competitive Benchmarking)

> These ADRs document key strategic and architectural decisions resulting from the DroidForge competitive technical intelligence investigation (2026-12-01). They complement existing [adr-001-sqlite-dapper.md](../../architecture/adr-001-sqlite-dapper.md).

---

## ADR-002: Retain C# / .NET 10 / Avalonia UI + Clean Architecture Over WebView/Tauri/Wails/WPF

- **Status:** Accepted
- **Context:** Inspected competitors use Go+Wails (`ADBKit`), Rust+Tauri (`Droidsmith`, `DroidLink`), Kotlin+Compose (`QADB`), Python+Tkinter (`adb-manager`), and C#+WPF (`ADB-Explorer`).
- **Decision:** Keep DroidForge's existing C# / `.NET 10` / Avalonia 11.3 / MVVM / SQLite+Dapper architecture as the sole primary platform. Do **not** introduce Electron, Tauri, Wails, React, Rust, or WPF.
- **Rationale:**
  - `ADB-Explorer` proves `.NET 10` handles high-performance Android file transfers, binary APK parsing, and multi-device concurrency natively, while its WPF coupling traps it on Windows-only. Avalonia gives DroidForge the same `.NET 10` performance cross-platform.
  - WebView-based stacks (`ADBKit`, `Droidsmith`, `DroidLink`) require dual-language IPC bindings (`specta`/`wails`), browser memory overhead, and WebView CVE maintenance (e.g., Droidsmith's Tauri `2.11.1` pin for `CVE-2026-42184`).
  - DroidForge already has a verified 12-project solution with 62 passing tests and zero build warnings.
- **Consequences:** All adopted capabilities will be implemented idiomatically in C#/.NET 10 inside DroidForge's 6 existing layers.

---

## ADR-003: Strict Clean-Room Independent Implementation & First-Party Companion / On-Demand LGPL FFmpeg Policy *(Amended 2026-12-15)*

- **Status:** Accepted (Amended 2026-12-15)
- **Context:** `ADBKit` is **GPL-3.0**; `QADB` bundles precompiled FFmpeg (LGPL/GPL) and `libusb` (LGPL-2.1) DLLs; `ADB-Explorer` embeds LGPLv3, CC BY-SA 3.0, Icons8, and Vecteezy assets plus forked DLLs; `adb-manager` embeds an unlicensed `acbridge.apk`. Initially DroidForge prohibited all companion APKs and FFmpeg usage. On 2026-12-15 the project authorized a **first-party, clean-room Android Companion & Mirroring APK** and an **embedded C# mirroring viewport** with **on-demand LGPL FFmpeg libraries**.
- **Decision:**
  1. Never copy or port source code from any GPL-3.0 (`ADBKit`), unlicensed (`acbridge.apk`), or asset-encumbered repository. Author 100% original clean-room code inside DroidForge.
  2. Never reuse icons, images, or visual assets from any reference repository.
  3. Never commit third-party precompiled binaries (`adb`, `fastboot`, upstream `scrcpy`, FFmpeg, `libusb`, or external companion APKs) into DroidForge's repository or default MIT installers.
  4. **First-Party Android Companion & Server Permitted (2026-12-15 Amendment):** Maintain a first-party, clean-room Android Gradle project under `android/` producing a unified DroidForge Companion APK (signed by DroidForge, verified on-host via `DF-REQ-08` `CompanionVerificationService`). Core ADB/Fastboot features remain 100% usable without installing the companion.
  5. **On-Demand LGPL-2.1 FFmpeg Permitted (2026-12-15 Amendment):** For embedded C# screen mirroring, DroidForge may download verified **LGPL-2.1+ FFmpeg shared libraries** (compiled strictly without `--enable-gpl` flags) on explicit user request with upstream license disclosure, SHA-256 verification, and `THIRD-PARTY-NOTICES.md` attribution—never committing LGPL/GPL binary blobs to Git or linking GPL code.
- **Consequences:** DroidForge stays MIT-licensed with zero copyleft contamination in source or default installers while unlocking full first-party Android Contacts/Backup/Companion workflows and native embedded mirroring.

---

## ADR-004: Extend `IProcessRunner` / `SafeProcessRunner` With Streaming, Stdin, Binary Output & `ChildProcessRegistry`

- **Status:** Accepted (Prerequisite for Phase 2)
- **Context:** DroidForge's `SafeProcessRunner` only supports buffered UTF-8 `RunAsync`. Phase 2 requires real-time `\r`/`\n` progress streaming (`adb push`/`pull`), Phase 2.1 requires continuous Logcat streaming, raw PNG stdout (`exec-out screencap -p`), and managed long-lived child processes (`scrcpy`), and our Stage 1 security audit flagged transient OS cmdline exposure of `PairingCode` in `adb pair <endpoint> <code>`.
- **Decision:** Extend `IProcessRunner` / `SafeProcessRunner` with:
  - `RunStreamingAsync` (supporting `\r` and `\n` line flushing for progress and Logcat).
  - Optional redacted `StandardInputText` piping (to deliver `adb pair` codes via stdin rather than argv).
  - `RunBinaryAsync` (bounded stream capture for screenshots).
  - `IChildProcessRegistry` (inspired conceptually by `QADB`'s `ChildProcessRegistry` and `Droidsmith`'s `process_tree.rs`) to track and gracefully terminate all managed child processes on app exit.
- **Rejected Alternative:** Ad-hoc `Process.Start` calls inside individual modules (violates DroidForge's centralized safety invariants).
- **Consequences:** Every Phase 2 and Phase 2.1 workflow stays behind `SafeProcessRunner` with zero shell interpolation and zero orphan processes.

---

## ADR-005: Layer Per-Device `ITransferQueueService` Over `OperationEngine` (Single Engine Invariant)

- **Status:** Accepted (Phase 2 File Manager)
- **Context:** `ADB-Explorer` demonstrates the UX necessity of queuing multiple file transfers with pause/cancel/retry. DroidForge's `DeviceLockManager.TryAcquire` currently rejects concurrent exclusive operations with `OperationConflict`.
- **Decision:** Build `ITransferQueueService` in `DroidForge.Application` backed by the existing SQLite `transfer_jobs` table. It maintains one FIFO worker queue per `DeviceSerial` and executes each queued transfer item **through the existing `IOperationEngine`**, preserving `DeviceLockManager`, confirmation gating, state transitions, and unified Operation History.
- **Rejected Alternative:** Creating a separate parallel File Operation Engine (explicitly forbidden by Section 12 architectural rules and causes split audit history).
- **Consequences:** Multiple transfers to the same device queue smoothly without `OperationConflict`, while transfers to *different* devices execute in parallel.

---

## ADR-006: Isolated Clean-Room ADB Sync Protocol Component for File Manager (Milestone 2B)

- **Status:** Accepted (Revised 2026-12-01 following architectural review & live Android 13 proof)
- **Context:** `ADB-Explorer` demonstrates that talking directly to the local ADB daemon's binary Sync protocol (`LIST`/`LIS2`/`STAT`/`LST2`/`SEND`/`RECV` on `127.0.0.1:5037`) avoids fragile human-readable `ls -la` parsing across Toybox/BusyBox/OEM variations. Our live Samsung Galaxy S20 FE (Android 13) Proof 1 already demonstrated how fragile `ls` parsing is (`ls -la /sdcard` returning a single symlink line instead of directory entries, plus spacing/column differences across Android versions). `DroidLink`'s delimiter-framed persistent `adb shell` pool was also evaluated.
- **Decision:**
  1. Build the **ADB Sync protocol client** (`IAdbSyncClient` / `AdbSyncClient`) as its own **isolated, clean-room C# component** in `DroidForge.Infrastructure/Adb/Sync/` over loopback `127.0.0.1:5037` (honoring `ANDROID_ADB_SERVER_PORT`), supporting `STAT`/`LST2`, `LIST`/`LIS2`, `SEND`, and `RECV` with progress and cancellation — without depending on `AdvancedSharpAdbClient` or any forked DLLs.
  2. Do **not** build the Milestone 2B File Manager around parsing human-readable `ls` output. Restrict device shell usage strictly to canonical, POSIX-quoted, allowlisted filesystem mutations (`mkdir -p`, `mv -n`, `rm -f`, `rm -rf`) and read-only mount inspection (`/proc/mounts`).
- **Rejected Alternatives:**
  - Parsing human-readable `ls -la` as the primary File Manager backend (too fragile across OEM Toybox/BusyBox versions, locales, and symlink roots).
  - Delimiter-framed persistent `adb shell` pool (`DroidLink`) — rejected due to sentinel-collision spoofing, stateful shell corruption, and fragile cancellation.
  - Taking a dependency on forked `AdvancedSharpAdbClient.dll` — rejected due to upstream `stat_v2` bugs and binary fork maintenance burden.
- **Consequences:** Milestone 2B delivers fast, reliable, locale-independent directory browsing and structured file stat metadata from day one, cleanly isolated behind `IAdbSyncClient`.

---

## ADR-007: Order-Independent Package Parsing & Bounded Untrusted-ZIP Split-APK Installation

- **Status:** Accepted (Phase 2 App Manager)
- **Context:** Live hardware Proof 3 on a physical Samsung Galaxy S20 FE (`SM-G780F`, Android 13) revealed that `pm list packages -e -f -U -i` emits `installer=` **before** `uid:` with two spaces, and 44.4% of real packages contain multiple `=` characters in Android 11+ paths (`/data/app/~~...==/...==/base.apk=pkg`). Meanwhile `Droidsmith` (`install.rs`) demonstrated essential security bounds for `.apks`/`.xapk` archive extraction.
- **Decision:**
  1. Parse `pm list packages` using an order-independent whitespace tokenizer + `LastIndexOf('=')` for the `apkPath=packageName` body, plus lazy per-package `dumpsys package` inspection.
  2. Treat all `.apks`/`.xapk` archives as untrusted ZIPs using `.NET System.IO.Compression.ZipArchive` with hard caps (`MaxEntries=4096`, `MaxApkFiles=256`, `MaxTotalBytes=8 GiB`), strict canonical ZIP-slip rejection, isolated temp staging deleted in `finally`, and `adb install-multiple` / `PackageInstaller` session commits.
  3. Export APKs via direct `adb -s <serial> pull <apk_path> <local>` (never copying via `/sdcard/` as `adb-manager` does).
- **Consequences:** Eliminates real-world OEM parsing failures and protects host machines against malicious split-APK archives.

---

## ADR-008: Exclude Arbitrary Interactive Shell and Security-Bypass Workflows; Permit Embedded Clean-Room Mirroring *(Amended 2026-12-15)*

- **Status:** Accepted (Amended 2026-12-15)
- **Context:** `ADBKit`, `QADB`, `DroidLink`, and `adb-manager` embed interactive terminals; `QADB` bundles upstream `scrcpy`/FFmpeg/`libusb`; some consumer Android tools advertise lock-screen/FRP bypasses.
- **Decision:**
  1. Do **not** add an arbitrary interactive shell or PTY terminal (preserves DroidForge's allowlisted execution and zero-arbitrary-shell guarantees).
  2. Support embedded screen mirroring via DroidForge's **custom C# client + clean-room Android mirroring server** (`ADR-009`), while keeping external user-installed `scrcpy` (`ToolKind.Scrcpy`) available as a supported fallback.
  3. Explicitly reject any Android lock-screen, FRP, MDM, or Play Protect bypass functionality across all phases and in the first-party Android Companion app.
- **Consequences:** Keeps DroidForge's command-execution surface allowlisted and security-auditable while giving full first-party control over mirroring, contacts, and backups.

---

## ADR-009: Unified First-Party Android Companion & Clean-Room Mirroring Protocol

- **Status:** Accepted (2026-12-15)
- **Context:** Full-featured Contacts/SMS/Call-Log retrieval, structured SAF/MediaStore backups, and ultra-low-latency embedded mirroring require capabilities beyond static CLI `adb` scraping.
- **Decision:**
  1. Package a single unified clean-room Android APK under `android/` with two complementary execution surfaces:
     - **Companion App Service (`localabstract:droidforge_companion`):** Standard Android app UID using explicit runtime permissions for Contacts, Call Logs, SMS, Storage/Backup streaming, and device telemetry.
     - **Mirroring Server Entrypoint (`localabstract:droidforge_mirror`):** Clean-room `app_process` entrypoint launched inside the same installed APK (`adb shell CLASSPATH=<apk_path> app_process / com.droidforge.companion.mirror.MirrorServerMain`) for H.264/H.265/AV1 + audio streaming and input injection without per-session MediaProjection prompts.
  2. Bind sockets exclusively over ADB host-loopback (`adb forward tcp:0 localabstract:...`) after `ICompanionVerificationService` (`DF-REQ-08`) reports `Verified` against the pinned X.509 SHA-256 signer, and authenticate every connection with an ephemeral 256-bit `CompanionToken` challenge-response.
  3. Enforce strict allowlisted RPC verbs (`CompanionRpcMethod`) and bounded binary framing (`CompanionFrameCodec` / `MirrorBinaryHeader`)—never exposing a generic shell or arbitrary file-write verb.
- **Consequences:** Zero extra APKs to deploy, clean separation between Android framework data APIs and `app_process` display/input capture, and deterministic host-verified trust.
