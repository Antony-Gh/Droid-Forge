# DroidForge — Milestone 2B Implementation Prompt & Technical Specification

## File Manager, Isolated Clean-Room ADB Sync Protocol & Persistent Per-Device Transfer Queue

> **Product:** DroidForge (`v0.1.0` -> `v0.2.0` Module 1) — *Control. Diagnose. Engineer.*
> **Verified Repository Baseline:** `E:\Projects\DroidForge` (`master` @ `a6d43ea`, 12 projects, Debug & Release builds `0 Warning(s), 0 Error(s)`, `75/75` automated tests passing)
> **Scope Boundary:** **File Manager and underlying transfer infrastructure ONLY.** Do **NOT** start Application Manager (`Milestone 2C`) or Phase 3 modules.
> **Critical Gate Rule:** **Protocol correctness is Gate 1.** Do NOT build the File Manager UI or Transfer Queue until the isolated ADB Sync protocol component passes 100% of its protocol-level unit tests.

---

## 1. Your Role and Mission

You are acting as a Principal .NET Systems Engineer, Android Protocol Engineer, Security Engineer, and Avalonia UI Specialist implementing **Milestone 2B — File Manager** inside the existing DroidForge solution (`E:\Projects\DroidForge`).

Your mission is to deliver a production-grade, cross-platform Android File Manager built on an **isolated, clean-room C# ADB Sync protocol client** (`STAT`, `LST2`, `LIST`, `LIS2`, `SEND`, `RECV`), a **scoped-storage and mount-restriction capability model**, a **persistent per-device transfer queue** backed by SQLite and orchestrated strictly through `OperationEngine`, and a **polished Avalonia File Manager UI** with zero fake data.

---

## 2. Authoritative Architecture & Non-Negotiable Rules

### Preserve Existing Stack & Layer Boundaries

- **Stack:** C# / `.NET 10` / Avalonia `11.3` / `CommunityToolkit.Mvvm` / `Microsoft.Extensions.DependencyInjection` / SQLite (`Microsoft.Data.Sqlite` + `Dapper`) / Serilog / xUnit.
- **Layers:** `DroidForge.Core` -> `DroidForge.Platform` -> `DroidForge.Application` -> `DroidForge.Infrastructure` -> `DroidForge.Modules` -> `DroidForge.Desktop` -> `tests/*`.
- **Zero unapproved external NuGet packages:** Implement ADB Sync directly over `.NET 10` `System.Net.Sockets.TcpClient` / `NetworkStream` / `System.Buffers.Binary.BinaryPrimitives`. Do **not** add `AdvancedSharpAdbClient` or forked DLLs.

### Non-Negotiable Engineering Invariants

1. **Use ADB Sync, NOT `adb shell ls`:** All directory listing, stat metadata, file upload, and file download MUST run over the isolated ADB Sync binary protocol (`STAT`/`LST2`/`LIST`/`LIS2`/`SEND`/`RECV`). Never build the File Manager by parsing human-readable `ls -la` output.
2. **Single Operation Engine:** Every mutating file action (`CreateDirectory`, `Rename`, `Delete`) and every queued transfer (`Upload`, `Download`) MUST execute through the existing `IOperationEngine` (`OperationEngine`) and `DeviceLockManager`. Do **not** create a second operation engine.
3. **Zero Direct ADB Calls from ViewModels:** `DroidForge.Desktop` ViewModels communicate exclusively with Application services (`IFileManagerService`, `ITransferQueueService`), never directly with `IAdbSyncClient`, `IAdbClient`, or `IProcessRunner`.
4. **Zero Shell Interpolation:** Host processes continue running exclusively through `SafeProcessRunner` (`ProcessStartInfo.ArgumentList`, shell blocklist). Device-side shell calls (restricted strictly to allowlisted `mkdir -p`, `mv -n`, `rm -f`, `rm -rf`, and read-only `/proc/mounts` inspection) MUST validate paths through `RemotePath` and quote every argument via `PosixShellEscaper`.
5. **Independent Per-Device Queues & Locks:** Transfers targeting Device A and Device B MUST have independent FIFO queues and independent `DeviceLockManager` locks so Device A's slow upload never stalls Device B.
6. **Honest Filesystem & Recovery Semantics:**
   - Never assume unrestricted filesystem access; surface scoped-storage, `Permission denied`, read-only (`ro`), `noexec`, and FAT32 4 GiB limits accurately.
   - Persist transfer queue jobs to SQLite (`transfer_jobs`). On startup recovery after an interruption, mark in-flight jobs truthfully as `Interrupted` / `Failed` (retryable from start). **Never claim byte-level resume unless an explicit, checksum-verified resume protocol is implemented and tested.**
   - Download into a temporary host file and atomically move into place only after `DONE` completes so cancelled or failed downloads never leave corrupted destination files.
7. **Confirmation-Gated Destructive Actions:** File/directory deletion MUST require explicit modal confirmation (`RiskLevel.High`, `DataLossPossible = true`). Overwrite conflicts MUST prompt or follow explicit user policy (`Skip` / `Overwrite` / `KeepBoth`).
8. **Clean-Room IP Discipline:** Never copy source code, icons, or assets from GPL-3.0 `ADBKit` or any reference repository (`ADB-Explorer`, `Droidsmith`, `QADB`, `adb-manager`, `DroidLink`).
9. **Preserve History & Existing Tests:** Never rewrite Git history; keep all **75 existing tests** passing alongside all new Milestone 2B tests, with `0 Warning(s), 0 Error(s)` in both Debug and Release builds.

---

## 3. Repository Audit Checklist (Do First Before Coding)

Inspect these existing files before writing code:

- `src/DroidForge.Infrastructure/Database/DatabaseMigrator.cs` — verify the existing v1 `transfer_jobs` table schema:

  ```sql
  CREATE TABLE IF NOT EXISTS transfer_jobs (
      id                TEXT PRIMARY KEY NOT NULL,
      device_serial     TEXT NOT NULL,
      direction         TEXT NOT NULL,
      source_path       TEXT NOT NULL,
      destination_path  TEXT NOT NULL,
      total_bytes       INTEGER NULL,
      transferred_bytes INTEGER NOT NULL,
      state             TEXT NOT NULL,
      error_message     TEXT NULL,
      created_at        TEXT NOT NULL,
      completed_at      TEXT NULL
  );
  ```

- `src/DroidForge.Application/Operations/OperationEngine.cs` & `DeviceLockManager.cs`
- `src/DroidForge.Infrastructure/Processes/SafeProcessRunner.cs` & `ChildProcessRegistry.cs`
- `src/DroidForge.Modules/FileManager/FileManagerModule.cs`
- `src/DroidForge.Desktop/ViewModels/MainWindowViewModel.cs` & `src/DroidForge.Desktop/Views/MainWindow.axaml`
- `docs/research/competitive-analysis/decision-records.md` (`ADR-005`, `ADR-006`) and `technical-proofs.md` (`Proof 1`, `Proof 2`).

*(Reminder for Windows environment in `E:\Projects\DroidForge`: `C:\` has low disk space — always direct `DOTNET_CLI_HOME`, `NUGET_PACKAGES`, `TEMP`, and `TMP` to git-ignored directories under `E:\Projects\DroidForge\` and use `.\.dotnet\dotnet.exe` with `--no-restore --disable-build-servers -m:1`.)*

---

## 4. Phased Implementation Plan & Mandatory Gates

Execute strictly in the following gated order, committing each gate atomically with detailed commit messages.

---

### GATE 1 — Isolated Clean-Room ADB Sync Protocol Component (Protocol-First Gate)

**Goal:** Build and exhaustively test the loopback ADB daemon & Sync wire protocol in complete isolation before touching Application services or UI.

#### 1.1 Core Contracts (`src/DroidForge.Core/`)

- **Value Object:** `ValueObjects/RemotePath.cs`
  - Enforces absolute POSIX paths starting with `/`, normalizes duplicate slashes (`//` -> `/`) and trailing slashes (preserving `/` for root), rejects `null`/empty, NUL (`\0`), `\r`, `\n`, and path traversal segments (`..`, `.`) after normalization.
  - Exposes `Combine(string childName)`, `Parent`, `FileName`, `IsProtectedSystemRoot` (blocks destructive mutations on `/`, `/system`, `/vendor`, `/product`, `/data`, `/storage`, `/storage/emulated`, `/storage/emulated/0`, `/sdcard`).
- **Models:**
  - `Models/AdbSyncEntry.cs` — `Name`, `FullPath`, `Mode` (`uint` POSIX mode bits), `Kind` (`File`, `Directory`, `Symlink`, `CharacterDevice`, `BlockDevice`, `Fifo`, `Socket`, `Unknown`), `Size` (`long`), `ModifiedAt` (`DateTimeOffset?`), `CreatedAt` (`DateTimeOffset?`), `AccessedAt` (`DateTimeOffset?`), `Uid` (`uint?`), `Gid` (`uint?`), `Exists` (`bool`), `Errno` (`uint`).
  - `Models/TransferProgress.cs` — `BytesTransferred`, `TotalBytes` (`long?`), `Percentage` (`double?`), `BytesPerSecond` (`double?`), `CurrentItemName` (`string?`).
- **Interface:** `Interfaces/IAdbSyncClient.cs`
  - `Task<Result<AdbSyncEntry>> StatAsync(DeviceSerial serial, RemotePath path, bool followSymlinks = false, CancellationToken cancellationToken = default);`
  - `Task<Result<IReadOnlyList<AdbSyncEntry>>> ListDirectoryAsync(DeviceSerial serial, RemotePath path, CancellationToken cancellationToken = default);`
  - `Task<Result<long>> SendFileAsync(DeviceSerial serial, Stream localSource, long? totalBytes, RemotePath remoteDestination, uint unixMode, DateTimeOffset modifiedAt, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default);`
  - `Task<Result<long>> ReceiveFileAsync(DeviceSerial serial, RemotePath remoteSource, Stream localDestination, long? expectedTotalBytes = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default);`

#### 1.2 Isolated Infrastructure Implementation (`src/DroidForge.Infrastructure/Adb/Sync/`)

Build cleanly separated, stream-testable components (inject an `IAdbSocketFactory` so protocol framing tests run deterministically over in-memory streams / loopback test listeners without requiring a live ADB server):

1. **`AdbDaemonTransport.cs`**
   - Connects **strictly to `IPAddress.Loopback`** (`127.0.0.1`), port from `ANDROID_ADB_SERVER_PORT` (validated `1..65535`, default `5037`).
   - Implements ADB length-prefixed ASCII host commands (`{len:X4}{payload}`) and `OKAY`/`FAIL` status parsing (`FAIL` followed by 4-hex-char length + UTF-8 error message).
   - Ensures host ADB daemon is reachable (optional single auto-start via `IAdbClient.StartServerAsync` if connection refused, then retry connect once).
   - Queries device features via `host-serial:<serial>:features` (cached per serial/session) to negotiate `stat_v2` and `ls_v2`.
   - Switches socket to target device via `host:transport:<serial>`, then enters sync mode via `sync:`.
   - Always enforces exact-byte reads (`ReadExactlyAsync` helper handling arbitrary TCP partial reads / chunk boundaries!) and cleanly sends `QUIT` + disposes socket on completion, error, or cancellation.
2. **`AdbSyncProtocol.cs`** (Pure Binary Wire Codec — Zero Socket Coupling)
   - Little-endian framing via `BinaryPrimitives` (`4`-byte ASCII ID + `uint32` length + payload):
   - **`STAT` (v1) / `STA2` & `LST2` (v2):**
     - Request: `STAT` / `STA2` (follows symlinks) / `LST2` (lstat, does not follow symlinks) + `uint32 pathUtf8Len` + `UTF-8 path`.
     - v1 Response (`STAT`, 16 bytes total): `STAT` (4) + `mode` (`uint32`) + `size` (`uint32`) + `mtime` (`uint32`). `mode == 0 && size == 0 && mtime == 0` means path does not exist.
     - v2 Response (`STA2` / `LST2`, **72 bytes total**: 4-byte ID + 68-byte payload):
       - Offset `0..3`: `error` (`uint32`, POSIX errno; `0` = OK, `2` = ENOENT, `13` = EACCES)
       - Offset `4..11`: `dev` (`uint64`)
       - Offset `12..19`: `ino` (`uint64`)
       - Offset `20..23`: `mode` (`uint32`)
       - Offset `24..27`: `nlink` (`uint32`)
       - Offset `28..31`: `uid` (`uint32`)
       - Offset `32..35`: `gid` (`uint32`)
       - Offset `36..43`: `size` (`uint64`)
       - Offset `44..51`: `atime` (`int64` Unix seconds)
       - Offset `52..59`: `mtime` (`int64` Unix seconds)
       - Offset `60..67`: `ctime` (`int64` Unix seconds)
       *(Verify these exact AOSP `file_sync_protocol.h` `sync_stat_v2` offsets with dedicated binary-fixture unit tests!)*
   - **`LIST` (v1) / `LIS2` (v2):**
     - Request: `LIST` / `LIS2` + `uint32 pathUtf8Len` + `UTF-8 path`.
     - Note on symlinks (like `/sdcard` -> `/storage/self/primary`): if `StatAsync(path, followSymlinks: false)` shows a symlink, resolve or append `/` / stat target cleanly so browsing `/sdcard` enumerates the target directory entries instead of returning empty!
     - Streams `DENT` (v1: `mode:u32, size:u32, mtime:u32, nameLen:u32` + UTF-8 name) or `DNT2` (v2: 68-byte `stat_v2` struct + `nameLen:u32` + UTF-8 name) packets until `DONE` (16 bytes for v1 / 72 bytes for v2) or `FAIL`.
     - Filters out `.` and `..`, enforces a sane max name length (e.g., 4,096 bytes) and max entry cap to protect against malformed/corrupted packets.
   - **`SEND` (Upload):**
     - Request: `SEND` + `uint32 specLen` + `UTF-8 "{remotePath},{mode}"` (e.g., `/storage/emulated/0/Download/file.bin,33188` for `0100644`).
     - Streams `DATA` + `uint32 chunkLen` (`<= 65536` bytes — ADB `SYNC_DATA_MAX = 64 * 1024`) + raw bytes, reporting progress via `IProgress<TransferProgress>` throttled (~50–100 ms) and checking `CancellationToken` between chunks.
     - Sends `DONE` + `uint32 mtimeUnixSeconds`.
     - Reads server status (`OKAY` + 4 zero bytes, or `FAIL` + length + UTF-8 error message).
   - **`RECV` (Download):**
     - Request: `RECV` + `uint32 pathLen` + `UTF-8 remotePath`.
     - Reads packets in loop:
       - `DATA` + `uint32 chunkLen` (`<= 65536`, reject oversized/corrupt length!) + raw bytes -> write directly to `localDestination`, report progress, check `CancellationToken`.
       - `DONE` + 4 zero bytes -> complete cleanly.
       - `FAIL` + `uint32 msgLen` + UTF-8 message -> classify error (`PermissionDenied`, `DeviceNotFound`, `CommandFailed`).
3. **`AdbSyncClient.cs`**
   - Implements `IAdbSyncClient` cleanly, mapping socket/EOF/protocol/errno errors into DroidForge's typed `ErrorCode` (`DeviceNotFound`, `DeviceOffline`, `DeviceUnauthorized`, `PermissionDenied`, `MalformedOutput`, `Cancelled`, `Timeout`, `CommandFailed`).

#### Gate 1 Verification Criteria (MUST PASS BEFORE GATE 2)

- Dedicated unit test suite (`tests/DroidForge.Infrastructure.Tests/AdbSyncProtocolTests.cs`) exercising:
  - `STAT`, `STA2`, `LST2` exact binary parsing (including 64-bit file sizes > 4 GiB, `ENOENT`, `EACCES`, exact `atime`/`mtime`/`ctime` offsets).
  - `LIST` (`DENT`) and `LIS2` (`DNT2`) including empty directory, nested entries, Unicode/CJK/emoji/spaces/quotes filenames, and `.`/`..` filtering.
  - `SEND` and `RECV` multi-chunk (>64 KiB) binary round-trips with SHA-256 verification and progress callbacks.
  - **Adversarial stream fragmentation:** a mock stream returning **1 byte at a time** (proving partial TCP read handling has zero framing bugs!).
  - **Protocol corruption & error handling:** invalid 4-byte magic ID, oversized `DATA`/`DNT2` chunk length, truncated EOF mid-packet, `FAIL` packets (`Permission denied`, `No such file or directory`), and mid-transfer `CancellationToken` abort.
- **Commit 1:** `feat(infrastructure): implement isolated clean-room ADB Sync protocol client (STAT/LST2/LIST/LIS2/SEND/RECV)`

---

### GATE 2 — Storage Discovery, Mount/Scoped-Storage Model & Safe Remote Mutations

**Goal:** Layer accurate Android storage discovery, mount restrictions, safe POSIX-quoted mutations, and `IFileManagerService` cleanly over `IAdbSyncClient` and `OperationEngine`.

#### 2.1 Core & Infrastructure Additions

- **`StorageMountInfo` & `StorageRootEntry`** (`Core/Models/`):
  - Parse `/proc/mounts` (via `IAdbClient` / `SafeProcessRunner`, read-only, cached per device session) into mount flags: `IsReadOnly` (`ro`), `IsNoExec` (`noexec`), `IsNoAtime` (`noatime`), `FilesystemType` (`vfat`/`exfat`/`fuse`/`ext4`/`f2fs`), `SupportsFilesOver4Gb` (`!vfat`), `IsScopedStorageRestricted` (explicit banner for `/storage/emulated/0/Android/data`, `/Android/obb`, `/data/data`).
  - Discover accessible storage roots (`/storage/emulated/0` + any mounted external SD cards under `/storage/<UUID>` via `IAdbSyncClient.ListDirectoryAsync("/storage")` excluding `emulated` and `self`).
- **`PosixShellEscaper.cs`** (`Infrastructure/Adb/`):
  - Single-quote POSIX escaping (`'` -> `'\''`) with hard rejection of NUL, `\r`, `\n`.
- **`IAdbFileMutationClient` / `AdbFileMutationClient.cs`** (`Core` + `Infrastructure/Adb/`):
  - Strictly allowlisted mutations via `SafeProcessRunner` (`ArgumentList`) targeting `-s <serial>`:
    - `CreateDirectoryAsync` -> `shell mkdir -p <quoted>`
    - `RenameAsync` -> `shell mv -n <quotedSrc> <quotedDst>`
    - `DeleteFileAsync` -> `shell rm -f <quoted>`
    - `DeleteDirectoryAsync` -> `shell rm -rf <quoted>` (rejects `RemotePath.IsProtectedSystemRoot`!)
  - Never accepts arbitrary command strings.
- **Safe Host Path Handling (`LocalPathGuard`):**
  - When downloading files/directories to a host folder, sanitize/reject illegal host path characters and verify every resolved target path stays strictly inside the chosen destination root (preventing path traversal if a malicious remote filename contains `../` or drive prefixes).

#### 2.2 Application Service (`src/DroidForge.Application/UseCases/FileManagerService.cs`)

- `IFileManagerService`:
  - Read-only (no confirmation modal): `GetStorageRootsAsync`, `ListDirectoryAsync` (returns entries + `DirectoryCapabilityInfo`: `IsReadOnly`, `AccessStatus`, `RestrictionNotice`, `MountInfo`), `StatAsync`.
  - Mutating (ALL routed through `IOperationEngine` with `DeviceLockMode.Exclusive`):
    - `CreateDirectoryAsync` (`RiskLevel.Low`)
    - `RenameAsync` (`RiskLevel.Low`)
    - `DeleteAsync` (`RiskLevel.High`, `DataLossPossible = true`, explicit `ConfirmationRequest` listing exact item count and paths; blocks protected system roots during `ValidateAsync`!)
- **Commit 2:** `feat(application,infrastructure): add storage mount capability model, safe remote file mutations, and FileManagerService`

---

### GATE 3 — Persistent Per-Device Transfer Queue (`ITransferQueueService`)

**Goal:** Build a multi-device, SQLite-persisted transfer queue that executes every upload and download through `OperationEngine` with progress, cancellation, conflict resolution, atomic downloads, and honest restart recovery.

#### 3.1 Persistence (`Core/Entities/TransferJob.cs`, `Core/Interfaces/ITransferJobRepository.cs`, `Infrastructure/Database/SqliteTransferJobRepository.cs`)

- Maps directly onto the existing v1 `transfer_jobs` SQLite table in `DatabaseMigrator.cs` (add a transactional v2 migration ONLY if additional columns such as `conflict_policy` or `sha256` are needed — keep v1->v2 migration idempotent and tested!).
- Job states: `Queued`, `Running`, `Completed`, `Failed`, `Cancelled`, `Interrupted`.
- `MarkInterruptedAsync` runs on application startup (alongside `OperationEngine.InitializeAsync`) so any job left in `Running` or `Queued` from an unclean exit transitions honestly to `Interrupted` with an actionable message (`"Interrupted when DroidForge closed; retry to transfer cleanly."`) and remains visible and retryable in the queue UI!

#### 3.2 Per-Device Queue Coordinator (`src/DroidForge.Application/Services/TransferQueueService.cs`)

- `ITransferQueueService` (implements `IDisposable`, `IAsyncDisposable`):
  - Maintains an **independent worker loop / channel per `DeviceSerial`** so transfers on Device A and Device B run concurrently while jobs on the same device execute sequentially in FIFO order without `OperationConflict`.
  - Every dequeued transfer runs inside `IOperationEngine.RunAsync(...)` (`OperationCategory.FileTransfer`, `DeviceLockMode.Exclusive`, `RiskLevel.None` or `Low` for transfers, `ConfirmationRequest` when overwrite policy requires confirmation):
    - **Single file & recursive directory upload/download:** recursively expands local or remote directories before/during transfer, creates target directories cleanly, and reports aggregate & per-file `TransferProgress`.
    - **Atomic host downloads:** writes to `<destination>.droidforge.part` inside the destination directory, flushes, and moves to `<destination>` ONLY upon `IAdbSyncClient.ReceiveFileAsync` succeeding; deletes `.droidforge.part` on cancel or failure!
    - **FAT32 / Space Pre-Checks:** warns/fails clearly before uploading >4 GiB onto a `vfat` mount, and checks local host free space before large downloads.
    - **Controls:** `EnqueueUploadAsync`, `EnqueueDownloadAsync`, `CancelJobAsync(Guid jobId)`, `RetryJobAsync(Guid jobId)`, `ClearCompletedAsync()`, `Jobs`, `JobUpdated` event.
  - Wire startup initialization (`InitializeAsync`) into `App.axaml.cs` and clean shutdown cancellation into `OnDesktopExit`.
- **Commit 3:** `feat(application,infrastructure): add SQLite-backed per-device TransferQueueService routed through OperationEngine`

---

### GATE 4 — Avalonia File Manager & Transfer Queue UI

**Goal:** Replace the `FileManager` `PlannedModuleView` placeholder with a responsive, dark-graphite Avalonia File Manager integrated with Operation History and Transfer Queue.

#### 4.1 Module & Shell Wiring

- Update `src/DroidForge.Modules/FileManager/FileManagerModule.cs` -> `Availability = ModuleAvailability.Available`, `RoadmapPhase = "Phase 2 — Available"`.
- Add `FileManagerViewModel` and `FileManagerView.axaml` (registered in `DroidForge.Desktop/DependencyInjection.cs`, `MainWindowViewModel.cs`, and `MainWindow.axaml` / `ViewLocator`).

#### 4.2 Required UI & UX Capabilities (Zero Fake Data)

- **Device & Mode Awareness:**
  - Automatically tracks `IDeviceRegistry.SelectedDevice`. When no device is online or device is in Bootloader/Unauthorized/Offline/Sideload mode, displays a clear, honest state panel explaining why browsing is unavailable.
  - **Normal Mode (default):** Opens to `/storage/emulated/0` with quick bookmarks (`Internal Storage`, `Downloads`, `DCIM`, `Documents`, `Music`, plus any detected external SD card). Hides raw system partitions.
  - **Advanced Mode:** Unlocks `/` root navigation with explicit inline badges (`Read-Only`, `NoExec`, `Scoped Storage Restricted`, `Permission Denied`).
- **Explorer Controls:**
  - Clickable breadcrumb path bar + editable path input (in Advanced Mode) + `Back`, `Forward`, `Up`, `Refresh` (`F5`) buttons.
  - Search/filter box, sortable columns (`Name`, `Type`, `Size`, `Modified`, plus `Permissions` in Advanced Mode), multi-row selection, empty-folder state, loading skeleton/indicator.
  - **Stale-Load Guard:** Discard async listing results if `(requestedSerial, requestedPath)` no longer matches the currently active device/directory.
  - Toolbar & context actions: `Upload Files`, `Upload Folder`, `Download`, `New Folder`, `Rename` (`F2`), `Delete` (`Del`, triggers central `ModalConfirmationService` overlay!).
  - Conflict handling choice (`Skip`, `Overwrite`, `Keep Both`) for uploads/downloads.
- **Transfer Queue Panel:**
  - Collapsible bottom/side Transfer Queue panel displaying active, queued, completed, failed, cancelled, and interrupted jobs with real byte counts, percentage bar, speed, error details, `Cancel`, `Retry`, and `Clear Completed` actions.
  - Update bottom status bar in `MainWindowViewModel` to reflect active transfer count/progress cleanly.
- **Commit 4:** `feat(desktop,modules): implement Avalonia File Manager and Transfer Queue workspace`

---

### GATE 5 — Comprehensive Tests, Full Build Verification & Physical Device Validation

#### 5.1 Automated Test Matrix (All Mandatory)

Add deterministic automated tests across the existing test projects:

1. **`DroidForge.Core.Tests`:** `RemotePath` normalization, traversal rejection, NUL/newline rejection, protected system root blocking.
2. **`DroidForge.Infrastructure.Tests`:**
   - `AdbSyncProtocolTests`: `STAT`/`STA2`/`LST2`/`LIST`/`LIS2`/`SEND`/`RECV`, 1-byte fragmented reads, invalid packets, truncated EOF, `FAIL` errors, Unicode filenames, empty folders, >64 KiB multi-chunk SHA-256 round-trip, mid-transfer cancellation.
   - `AdbFileMutationAndMountTests`: `PosixShellEscaper` adversarial payloads (`; rm -rf /`, `$(id)`, single quotes, backticks, newlines, NUL), `/proc/mounts` parser (`ro`/`noexec`/`vfat`), `SqliteTransferJobRepository` CRUD + `MarkInterruptedAsync` restart persistence.
3. **`DroidForge.Application.Tests`:**
   - `FileManagerServiceTests`: capability model (`ro`, scoped storage, permission denied), protected-root delete rejection, confirmation-gated delete via `OperationEngine`.
   - `TransferQueueServiceTests`: multi-device independent parallel queues (Device A slow upload does NOT block Device B), same-device FIFO serialization, mid-transfer cancellation cleaning up `.droidforge.part`, retry after failure, restart recovery marking interrupted jobs cleanly.
4. **`DroidForge.Integration.Tests`:**
   - End-to-end loopback fake ADB Sync server + real `AdbSyncClient` + real SQLite WAL `transfer_jobs` + `OperationEngine` + `TransferQueueService` verifying binary upload/download SHA-256 match, queue persistence across service recreation (simulated restart), and multi-device concurrent isolation.
5. **`DroidForge.Desktop.Tests`:**
   - Headless Avalonia UI test navigating to `FileManagerView`, verifying empty/online states, folder navigation, stale-load guard, confirmation modal on Delete, and Transfer Queue rendering.

#### 5.2 Build & Regression Gate

- Both **Debug** and **Release** builds of `DroidForge.sln` MUST finish with **`0 Warning(s), 0 Error(s)`**.
- **All 75 pre-existing tests + all new Milestone 2B tests** MUST pass 100% in both Debug and Release.

#### 5.3 Physical Android Device Validation Checklist

When a physical Android device is connected via USB/Wireless ADB, validate against real hardware (operating strictly inside a dedicated temporary test folder such as `/storage/emulated/0/Download/DroidForge_M2B_Test/` and cleaning it up afterward — **never modifying existing user files!**):

1. **Browsing:** Browse `/storage/emulated/0`, nested folders, empty folder, Unicode filename (`测试_🚀_café.txt`), and verify `/data/data` reports `Permission denied` cleanly without crashing.
2. **Upload:** Upload a small text file and a large binary file (e.g., 50–100 MB), verify real-time progress updates, and test mid-upload cancellation.
3. **Download & Integrity:** Download both files back to host and verify **exact SHA-256 hash match** between source and downloaded copy.
4. **Mutations:** Create folder, rename file, confirm-delete test folder cleanly.
5. **Disconnect / Reliability:** Unplug device mid-transfer, verify job transitions cleanly to `Failed`/`Interrupted` with no hung sockets or UI freeze, reconnect device, and verify retry succeeds.
6. **Multi-Device (when 2 devices or device + emulator available):** Run simultaneous transfers to two devices and verify independent progress and locking.

*(If no physical Android device is attached during execution, report this explicitly as pending hardware verification — never represent mocked or loopback tests as physical handset validation!)*

- **Commit 5:** `test(milestone-2b): add ADB Sync protocol, File Manager, transfer queue, and headless UI tests`
- **Commit 6 (if docs updated):** `docs(milestone-2b): record ADB Sync protocol verification and File Manager release notes`

---

## 5. Completion Criteria Summary

| Area | Required Verification |
| --- | --- |
| **Protocol (Gate 1)** | `STAT`, `LST2`, `LIST`, `LIS2`, `SEND`, `RECV` unit tests covering framing, 1-byte partial reads, invalid packets, and `FAIL` errors |
| **Browsing** | Root, `/storage/emulated/0`, symlinked `/sdcard`, nested folders, empty folders, Unicode filenames, mount/scoped-storage badges |
| **Upload** | Small and large (>64 KiB / multi-MB) files, real-time progress, mid-transfer cancellation |
| **Download** | Atomic temp-file write, binary integrity with exact SHA-256 verification, safe local path guard |
| **Reliability** | Disconnect/reconnect handling, interrupted transfer recovery, zero leaked sockets/processes |
| **Concurrency** | Multiple devices with independent queues and per-device `DeviceLockManager` isolation |
| **Security** | `RemotePath` validation, protected-root blocking, zero shell interpolation, POSIX quoting for allowlisted mutations only, confirmation-gated deletes |
| **Persistence** | `transfer_jobs` survives application restart with honest `Interrupted` recovery state |
| **UI** | Avalonia File Manager & Transfer Queue wired cleanly; zero fake data; accurate progress, stale-load guard, and failure states |
| **Regression** | `0 Warning(s), 0 Error(s)` in Debug & Release; all 75 existing tests + all new Milestone 2B tests passing |
