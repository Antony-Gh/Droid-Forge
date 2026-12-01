# DroidForge File Manager & Persistent Transfer Queue

**Status:** Host-side implementation and automated verification complete (Milestone 2B Gates 1–4).  
**Release Qualification Blocker:** **Gate 3.3 — Physical Android 13 (Samsung handset) validation is REQUIRED and remains PENDING** before the File Manager can be declared production-ready. Host-side automated tests do not substitute for real hardware storage, mount, scoped-storage, and USB-disconnect verification.

---

## 1. Layered Architecture

```text
Avalonia Views (FileManagerView, TransferQueueView)
       │
       ▼
ViewModels (FileManagerViewModel, TransferQueueViewModel, FileManagerItems)
       │  (uses IHostFilePicker for Avalonia IStorageProvider)
       ▼
Application Services (IFileManagerService, ITransferQueueService, IDeviceRegistry, IOperationEngine)
       │  (enforces AndroidStoragePolicy, DeviceLockManager, ModalConfirmationService)
       ▼
Infrastructure (AdbSyncClient, AdbSyncProtocol, AdbFileMutationClient, SqliteTransferJobRepository, DatabaseMigrator v2)
```

- **Strict UI separation:** Views and ViewModels contain zero `Process.Start`, ADB/Fastboot invocations, raw shell strings, sockets, SQLite queries, or direct host filesystem writes.
- **Single transfer pipeline:** All uploads and downloads route through `ITransferQueueService` → `IOperationEngine` (`OperationCategory.FileTransfer`, `DeviceLockMode.Exclusive`) → `IAdbSyncClient`.
- **Single security policy:** Both `FileManagerService` and `TransferQueueService` share `AndroidStoragePolicy`, `RemotePath`, and `LocalDestinationGuard`.

---

## 2. User-Facing Capabilities

### Storage Browser
- **Device & connection gating:** Displays the active target device, transport engine, and status. Automatically disables remote actions and displays a clear status banner when no device is selected, the device goes offline/unauthorized, or the device is in Fastboot/Recovery mode.
- **Storage roots:** Discovers Internal Shared Storage (`/storage/emulated/0`), removable volumes under `/storage/<VOLUME-ID>`, and (in **Advanced Mode** only) read-only/restricted system roots (`/`, `/data/data`) with mount metadata and free/total space where available.
- **Directory navigation:** Clickable ancestor breadcrumbs, `↑ Up` parent navigation, `Refresh`, double-click or `Enter` to open directories, `Backspace`/`Alt+Up` for parent, `F5` for refresh, and `F2` for non-destructive inline rename.
- **Access-state indicators:** Distinct badges and notices for `Accessible`, `Read-Only`, `Restricted` (Android scoped storage / SELinux `EACCES`), and `Unverified`.
- **Honest metadata:** Directories display `—` for size (never fabricated `0 B`), null modification timestamps display `"Unavailable"`, and long filenames trim cleanly with full-path tooltips.

### Safe File & Folder Operations
- **Upload File (`Upload File...`):** Uses native OS file picker (`IHostFilePicker`), revalidates selected device and directory after picker closes, and enqueues into `ITransferQueueService` with the chosen conflict policy.
- **Download File (`Download...`):** Available for regular files; uses native OS folder picker, revalidates target, and enqueues an atomic host download via `ITransferQueueService`.
- **Create Folder (`New Folder`):** Non-modal inline prompt (`Enter` applies, `Esc` cancels) routed through `IFileManagerService.CreateDirectoryAsync` + `OperationEngine` with post-create `Stat` verification.
- **Rename (`Rename` / `F2`):** Non-modal inline prompt routed through `IFileManagerService.RenameAsync` + `OperationEngine`, verifying both destination presence and source disappearance.
- **Delete (`Delete File...` / `Delete Folder...`):** Visually separated (`danger` style), never bound to a hair-trigger keyboard shortcut, and strictly confirmation-gated through `OperationEngine` + `ModalConfirmationService` with exact remote target path and an explicit recursive directory deletion warning. Symlinks are checked via `LST2` (`followSymlinks: false`) and unlinked without recursing into targets.

### Persistent Per-Device Transfer Queue
- **Durable SQLite state (schema v2):** Survives application restarts in `transfer_jobs`. On startup, jobs left `Running` from a prior crash are transitioned to `Interrupted` (never silently resumed or marked `Completed`), orphaned `.droidforge.part` files owned by interrupted downloads are safely removed, and `Queued` jobs are preserved for explicit `Start Queued` dispatch.
- **Per-device FIFO & multi-device concurrency:** Each device serial owns a single `Lazy<DeviceQueueWorker>` channel worker (`ExecutionAndPublication`), isolating failures on Device A from Device B.
- **Six distinct visual states:** `Queued`, `Running`, `Completed`, `Failed`, `Cancelled`, `Interrupted` — never conflated.
- **Honest progress & speed:** While `Running`, progress is capped at `≤ 99%` (`Verifying (99%)` once all bytes arrive) so `100%` is never displayed prior to verified `Completed`. Speed is calculated only from observed progress deltas (`≥ 250 ms`).
- **Explicit integrity distinctions:**
  - `Size Verified` — remote/local byte counts matched.
  - `SHA-256 Calculated (Local)` — local SHA-256 computed after flush/promotion without an independent remote digest.
  - `SHA-256 Verified` — local SHA-256 matched an independently supplied expected digest.
  - `Verification Failed` — size or expected-digest check failed; `.droidforge.part` deleted without promoting.
- **Conflict policies (never silently overwrite):** `Skip`, `Rename` (`name (1).ext`), and `OverwriteWithConfirmation` (snapshots destination identity before showing a real `ModalConfirmationService` prompt, and aborts without overwriting if the destination changed or disappeared after confirmation).
- **Queue controls:** `Cancel` (`Queued`/`Running`), explicit `Retry` (`Failed`/`Cancelled`/`Interrupted` — clears stale bytes/hash/size), `Start Queued`, `Clear Finished`, and `Selected device only` filter. UI display is bounded to `200` most relevant jobs (`MaxDisplayedJobs = 200`).

---

## 3. Explicitly Unsupported Behaviors & Known Limitations

1. **No physical Android hardware qualification yet (Gate 3.3 BLOCKER):** Real Samsung Android 13 validation (real `/proc/mounts`, scoped storage `/Android/data` & `/Android/obb`, physical USB unplug mid-transfer, large/Unicode/empty file round-trips) has not yet been run because no physical handset was connected during Gates 3–4.
2. **No pause/resume:** ADB Sync does not support byte-range resumable transfers; only `Cancel` and explicit fresh `Retry` are exposed.
3. **Single-item selection & single-file transfers:** Multi-select batch actions and recursive folder upload/download are intentionally excluded from Milestone 2B to keep confirmation dialogs and conflict handling unambiguous.
4. **No embedded local filesystem tree pane:** Host file and destination folder selection uses native OS pickers via `IHostFilePicker` (`Avalonia.Platform.Storage.IStorageProvider`).
5. **No root/SELinux/scoped-storage bypass:** Private app sandboxes (`/data/data`, `/data/user`), restricted scoped-storage directories, and read-only system hierarchies (`/system`, `/vendor`, `/product`, `/system_ext`, `/apex`) remain strictly enforced.
6. **ADB Sync upload remote non-atomicity:** ADB Sync `SEND` streams directly to the remote path; if an upload fails or is cancelled before device `OKAY`, partial bytes may remain on the device. DroidForge never marks such uploads `Completed` and explicitly displays `PartialFileState` in both the browser and transfer queue UI.
7. **Windows exclusive file locks during confirmed overwrite:** On Windows, `File.Move(..., overwrite: true)` fails if another process holds the target file open without `FileShare.Delete`; DroidForge preserves the target, deletes `.droidforge.part`, and marks the transfer `Failed`.
