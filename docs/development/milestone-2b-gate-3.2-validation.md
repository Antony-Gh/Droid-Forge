# DroidForge — Milestone 2B Gate 3.2: Real-World Validation Report

**Date:** 2026-12-01  
**Repository:** `E:\Projects\DroidForge`  
**Branch:** `master`  
**Starting Commit:** `c7347f594538a04bf9cfffbc44320144f306671d` (`c7347f5`)  
**Focused Fix Commit:** `6373092`  
**Scope:** Real legacy SQLite database migration validation, transfer-queue reliability/concurrency audit, and physical Android device validation check. Zero Gate 4 UI code or unrelated features were introduced.

---

## Validation Status Summary

| Validation Area | Status | Notes |
| :--- | :---: | :--- |
| **Part A — Baseline Build & Tests** | **PASS** | `150 / 150` passing in Debug & Release, `0 Warning(s), 0 Error(s)` on `c7347f5`. |
| **Part B — Isolated Legacy DB Migration (v1 → v2)** | **PASS** | Genuine v1 DB (`126,976` B) upgraded cleanly to v2 on an isolated copy, idempotent on re-run, `PRAGMA integrity_check = ok`, original DB verified byte-for-byte unchanged. |
| **Part B — Migration Failure & Rollback Scenarios** | **PASS** | Initial validation caught two real `DatabaseMigrator` gaps (future schema `v99` and missing v1 columns); fixed in `6373092` and re-verified all 4 failure/rollback cases rejected cleanly. |
| **Part C — Transfer Queue Reliability & Lock Audit** | **PASS** | No deadlocks or lock-order inversions; eliminated cross-device contention by switching `_finalizationLock` to `ReaderWriterLockSlim` (`_finalizationGate`) and moving heavy SHA-256 pre-checks outside locks (`6373092`). |
| **Part D — Physical Android Device Validation** | **BLOCKED** | `adb devices -l` returned `0` attached devices (`NOT RUN`). No emulator or mocked results substituted. |
| **Part E — Final Debug & Release Verification** | **PASS** | `151 / 151` passing in Debug & Release, `0 Warning(s), 0 Error(s)`, clean diff, zero UI files touched. |

---

## 1. Starting Commit & Environment

- **Branch / Commit:** `master` @ `c7347f594538a04bf9cfffbc44320144f306671d` (working tree clean before validation).
- **OS:** Windows 10.0.26100 (Windows 11)
- **SDK:** Repo-local `.NET 10.0.404` (`.\.dotnet\dotnet.exe`)
- **SQLite Engine:** `3.53.3` (via `Microsoft.Data.Sqlite`)
- **ADB Tooling:** Android Debug Bridge `1.0.41` / Version `37.0.0-14910828` (`C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools\adb.exe`)

### Exact v1 vs. v2 `transfer_jobs` Schema Definitions (`DatabaseMigrator.cs`)

- **v1 (`001_InitialFoundation`, 11 columns):** `id`, `device_serial`, `direction`, `source_path`, `destination_path`, `total_bytes`, `transferred_bytes`, `state`, `error_message`, `created_at`, `completed_at`; index `idx_transfer_jobs_state (state)`.
- **v2 (`002_TransferQueueIntegrityAndPolicies`, +7 columns = 18 total):** adds `conflict_policy TEXT NOT NULL DEFAULT 'Skip'`, `integrity_status TEXT NOT NULL DEFAULT 'None'`, `local_sha256 TEXT NULL`, `expected_sha256 TEXT NULL`, `operation_id TEXT NULL`, `partial_file_state TEXT NULL`, `updated_at TEXT NULL`; adds index `idx_transfer_jobs_device_state (device_serial, state)`.
- **Schema version tracking:** Managed via `schema_migrations` table (`LatestVersion = 2`); SQLite `PRAGMA user_version` remains `0` by design.

---

## 2. Baseline Build & Test Results (Part A)

**Command executed (exit code `0`):**

```powershell
.\.dotnet\dotnet.exe build DroidForge.sln -c Debug --no-restore --disable-build-servers -m:1 -nologo
.\.dotnet\dotnet.exe test DroidForge.sln -c Debug --no-build -m:1 --verbosity minimal
.\.dotnet\dotnet.exe build DroidForge.sln -c Release --no-restore --disable-build-servers -m:1 -nologo
.\.dotnet\dotnet.exe test DroidForge.sln -c Release --no-build -m:1 --verbosity minimal
```

| Configuration | Build Warnings / Errors | Passed / Total | Breakdown (`Core / Platform / App / Infra / Integration / Desktop`) |
| :--- | :---: | :---: | :--- |
| **Debug** | `0 / 0` | `150 / 150` (`0` failed, `0` skipped) | `81 / 2 / 15 / 32 / 19 / 1` |
| **Release** | `0 / 0` | `150 / 150` (`0` failed, `0` skipped) | `81 / 2 / 15 / 32 / 19 / 1` |

---

## 3. Legacy Database Provenance & Copy-Integrity Evidence (Part B)

No personal row values, serial numbers, file paths, or tokens were read into logs or reports. Only structural metadata, hashes, and row counts were collected.

| Field | Measured Value |
| :--- | :--- |
| **Source path** | `C:\Users\anthonygaius\AppData\Local\DroidLab\droidlab.db` |
| **Source regular file / reparse** | Regular file (`Exists = True`, `IsReparsePoint = False`) |
| **Companion WAL / SHM files** | `-wal = False`, `-shm = False` (quiescent, no active external writer) |
| **Original size** | `126,976` bytes |
| **Original LastWriteTimeUtc** | `2026-12-01T01:25:34.4128169Z` |
| **Original SHA-256** | `7540250663D134A7C64B016FEC1D5A43D798973CA91BBA83240EE5189A1AD35C` |
| **Isolated copy path** | `E:\Projects\DroidForge\.tmp\gate32-legacy-validation\droidlab-isolated-copy.db` (disposed after validation) |
| **Copy size & SHA-256** | `126,976` bytes; `7540250663D134A7C64B016FEC1D5A43D798973CA91BBA83240EE5189A1AD35C` (`HASH_MATCH = True`) |
| **Post-validation source check** | Size `126,976`, LastWriteTimeUtc `2026-12-01T01:25:34.4128169Z`, SHA-256 `7540250663D134A7C64B016FEC1D5A43D798973CA91BBA83240EE5189A1AD35C`, `-wal = False`, `-shm = False` → **`UNCHANGED = True`** |

---

## 4. Actual Schema Version Discovered

Read-only inspection (`SqliteOpenMode.ReadOnly`) of the isolated copy confirmed it is a **genuine v1 schema database**:

- **SQLite version:** `3.53.3`
- **`PRAGMA user_version`:** `0`
- **`PRAGMA journal_mode`:** `wal`
- **`PRAGMA integrity_check`:** `ok`
- **`schema_migrations`:** `v1 | 001_InitialFoundation | 2026-12-01T01:16:21.0207850+00:00`
- **`transfer_jobs` pre-migration structure:** Exact 11 v1 columns (`id` through `completed_at`) and 2 indexes (`idx_transfer_jobs_state`, `sqlite_autoindex_transfer_jobs_1`).

---

## 5. Migration Verification Results (Part B)

Executed using the actual production `DatabaseMigrator` and `SqliteTransferJobRepository` against disposable working copies cloned from `droidlab-isolated-copy.db`:

| Table | Pre-Migration Row Count | Post-Migration Row Count | Post-Idempotent Re-Run Row Count |
| :--- | :---: | :---: | :---: |
| `application_settings` | `0` | `0` | `0` |
| `backup_files` | `0` | `0` | `0` |
| `backups` | `0` | `0` | `0` |
| `device_sessions` | `0` | `0` | `0` |
| `devices` | `1` | `1` | `1` |
| `diagnostic_reports` | `0` | `0` | `0` |
| `firmware_history` | `0` | `0` | `0` |
| `firmware_packages` | `0` | `0` | `0` |
| `operation_logs` | `22` | `22` | `22` |
| `operations` | `7` | `7` | `7` |
| `schema_migrations` | `1` | `2` | `2` |
| `transfer_jobs` | `0` | `0` | `0` |

- **Post-migration `schema_migrations`:** `v1 (001_InitialFoundation)` and `v2 (002_TransferQueueIntegrityAndPolicies)`.
- **Post-migration `PRAGMA integrity_check`:** `ok`.
- **Post-migration columns & indexes on `transfer_jobs`:** All 18 columns present with exact defaults (`conflict_policy = 'Skip'`, `integrity_status = 'None'`, nullable metadata columns `NULL`); all 3 indexes present (`idx_transfer_jobs_device_state`, `idx_transfer_jobs_state`, `sqlite_autoindex_transfer_jobs_1`).
- **Idempotency (`PASS`):** Running `DatabaseMigrator.MigrateAsync()` a second time preserved version `2`, zero duplicate `schema_migrations` rows, zero altered counts, and `PRAGMA integrity_check = ok`.
- **Legacy v1 row preservation with NULL/edge optional fields (`PASS`):** Because the real legacy DB had `0` rows in `transfer_jobs`, a second disposable copy of the real legacy DB was seeded with 3 synthetic v1 rows (`Queued` with `total_bytes = NULL, error_message = NULL, completed_at = NULL`; `Completed` `Upload` with timestamp; `Running` with `error_message`) prior to running production `MigrateAsync()`. All 3 rows survived with exact IDs, device identifiers, directions, timestamps, states, and v2 defaults (`ConflictPolicy = Skip`, `IntegrityStatus = None`) when read through `SqliteTransferJobRepository`.

---

## 6. Failure & Rollback Test Results (Part B)

| Scenario | Pre-Fix Result (`c7347f5`) | Post-Fix Result (`6373092`) | Status |
| :--- | :--- | :--- | :---: |
| **Corrupted SQLite header/bytes** | Rejected (`SqliteException`: Error 26 `'file is not a database'`). | Rejected (`SqliteException`: Error 26 `'file is not a database'`). | **PASS** |
| **Unexpected future schema version (`v99`)** | **DEFECT OBSERVED (`UNEXPECTED_SUCCESS`)** — `MigrateAsync` silently returned success on `v99`. | Rejected (`InvalidOperationException`: `Database schema version 99 is newer than supported version 2...`). | **PASS** |
| **Missing required v1 columns (`source_path`, etc.)** | **DEFECT OBSERVED (`UNEXPECTED_SUCCESS`)** — `MigrateAsync` marked truncated `transfer_jobs` as `v2`. | Rejected (`InvalidOperationException`: `SQLite table 'transfer_jobs' is missing required column(s): source_path, total_bytes, error_message, completed_at.`), schema stayed at `v1`. | **PASS** |
| **Mid-migration failure transactional rollback** (pre-added `updated_at` so 7th `ALTER TABLE` fails after 6 succeed) | Rejected (`SqliteException`: duplicate column `updated_at`); rolled back cleanly (`version = 1`, `hasPartialV2Cols = False`). | Rejected (`SqliteException`: duplicate column `updated_at`); rolled back cleanly (`version = 1`, `hasPartialV2Cols = False`). | **PASS** |

---

## 7. Transfer Queue Reliability Audit Findings (Part C)

Reviewed [TransferQueueService.cs](file:///e:/Projects/DroidForge/src/DroidForge.Application/Services/TransferQueueService.cs), [SqliteTransferJobRepository.cs](file:///e:/Projects/DroidForge/src/DroidForge.Infrastructure/Database/SqliteTransferJobRepository.cs), [AdbSyncProtocol.cs](file:///e:/Projects/DroidForge/src/DroidForge.Infrastructure/Adb/Sync/AdbSyncProtocol.cs), and [LocalDestinationGuard.cs](file:///e:/Projects/DroidForge/src/DroidForge.Core/ValueObjects/LocalDestinationGuard.cs):

1. **Lock ordering & deadlock analysis (`PASS`):**
   - Lock acquisition hierarchy is strictly one-way: `_finalizationGate` → `_stateLock`.
   - `_stateLock` never acquires `_finalizationGate` or `_persistGate`; `_persistGate` never acquires `_finalizationGate` or `_stateLock`.
   - No lock-order inversions or circular waits exist.
   - `SignalWaiter` notifications during `DisposeAsync` were moved outside both `_stateLock` and `_finalizationGate` (`6373092`).
2. **Long-running I/O under locks (`FIXED → PASS`):**
   - **Defect found:** Previously `_finalizationLock` was a single global exclusive `Lock` held across `TryCaptureHostFileIdentity(effectiveDest)` (which can hash up to `128 MiB` on disk during confirmed overwrite), potentially stalling unrelated device queues during finalization.
   - **Fix (`6373092`):** Replaced with `ReaderWriterLockSlim _finalizationGate` (workers acquire concurrent shared read locks so unrelated devices never block each other; `DisposeAsync` acquires the exclusive write lock once to seal `_shutdownInterruptedSealed = true`). Moved heavy `128 MiB` SHA-256 pre-verification outside `_finalizationGate`, keeping only O(1) metadata (and `<= 4 MiB` fast re-hash) + `File.Move` inside the shared read lock.
3. **Worker lifecycle, shutdown, persistence, & recovery (`PASS`):**
   - `Lazy<DeviceQueueWorker>` (`ExecutionAndPublication`) strictly prevents duplicate workers per serial.
   - Shutdown stops intake immediately, cancels workers, seals remaining `Running` jobs as `Interrupted` inside `_finalizationGate.EnterWriteLock()`, and persists `Interrupted` to SQLite even on drain timeout; late workers cannot call `File.Move` or start/complete remote promotion once sealed.
   - SQLite conditional `WHERE` guards prevent late updates from overwriting terminal states; retries transition exclusively via `TryRequeueForRetryAsync`.
   - `.droidforge.part` cleanup covers cancellation, errors, disconnect-before-`DONE`, and startup crash recovery (`TryCleanupOrphanPartFiles`).
4. **Remote upload 4-stage integrity distinction (`PASS`):**
   - **Data transmitted:** `AdbSyncProtocol.SendFileAsync` streams `<= 64 KiB` `DATA` chunks and sends `DONE` + mtime.
   - **Device accepted & final protocol acknowledgement received:** `SendFileAsync` blocks until the device replies `OKAY` + 4 zero bytes; EOF, `FAIL`, or malformed packets throw and mark the job `Failed` (never `Completed`).
   - **Post-upload remote verification completed:** `TransferQueueService` confirms `bytesSent == totalBytes` and runs `StatAsync(..., followSymlinks: true)` verifying `Exists`, `IsRegularFile`, and `Size == totalBytes` before marking `Completed` (`HashCalculated`).
   - **Non-atomicity explicitly represented:** ADB Sync `SEND` is **not** remotely atomic; failures/cancellations mid-stream explicitly record in `PartialFileState` that the remote destination may contain incomplete bytes until overwritten or removed.

---

## 8. Physical Android Device Validation (Part D)

**Command executed:**

```powershell
& 'C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools\adb.exe' devices -l
```

**Exit code:** `0`  
**Output:**

```text
List of devices attached
```

| Physical Device Check | Status |
| :--- | :---: |
| Read-only discovery (device model, Android/API level, `/proc/mounts`, storage roots, `/Android/data`, `/Android/obb`, symlinks) | **BLOCKED / NOT RUN** |
| Disposable real-device transfers (download, upload, empty/Unicode/large files, SHA-256, conflicts, cancel, USB disconnect, retry) | **BLOCKED / NOT RUN** |

No authorized physical Android handset was connected during this validation run. No emulator or mocked results were substituted.

---

## 9. Fixes Applied & Associated Tests

Committed separately in **`6373092`**:

- [DatabaseMigrator.cs](file:///e:/Projects/DroidForge/src/DroidForge.Infrastructure/Database/DatabaseMigrator.cs): Rejects schema versions `> LatestVersion`, validates required v1 columns before Migration 2 and all 18 v2 columns post-migration inside the transaction (rolling back cleanly on failure), and uses `CancellationToken.None` on rollback.
- [TransferQueueService.cs](file:///e:/Projects/DroidForge/src/DroidForge.Application/Services/TransferQueueService.cs): Replaced exclusive `_finalizationLock` with `ReaderWriterLockSlim` (`_finalizationGate`), moved full confirmed-overwrite hashing outside the lock, and moved `SignalWaiter` calls outside locks in `DisposeAsync`.
- [TransferJobRepositoryTests.cs](file:///e:/Projects/DroidForge/tests/DroidForge.Infrastructure.Tests/TransferJobRepositoryTests.cs): Added `DatabaseMigrator_RejectsCorruptFutureSchemaMissingColumnsAndRollsBackMidMigrationFailure`.

---

## 10. Final Debug & Release Verification (Part E)

**Command executed (exit code `0`):**

```powershell
.\.dotnet\dotnet.exe build DroidForge.sln -c Debug --no-restore --disable-build-servers -m:1 -nologo
.\.dotnet\dotnet.exe test DroidForge.sln -c Debug --no-build -m:1 --verbosity minimal
.\.dotnet\dotnet.exe build DroidForge.sln -c Release --no-restore --disable-build-servers -m:1 -nologo
.\.dotnet\dotnet.exe test DroidForge.sln -c Release --no-build -m:1 --verbosity minimal
```

| Configuration | Build Warnings / Errors | Passed / Total | Breakdown (`Core / Platform / App / Infra / Integration / Desktop`) |
| :--- | :---: | :---: | :--- |
| **Debug** | `0 / 0` | `151 / 151` (`0` failed, `0` skipped) | `81 / 2 / 15 / 33 / 19 / 1` |
| **Release** | `0 / 0` | `151 / 151` (`0` failed, `0` skipped) | `81 / 2 / 15 / 33 / 19 / 1` |

- **Diff check:** Only `DatabaseMigrator.cs`, `TransferQueueService.cs`, `TransferJobRepositoryTests.cs`, and this report were modified/added. Zero Gate 4 UI files or unrelated changes.

---

## 11. Remaining Risks & Limitations

1. **Physical Android handset validation (`BLOCKED`):** Real Android 13 storage behavior (`/proc/mounts` quirks, scoped storage `/Android/data` & `/Android/obb` EACCES handling, USB mid-transfer unplug, large file transfer throughput, and removable SD/FAT32 mounts) remains unverified on hardware until a physical handset is connected.
2. **Real legacy `transfer_jobs` rows:** The discovered real legacy `droidlab.db` had `0` rows in `transfer_jobs` (it did contain real rows in `devices`, `operations`, and `operation_logs`, all preserved intact); v1 `transfer_jobs` row migration was verified by seeding synthetic v1 rows with NULL optional fields into a disposable copy of that real DB.
3. **ADB Sync upload non-atomicity:** Mid-stream upload cancellation or disconnect before `OKAY` can leave partial bytes at the remote destination; DroidForge explicitly surfaces this in `PartialFileState` and never marks the job `Completed`.
4. **Windows exclusive file lock during confirmed overwrite:** `File.Move(..., overwrite: true)` cannot replace a file locked open without `FileShare.Delete`; DroidForge preserves the target, deletes `.droidforge.part`, and fails cleanly.

---

## 12. Final Recommendation

- **Database migration & transfer-queue reliability (Parts A, B, C, E):** **GO (PASS)** — real legacy v1 → v2 upgrade verified safely on an isolated copy (original untouched), schema-guard defects fixed and proven with regression tests, zero deadlocks or cross-device finalization lock contention, `151 / 151` tests passing in Debug and Release with `0` warnings.
- **Gate 4 UI launch:** **NO-GO (HOLD — BLOCKED ON PHYSICAL DEVICE)** until **Part D (Physical Android Device Validation)** is executed on the connected Samsung Android 13 handset with recorded real-device evidence. Once the handset is attached and authorized, run Part D cleanly against a disposable test directory and then proceed to Gate 4.
