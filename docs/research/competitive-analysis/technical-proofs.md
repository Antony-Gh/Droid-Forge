# Technical Feasibility Proofs (Phase I)

> **Execution Date:** 2026-12-01
> **Host Environment:** Windows 11 (`10.0.26100.0`), `.NET 10.0.404` (repo-local), `Python 3.14.7`, real Android SDK Platform-Tools `37.0.0-14910828` (`adb.exe` & `fastboot.exe`).
> **Live Hardware Attached (Read-Only Non-Destructive Probes Only):** Physical **Samsung Galaxy S20 FE (`SM-G780F`, codename `r8s`, Android 13 / API 33, Exynos 990, serial masked `RF8N***RJW`)**. Zero writes, installs, reboots, or mutations were executed on the device.
> **Production Code Impact:** Zero DroidForge source files modified; zero new dependencies added; all scratch proof scripts ran in the conversation scratch directory.

---

## Proof Summary Table

| # | Proof Area | Environment | Outcome | Critical Discovery / Architectural Takeaway |
|---|---|---|---|---|
| **P1** | ADB File Listing (`ls -la`), Scoped Storage & POSIX Quoting | Host + **Live `SM-G780F` (Android 13)** | **PASS (Caught Real Bug)** | **`ls -la /sdcard` returns 1 symlink line!** Must append trailing `/` (`ls -la /sdcard/`). Adversarial filenames safely quoted via POSIX single-quote escaping + NUL/newline rejection. |
| **P2** | Streaming Transfer Progress (`\r`/`\n`) & Cancellation Latency | Host child process + `adb 37.0.0 --help` | **PASS** | Byte/char-level `\r` splitting captured 15 real-time `%` ticks; mid-stream termination completed in **3.12 ms** with zero orphan process. Confirms `IProcessRunner.RunStreamingAsync` design. |
| **P3** | APK Package Inventory Parsing (`pm list packages -e/-d -f -U -i`) | Host + **Live `SM-G780F` (603 Real Packages)** | **PASS (Caught Major Real Bug!)** | On real Android 13, **`installer=` precedes `uid:`** (separated by 2 spaces!), breaking positional regexes (`0/603` matched initially!). **268/603 (44.4%)** lines contain multiple `=` chars in Android 11+ paths. Must use order-independent tokenizer + `LastIndexOf('=')`. |
| **P4** | Split-APK Archive Bounds, ZIP-Slip Defense & `install-multiple` Args | Host synthetic `.apks`/`.xapk` + `adb 37.0.0 --help` | **PASS** | Confirmed `adb 37.0.0` supports `install-multiple [-lrtsdpg] [--no-streaming] PACKAGE...`; ZIP-slip (`../../evil.apk`) rejected before extraction; hard entry/size caps validated. |
| **P5** | Logcat `threadtime` Parsing, Ring Buffer & UI Batching | Host (25k burst) + **Live `SM-G780F`** | **PASS** | Live `adb logcat -d -t 5 -v threadtime` matched `5/5`; 25,000-line burst parsed in **162.63 ms (~153,723 lines/sec)** into 98 batches capped cleanly at 10,000 entries. |
| **P6** | External Tool Presence (`adb`, `fastboot`, `scrcpy`) & `ANDROID_USER_HOME` | Host Windows 11 | **PASS** | `adb`/`fastboot` `37.0.0-14910828` found in Android SDK (not on `PATH`); `scrcpy` absent on host — confirms optional external discovery rather than hard dependency. Confirmed `adb 37.0.0` requires writable `USERPROFILE\.android` (which DroidForge's `AdbEnvironmentHelper` handles via `DROIDFORGE_ADB_HOME`). |
| **P7** | Multi-Device Lock Isolation & Existing Operation Engine | DroidForge `.NET 10` xUnit Suite | **PASS (`62/62`)** | Verified `DeviceLockManager` isolates per-serial Exclusive/Shared locks cleanly; confirms a per-device `ITransferQueueService` can serialize jobs on Device A while Device B runs concurrently through the single `OperationEngine`. |

---

## Detailed Experimental Evidence

### Proof 1 — ADB File Listing, Scoped Storage & POSIX Quoting
- **Live Device Probe (`SM-G780F`, Android 13, strictly read-only):**
  - `adb -s <serial> shell ls -la /sdcard` -> `rc=0`, **`lines=1`**:
    `lrw-r--r-- 1 root root 21 2008-12-31 17:00 /sdcard -> /storage/self/primary`
  - `adb -s <serial> shell ls -la /storage/emulated/0/Android/data` -> `rc=0`, `lines=230` (`drwxrwx--x ... root sdcard_rw` — ADB `shell` UID 2000 CAN inspect `Android/data` on Android 13!).
  - `adb -s <serial> shell ls -la /data/data` -> `rc=1`, `stderr='ls: /data/data: Permission denied'`.
- **Host Adversarial POSIX Quoting Test:**
  - `"/sdcard/My Vacation '26 (1).mp4"` -> `'/sdcard/My Vacation '"'"'26 (1).mp4'` (`OK`)
  - `"/sdcard/foo; rm -rf /; $(id)"` -> `'/sdcard/foo; rm -rf /; $(id)'` (`OK`)
  - `"/sdcard/bad\nline"` -> **REJECTED** (`Control character rejected`)
  - `"/sdcard/nul\x00byte"` -> **REJECTED** (`Control character rejected`)
- **Design Conclusion for Phase 2:**
  1. Always normalize browsed directory paths with a trailing `/` when invoking `ls -la <quoted_dir>/` (or use direct ADB Sync `LIST`/`LIS2` in Phase 2.1) so symlink roots like `/sdcard` expand properly.
  2. Never treat non-zero `ls` exit codes on `/data/data` as fatal app errors — map `Permission denied` cleanly to `ErrorCode.PermissionDenied` with a `Restricted (Root or Debuggable App Required)` UI banner.

### Proof 2 — Streaming Transfer Progress & Cancellation Latency
- **Verified `adb 37.0.0-14910828` CLI Syntax:**
  - `push [--sync] [-z ALGORITHM] [-Z] LOCAL... REMOTE`
  - `pull [-a] [-z ALGORITHM] [-Z] REMOTE... LOCAL`
- **Live Child-Process Streaming & Cancellation Benchmark:**
  - Spawned a child process emitting `\r`-terminated ADB-style progress updates (`[  1%] /sdcard/large_backup.tar\r` .. `[100%] ...`).
  - Reading stream characters and flushing on both `\r` and `\n` captured all 15 sequential percentage ticks (`[1, 2, 3, ..., 15]`) in real time (standard `ReadLineAsync()` misses `\r`-only updates until `\n`!).
  - Cancelling at 15% terminated and reaped the child process in **3.12 ms** with zero hung pipe readers.
- **Design Conclusion for Phase 2:** `SafeProcessRunner.RunStreamingAsync` MUST split chunks on **both `\r` and `\n`** when `SplitOnCarriageReturn = true`, while keeping `KillEntireProcessTree = false` for `adb` transfers so cancelling a push/pull never kills the shared host `adb` server daemon.

### Proof 3 — APK Package Inventory Parsing (Major Live-Device Catch!)
- **Live Device Probe (`SM-G780F`, Android 13, 603 real packages):**
  - `adb -s <serial> shell pm list packages -e -f -U -i` -> `rc=0`, **518 enabled packages** (`188` lines with `count('=') > 2`).
  - `adb -s <serial> shell pm list packages -d -f -U -i` -> `rc=0`, **85 disabled packages** (`80` lines with `count('=') > 2`).
  - **Actual live output line shape:**
    ```text
    package:/system/priv-app/CallContentProvider/CallContentProvider.apk=com.samsung.android.incall.contentprovider  installer=null uid:10052
    package:/product/priv-app/FamilyLinkParentalControls/FamilyLinkParentalControls.apk=com.google.android.gms.supervision  installer=null uid:10219
    ```
  - **What Broke:** Our initial synthetic positional regex assumed `uid:` came *before* `installer=` (`package:<body> uid:<n> installer=<pkg>`), yielding **`0 / 603` parsed lines on real hardware!**
- **Design Conclusion for Phase 2:** Implement `AdbPackageParsers.ParsePackageLine` as an **order-independent tokenizer**:
  1. Strip leading `package:`.
  2. Split remaining string on whitespace (`StringSplitOptions.RemoveEmptyEntries`).
  3. Token 0 is the `apkPath=packageName` (or bare `packageName` for Android 15+ archived apps): if it starts with `/` and contains `=`, split on **`LastIndexOf('=')`** (never `IndexOf` or `.Split('=')`!) so `/data/app/~~base64==/...==/base.apk=com.example.app` parses cleanly.
  4. Scan remaining tokens in **any order** for `uid:` and `installer=` prefixes (mapping `installer=null` to `null`).
  5. Note: `adb shell pm list packages` returns all 603 packages in ~150 ms; never run `dumpsys package` in a loop for all 603 apps upfront — fetch `dumpsys package <pkg>` **lazily** on selection or bounded background concurrency!

### Proof 4 — Split-APK Archive Validation & `install-multiple` Command Safety
- **Verified `adb 37.0.0-14910828` CLI Syntax:**
  - `install-multiple [-lrtsdpg] [--instant] [--no-streaming] PACKAGE...`
- **Synthetic `.apks` / `.xapk` Validation Results:**
  - Valid 3-split `.apks` (`base.apk`, `split_config.arm64_v8a.apk`, `split_config.en.apk`): **PASSED** bounds check (`max_entries=4096`, `max_apks=256`, `max_total_bytes=8 GiB`).
  - Adversarial `.xapk` containing `../../evil.apk`: **REJECTED** (`ZIP-slip path traversal rejected: ../../evil.apk`) before touching disk.
- **Design Conclusion for Phase 2:** Extract validated `.apk` entries to a unique app-owned temp folder via `System.IO.Compression.ZipArchive`, verify each extracted path starts with `Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar`, pass absolute paths via `ProcessStartInfo.ArgumentList` to `adb -s <serial> install-multiple`, and delete the staging folder in `finally`.

### Proof 5 — Logcat High-Rate Streaming, Ring Buffer & Live Validation
- **Live Device Probe (`SM-G780F`):** `adb -s <serial> logcat -d -t 5 -v threadtime` returned `rc=0`, `5/5` lines matched `threadtime` regex cleanly.
- **Host Throughput Proof:** Parsed **25,000 synthetic `threadtime` lines in 162.63 ms (~153,723 lines/sec)** into 98 batches of 256 lines, bounded cleanly to a `10,000`-entry ring buffer.
- **Design Conclusion for Phase 2.1:** In C#/.NET 10 with `[GeneratedRegex]` + `Channel<LogcatEntry>` (bounded drop-oldest) + 80 ms UI flush timer, Avalonia will stay completely responsive even during Android boot-up log storms.

### Proof 6 — External Tool Discovery & Live Host `SM-G780F` Phase 1.5 Telemetry Validation
- Confirmed `adb.exe` & `fastboot.exe` (`37.0.0-14910828`) live under `C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools` (not on system `PATH`), and `scrcpy` is absent on this host.
- Confirmed live `SM-G780F` telemetry matches DroidForge's Phase 1.5 `DeviceInfoMapper` design (including nullable `OemUnlockSupported = null` when `ro.oem_unlock_supported` is empty, nullable `ActiveSlot = null` on A-only Samsung hardware, and dual-SIM comma-separated `gsm.version.baseband`).

### Proof 7 — Multi-Device Lock Isolation & Operation Engine Compatibility
- Verified all `62/62` existing DroidForge xUnit tests pass (`Core: 38`, `Platform: 2`, `Application: 8`, `Infrastructure: 9`, `Integration: 4`, `Desktop: 1`), including `DeviceLockManager` per-serial concurrency tests (`ApplicationEngineAndServicesTests.cs`).
- Confirms that layering `ITransferQueueService` (one serialized worker queue per `DeviceSerial`) on top of `IOperationEngine` enables simultaneous transfers to Device A and Device B while preventing `OperationConflict` errors when a user queues 5 files to Device A.
