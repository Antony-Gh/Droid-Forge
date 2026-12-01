# Milestone 2B — Gate 3.1 Transfer Queue Audit Report

**Scope:** Targeted pre-UI audit of the six Gate 3.1 reliability, concurrency, integrity, recovery, and security-boundary checks, plus two follow-up race conditions (shutdown-timeout late-worker finalization boundary and confirmed-overwrite destination identity verification). No broad refactoring and zero Gate 4 UI code were added.  
**Build & Automated Test Evidence:** `150 / 150` tests passing in **Debug** and **Release**, `0 Warning(s), 0 Error(s)`.  
**Physical Hardware Status:** **Pending (Gate 3.2)** — `adb devices -l` on ADB `37.0.0-14910828` returned `0` attached devices during Gate 3.1; physical Android handset validation on the Samsung Android 13 device remains the required next gate before Gate 4 UI.

---

## Audit Findings & Resolutions (6 Areas)

### 1. Worker Lifecycle (`TransferQueueService`)

| Check | Audit Finding | Resolution / Evidence |
| :--- | :--- | :--- |
| **Can two simultaneous enqueue requests create duplicate workers for one device?** | **Real defect found.** `ConcurrentDictionary.GetOrAdd(serial, s => StartDeviceWorker(s))` does not serialize its factory delegate, allowing two simultaneous first-time enqueues for the same serial to spawn an orphan `Task.Run` worker loop. | Fixed by storing `Lazy<DeviceQueueWorker>` with `LazyThreadSafetyMode.ExecutionAndPublication` in `_deviceWorkers`. Verified by `WorkerLifecycle_SimultaneousEnqueuesStartSingleWorkerAndShutdownStopsIntakeAndPersistsInterrupted` (12 simultaneous enqueues → `WorkersStartedCount == 1`). |
| **Can a worker exit while a new job is being enqueued?** | **Safe.** `RunDeviceWorkerLoopAsync` runs `await foreach (reader.ReadAllAsync(_shutdownCts.Token))` and catches per-job exceptions inside the loop; workers never exit on idle or job failure, only on shutdown. | Verified across sequential and failure-isolated multi-device runs. |
| **Does application shutdown stop accepting jobs before disposing workers?** | **Real defect found.** `EnqueueDownloadAsync`, `EnqueueUploadAsync`, `RetryJobAsync`, and `StartQueuedJobs` did not reject intake after `_disposed` flipped to `1`. | Fixed: `DisposeAsync` sets `_disposed = 1` first, completes worker channels, and cancels `_shutdownCts`; all intake methods immediately return `ErrorCode.Cancelled` once shutting down. Verified in integration test. |
| **Are active jobs persisted as `Interrupted` if shutdown cannot finish cleanly?** | **Real defect found.** If a worker timed out past the shutdown drain window, `DisposeAsync` disposed `_persistGate` immediately without marking still-running rows `Interrupted` in SQLite. | Fixed: `DisposeAsync` explicitly runs `repository.MarkRunningAsInterruptedAsync(...)` after awaiting worker drain/timeout, and only disposes `_persistGate` when all workers drained cleanly. Verified via forced drain-timeout integration test (`150 ms` drain timeout → persisted state is immediately `Interrupted`). |

### 2. SQLite Concurrency (`SqliteTransferJobRepository`, `SqliteConnectionFactory`)

| Check | Audit Finding | Resolution / Evidence |
| :--- | :--- | :--- |
| **Are state transitions conditional on the previous state?** | **Real defect found.** `SaveAsync` performed an unconditional `ON CONFLICT(id) DO UPDATE`, allowing a late worker update to overwrite a terminal row (`Completed`/`Failed`/`Cancelled`/`Interrupted`). | Fixed: `SaveAsync` now guards updates with `WHERE transfer_jobs.state NOT IN ('Completed', 'Failed', 'Cancelled', 'Interrupted')` and returns `bool`; retries use dedicated `TryRequeueForRetryAsync` guarded by `WHERE id = @Id AND state IN ('Failed', 'Cancelled', 'Interrupted')`. |
| **Can a late worker update overwrite a terminal state?** | **Blocked at both memory and SQLite layers.** | `TransferQueueService.SaveAndPublishAsync` rejects non-retry updates to terminal in-memory jobs AND SQLite enforces the `WHERE` guard. Verified by `SqliteTransferJobRepository_ConditionalGuardsPreventLateOverwriteOfTerminalState`. |
| **Are transactions and busy-timeout handling sufficient under concurrent device queues?** | **Verified strong.** `DatabaseMigrator` sets `PRAGMA journal_mode = WAL`; `SqliteConnectionFactory` sets `PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;` and `DefaultTimeout = 5` on every opened connection; all repository mutations run in explicit transactions with rollback. | Verified by `SqliteTransferJobRepository_HandlesConcurrentDeviceQueueWritesUnderWalAndBusyTimeout` (6 concurrent device writers × 15 jobs × 3 transitions = 270 transactional writes, zero `SQLITE_BUSY` errors). |

### 3. Atomic File Finalization (`TransferQueueService`, `LocalDestinationGuard`)

| Check | Audit Finding | Resolution / Evidence |
| :--- | :--- | :--- |
| **Is the temporary file always on the same volume as the destination?** | **Yes.** `LocalDestinationGuard.BuildAtomicPartPath` places `<dest>.<8hex>.droidforge.part` in the exact same directory (`destDir`) as `effectiveDest`, and `TryEnsureNoReparsePointEscape` rejects symlinks/NTFS junctions/mount-point reparse points along the path. | Guaranteed same-directory / same-volume rename. |
| **What happens if the destination appears between conflict checking and final rename?** | **Real defect found.** `File.Move(partPath, effectiveDest, overwrite: job.ConflictPolicy == TransferConflictPolicy.OverwriteWithConfirmation)` passed `overwrite: true` even when the destination did **not** exist during conflict checking (so `overwriteConfirmation` was `null` and the user was never prompted). | Fixed: `overwrite` is now `overwriteConfirmed` (`overwriteConfirmation is not null`) ONLY. When a file appears mid-transfer without confirmation, `File.Move(..., overwrite: false)` aborts cleanly, deletes `.droidforge.part`, preserves the external file byte-for-byte, and fails with an explicit message. Verified by `AtomicFinalization_DestinationAppearingMidDownloadWithoutConfirmationAbortsWithoutOverwrite`. |
| **Is overwrite behavior safe against a race with another process?** | **Verified with OS limitation documented.** `File.Move(src, dst, overwrite: true)` uses same-volume `MoveFileExW(..., MOVEFILE_REPLACE_EXISTING)` on Windows and `rename(2)` on POSIX. | **Remaining OS limitation:** On Windows, if another process holds `effectiveDest` open without `FileShare.Delete`, `MoveFileExW` fails with `IOException`/`UnauthorizedAccessException`; DroidForge handles this safely by leaving `effectiveDest` untouched, deleting `.droidforge.part`, and marking the job `Failed`. |

### 4. Upload Integrity (`AdbSyncProtocol`, `TransferQueueService`)

| Check | Audit Finding | Resolution / Evidence |
| :--- | :--- | :--- |
| **Is an upload marked complete only after the remote `DONE` response (`OKAY`)?** | **Yes.** `AdbSyncProtocol.SendFileAsync` streams `DATA` chunks (`<= 64 KiB`), writes `DONE` + mtime, flushes, and strictly requires `OKAY` + 4 trailing bytes (`FAIL` or any other packet ID throws). | Verified by wire-level test in `AdbSyncProtocolTests`. |
| **What happens if the device disconnects after receiving all data but before confirmation?** | **Verified safe.** EOF before `OKAY` fails with `MalformedOutput` / `DeviceOffline`, never `Completed`, and records explicit `PartialFileState` warning that the remote destination should be treated as incomplete. | Verified at BOTH wire level (`AdbSyncProtocolTests.SendAndReceive_MultiChunkBinaryTransfer_PreservesExactSha256OverFragmentedStream`) and queue level (`UploadIntegrity_DisconnectAfterAllDataBeforeOkay_FailsCleanlyAndNeverMarksCompleted`). |
| **Is the remote destination checked after upload?** | **Strengthened.** Post-upload `syncClient.StatAsync` previously verified `Exists` and `Size == totalBytes`. | Added strict checks for `bytesSent == totalBytes` (catching host file mutation mid-upload) and `verifyStat.Value.IsRegularFile`, failing with `TransferIntegrityStatus.VerificationFailed` on mismatch. |

### 5. Queue Recovery (`TransferQueueService`, `LocalDestinationGuard`, `SqliteTransferJobRepository`)

| Check | Audit Finding | Resolution / Evidence |
| :--- | :--- | :--- |
| **Are partial files from interrupted downloads identified and cleaned safely?** | **Real defect found.** `InitializeAsync` marked `Running` rows `Interrupted` in SQLite, but did **not** delete orphaned `.droidforge.part` files on disk — and because `BuildAtomicPartPath` previously derived its suffix deterministically from `job.Id`, retrying an interrupted download collided with `FileMode.CreateNew`! | Fixed: (1) `InitializeAsync` queries `Running` jobs before transitioning them to `Interrupted` and invokes `LocalDestinationGuard.TryCleanupOrphanPartFiles` to delete ONLY matching regular non-reparse `<dest>.<8hex>.droidforge.part` files owned by those interrupted downloads, persisting the exact cleanup summary; (2) each download attempt uses a fresh `Guid.NewGuid()` attempt suffix so retries never collide even if a prior file was locked. Verified by `CrashRecovery_CleansOrphanPartFilesForInterruptedDownloadsAndRetriesWithoutStaleState`. |
| **Can interrupted jobs be retried without reusing stale progress or hashes?** | **Strengthened.** `RetryJobAsync` cleared `TransferredBytes`, `LocalSha256`, `IntegrityStatus`, `OperationId`, `ErrorMessage`, and `CompletedAt`, but retained `TotalBytes` on downloads. | Now also clears `TotalBytes = null` on download retries and transitions atomically via `TryRequeueForRetryAsync`. Verified in integration test. |
| **Are retries explicit rather than automatic and potentially destructive?** | **Yes.** `InitializeAsync` never auto-retries `Interrupted` jobs and never auto-starts `Queued` jobs; retries require explicit `RetryJobAsync(jobId)`. | Verified in `RestartRecovery_MarksRunningAsInterruptedPreservesQueuedAndSupportsRetryAndUpload` and `CrashRecovery_CleansOrphanPartFilesForInterruptedDownloadsAndRetriesWithoutStaleState`. |

### 6. Gate 2 Integration (`AndroidStoragePolicy`, `FileManagerService`, `TransferQueueService`)

| Check | Audit Finding | Resolution / Evidence |
| :--- | :--- | :--- |
| **Does the transfer service use the same protected-root and mount-capability rules as `FileManagerService`?** | **Real divergence found.** `TransferQueueService` duplicated `FindMountForPath` and only checked `IsProtectedSystemRoot` plus `GetMountsAsync`, omitting `IsSystemReadOnlyHierarchy` and `IsAppSandboxRestricted` enforced by `FileManagerService`. | Extracted shared `AndroidStoragePolicy` (`DroidForge.Core.ValueObjects`) consumed by both `FileManagerService` and `TransferQueueService`, unifying `FindMountForPath`, `IsSystemReadOnlyHierarchy`, `IsAppSandboxRestricted`, `IsScopedStoragePath`, `IsKnownSharedStoragePath`, and `Fat32MaxFileBytes`. |
| **Are remote paths validated again at the transfer boundary?** | **Strengthened.** Execution paths previously used `DeviceSerial.Create` / `RemotePath.Create` (throwing on corrupt persisted data) and did not re-check `AndroidStoragePolicy` or destination containment for jobs loaded from SQLite after restart. | `ExecuteDownloadJobAsync` and `ExecuteUploadJobAsync` now re-validate `DeviceSerial.TryCreate`, `RemotePath.TryCreate`, `LocalDestinationGuard`, and `AndroidStoragePolicy` at the execution boundary, failing cleanly without touching transport/files. Verified by `Gate2Integration_BlocksAppSandboxAndRevalidatesPersistedPathsAtExecutionBoundary`. |

---

## Additional Follow-Up Edge Cases Closed

### 7. Shutdown Timeout vs. Late Worker Completion (`TransferQueueService`)

- **Risk:** Even though SQLite conditional transitions protect persisted `Interrupted` rows from late updates, an uncoordinated worker returning after the shutdown drain timeout could still invoke `File.Move(...)` or start a remote upload after the application declared the job `Interrupted`.
- **Fix:** Added a mutual-exclusion synchronization boundary (`_finalizationLock` + `_shutdownInterruptedSealed`):
  - `DisposeAsync` acquires `_finalizationLock`, sets `_shutdownInterruptedSealed = true`, seals any remaining `Running` jobs in memory as `Interrupted`, and persists `MarkRunningAsInterruptedAsync` only if any were sealed.
  - Download `File.Move(...)` (and in-memory `Completed` marking) executes inside `_finalizationLock`, refusing promotion and deleting `.droidforge.part` if `_shutdownInterruptedSealed` or cancellation is set.
  - Upload execution checks `_finalizationLock` before invoking `SendFileAsync` and before marking `Completed`.
- **Evidence:** `ShutdownTimeout_LateWorkerCannotPromoteDownloadedFileAfterJobDeclaredInterrupted` proves that a worker finishing after a `120 ms` shutdown drain timeout cannot create the final file, deletes `.droidforge.part`, and leaves SQLite `Interrupted`.

### 8. Overwrite Confirmation & Destination Identity (`TransferQueueService`)

- **Risk:** If a user confirmed overwriting file A, and file A disappeared or was replaced by file B at the same path before finalization, a blind `overwrite: true` would destroy file B without confirmation.
- **Fix:**
  - **Host downloads:** Snapshots `HostFileIdentity(Length, LastWriteTimeUtc, FingerprintSha256)` (full SHA-256 for files ≤ 128 MiB; head+tail 64 KiB + length hash for > 128 MiB) prior to showing the confirmation prompt, and re-verifies exact identity match inside `_finalizationLock` immediately before `File.Move(..., overwrite: true)`. On mismatch or disappearance, promotion aborts, `.droidforge.part` is deleted, and the new file is preserved untouched.
  - **Remote uploads:** Snapshots `RemoteFileIdentity(Size, ModifiedAt, Inode)` prior to confirmation and re-runs `StatAsync(..., followSymlinks: false)` right before `SendFileAsync`. On mismatch or disappearance, the upload aborts cleanly before sending any bytes.
- **Evidence:** `ConfirmedOverwrite_AbortsWithoutOverwritingWhenHostOrRemoteDestinationChangesAfterConfirmation` verifies both host-download and remote-upload replacement races preserve the newly appeared file untouched.

---

## Remaining Limitations & Next Gate

1. **Physical Android device validation (next required gate):** Real-device testing on the Samsung Android 13 handset (real `/proc/mounts`, scoped storage `/Android/data` & `/Android/obb`, removable SD card / FAT32 if present, mid-transfer USB disconnect, and live v1→v2 upgrade of any real local SQLite DB) has not yet been executed because no handset was attached during Gate 3 / Gate 3.1.
2. **Windows exclusive file lock during overwrite:** On Windows, `File.Move(..., overwrite: true)` cannot replace a file currently held open exclusively by another application without `FileShare.Delete`; DroidForge handles this safely by preserving the target, deleting `.droidforge.part`, and failing the job cleanly.
3. **Upload partial-file atomicity on Android:** ADB Sync `SEND` streams directly to the remote path without server-side temp-file rename; if an upload fails or is cancelled mid-stream before `OKAY`, the remote destination may hold partial bytes until overwritten or deleted, and DroidForge explicitly surfaces this in `PartialFileState`.
4. **Gate 4 (Avalonia File Manager UI):** Remains blocked until physical-device validation is complete and approved.
