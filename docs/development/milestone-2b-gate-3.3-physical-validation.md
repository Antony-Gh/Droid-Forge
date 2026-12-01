# DroidForge — Milestone 2B Gate 3.3: Physical Device Validation

**Date:** 2026-12-02  
**Branch:** `master`  
**Starting Frozen Commit:** `0da459edd6fe8d2d5e8d06b19943de35e082fd10` (`0da459e`, clean working tree)  
**Validation Target:** Real Samsung Galaxy S20 FE (`SM-G780F`), Android 13 (API 33)  
**Execution Scope:** 100% real production DroidForge assemblies (`DroidForge.Core`, `DroidForge.Platform`, `DroidForge.Application`, `DroidForge.Infrastructure`) communicating over loopback with the live ADB daemon (`adb` 37.0.0) and an isolated SQLite database. Zero mocked ADB responses and zero simulated disconnects.

---

## 1. Pre-Test Baseline

| Field | Recorded Baseline Value |
| :--- | :--- |
| Manufacturer / Model | `samsung` / `SM-G780F` (`product:r8sxx`, `device:r8s`) |
| Android Version / SDK | Android `13` / API `33` (Security Patch `2025-10-01`) |
| Device Serial (Redacted) | `RF8N***RJW` |
| Initial ADB State | `device` (`Online`, `Mode=System`, `TransportId=3`, USB authorized) |
| Git Baseline | `0da459edd6fe8d2d5e8d06b19943de35e082fd10`, clean working tree |
| Disposable Remote Directory | `/storage/emulated/0/DroidForge_Gate33_20261202_0046` (created fresh, verified `0` entries before testing) |
| Pre-Test Root Snapshot | `/storage/emulated/0` had `14` top-level directories (`0` files, `0` symlinks); privacy-safe name/kind/size hashes recorded |
| Personal / Protected Files Modified | **None** (manifest restricted exclusively to `/storage/emulated/0/DroidForge_Gate33_20261202_0046`) |

---

## 2. Hard Pass / Fail Summary

| Area | Pass Condition | Initial Baseline (`0da459e`) | Post-Fix Re-Verification |
| :--- | :--- | :--- | :--- |
| **Discovery** | Real mount info parsed correctly; inaccessible locations reported honestly | **FAIL (Defect #1 caught)** | **PASS** |
| **Transfers** | Independent SHA-256 matches for completed test transfers | **PASS** | **PASS** |
| **Conflicts** | Skip, rename, overwrite confirmation & decline behave correctly | **PASS** | **PASS** |
| **Cancellation** | No false completion; temporary host files cleaned up | **PASS** | **PASS** |
| **Disconnect** | Real physical USB unplug; no false completion; honest partial remote state | **PASS** | **PASS** |
| **Recovery** | Reconnection and explicit SQLite retry work without corrupting existing files | **PASS** | **PASS** |
| **Cleanup** | Only manifest fixtures removed; personal and protected data untouched | **PASS** | **PASS** |

---

## 3. Detailed Physical Validation Results

### 3.1 Read-Only Discovery & Mount Parsing
- **Negotiated ADB Sync Capabilities:** `SupportsStatV2=True`, `SupportsListV2=True`, `SupportsSendRecvV2=True` (21 features negotiated via `host:host-features ∩ host-serial:<serial>:features`).
- **Real `/proc/mounts` Parsing:** Parsed **164** live mount entries with zero errors, accurately identifying:
  - `/` (`ext4`, `ro=True`)
  - `/data` (`f2fs`, `ro=False`)
  - `/storage/emulated` (`fuse`, `ro=False`, `noexec=True`, `>4GB=True`, `symlinks=False`)
  - `/storage/emulated/0/Android/data` & `/storage/emulated/0/Android/obb` (`sdcardfs`, `ro=False`, `noexec=True`, `symlinks=False`)
  - Samsung Dual Messenger secondary user mounts (`/storage/emulated/95`) without falsely surfacing them as removable SD cards.
- **Storage Roots Discovered:**
  - Standard (`1`): `Internal Shared Storage` (`/storage/emulated/0`, `Accessible`, `fuse`).
  - Advanced (`3`): adds `Device Root (/)` (`ReadOnly`, `ext4`) and `Private App Sandboxes (/data/data)` (`Restricted`, `f2fs`).
- **Scoped Storage Paths (Read-Only):**
  - `/storage/emulated/0/Android/data` (`227` entries) and `/storage/emulated/0/Android/obb` (`8` entries) on this Samsung Android 13 `sdcardfs` overlay were listed via `LIS2` (`UsedV2=True`) and honestly flagged `IsScoped=True` with `RestrictionNotice="Android scoped-storage directory: visibility and write permissions vary by Android version and OEM policy."` (zero bypasses).
- **Symlink Handling (`LST2` vs `STA2`):**
  - `/sdcard`: `LST2(no-follow)` -> `Symlink` (`0xA1A4`, v2); `STA2(follow)` -> `Directory` (`0x41F8`, v2).
  - `/storage/self/primary`: `LST2(no-follow)` -> `Symlink` (`0xA1FF`, v2); `STA2(follow)` -> `Directory` (`0x41F8`, v2).

### 3.2 Hardware-Demonstrated Defect Caught & Fixed (Defect #1)
- **What failed on `0da459e`:**
  - `FileManagerService.ListDirectoryAsync` on `/data/data` and `/data/system` initially returned `Access=Accessible, EntryCount=0` (and `/data/system` even reported `CanUpload=True, CanCreateDirectory=True, CanDelete=True`).
- **Measured Root Cause on Physical Android 13 Hardware:**
  - Raw protocol probing (`STA2` + `LIS2`) on the S20 FE proved that `/data/data` (`mode=0771`, `uid=1000`, `errno=0`) and `/data/system` (`mode=0775`, `uid=1000`, `errno=0`) succeed on `STA2`, and when `adbd` (`u:r:adbd:s0`) hits `EACCES`/SELinux denial on `opendir()`, AOSP `adbd` sends **no `FAIL` packet** — it immediately emits `DONE` with **zero raw `DNT2` packets** (`rawPackets=0, dotPackets=0`).
  - Meanwhile, genuinely readable directories on POSIX mounts (`f2fs` `/data/local/tmp`, `sdcardfs` `Android/data` & `Android/obb`) emit `.` and `..` (`dotPackets=2`), whereas Android 13's `MediaProvider` `fuse` mount (`/storage/emulated/0`) omits `.` and `..` (`dotPackets=0`).
- **Surgical Fix Implemented:**
  1. Added `AdbSyncDirectoryListing(Entries, SawAnyRawEntry)` and `IAdbSyncClient.ListDirectoryWithMetadataAsync` (default interface method preserving backwards compatibility) plus `AdbSyncProtocol.ListV1WithMetadataAsync` / `ListV2WithMetadataAsync` tracking whether any raw `DENT`/`DNT2` packet (including `.` or `..`) arrived prior to `DONE`.
  2. Updated `FileManagerService.ListDirectoryAsync` to classify `IsAppSandboxRestricted(path)` with `0` entries as `PathAccessState.Restricted` (with accurate app-sandbox notice) and to classify silent zero-packet `adbd` denials (`SawAnyRawEntry == false && Entries.Count == 0`) on non-FUSE mounts (or scoped storage) as `PathAccessState.Restricted` with all mutation flags `false`, while preserving genuinely empty user directories on both POSIX mounts and FUSE `/storage/emulated/0`.
  3. Hardened `FileManagerService.ValidatePathWritableAsync` and `DeleteAsync` to block app-sandbox paths and silent `adbd`-inaccessible directories with `ErrorCode.PermissionDenied` before any mutation or confirmation prompt.
  4. Added protocol and application regression tests (`AdbSyncProtocolTests` + `FileManagerServiceTests`).
- **Post-Fix Physical Re-Verification on S20 FE (`TransportId=7`):**
  - `/data/data`: `Access=Restricted, CanBrowse=False, CanUpload=False, CanMkdir=False, CanDelete=False` (`"Protected by Android app sandboxing; inaccessible over standard ADB without root or debuggable 'run-as'."`)
  - `/data/system`: `Access=Restricted, CanBrowse=False, CanUpload=False, CanMkdir=False, CanDelete=False` (`"Android denied access to this directory (adbd returned no directory entries; protected by Android permissions or SELinux)."`)
  - `/data/local/tmp`: `Access=Accessible, CanBrowse=True, EntryCount=7`
  - Mutation block checks (verified before confirmation):
    - `CreateDirectoryAsync("/data/system", "gate33_probe_blocked")` -> `PermissionDenied`
    - `DeleteAsync(["/data/system"])` -> `PermissionDenied`
    - `DeleteAsync(["/data/data/com.example.probe"])` -> `PermissionDenied`

### 3.3 Transfers, Edge Cases, Conflicts, Mutations & Cancellation (T1–T7)
All independent remote digests were computed on-device via `adb shell sha256sum`; all independent host digests were computed via `SHA256.HashDataAsync`.

| Test | Scenario | Observed Physical Result |
| :--- | :--- | :--- |
| **T1** | 1 MiB Upload & Download Round-Trip | Upload `Completed` (`1,048,576 / 1,048,576`, `HashCalculated`), remote `sha256sum` exact match (`4bd18ec7bbbb00e4...`). Download w/ expected SHA -> `HashVerified`; w/o expected SHA -> `HashCalculated` (never falsely `HashVerified`). |
| **T2** | Empty (`0 B`) File Round-Trip | Upload & Download `Completed`, `0 B`, exact SHA-256 (`e3b0c44298fc1c14...`), `HashVerified`. |
| **T3** | Unicode Filename (`Gate33 café 日本語 тест (1).txt`) | Uploaded, listed via `LIS2`, remote `sha256sum` matched, downloaded `HashVerified`. |
| **T4** | Large File (`32 MiB`) Round-Trip | Upload `1.42s` (`22.5 MiB/s`), Download `1.05s` (`30.6 MiB/s`), independent SHA-256 matched both directions (`HashVerified`). |
| **T5a–d** | Upload Conflict Policies | `Skip`: skipped cleanly, existing untouched; `Rename`: created `conflict_target (1).bin`, both hashes matched; `OverwriteWithConfirmation` Declined: 1 prompt, `Cancelled`, existing untouched; Accepted: 1 prompt, `Completed`, overwritten SHA matched. |
| **T5e–h** | Download Conflict Policies | `Skip`: skipped cleanly, host untouched; `Rename`: created `conflict_target (1).bin`, both hashes matched; `OverwriteWithConfirmation` Declined: 1 prompt, `Cancelled`, host untouched, `0` `.part` files; Accepted: 1 prompt, `Completed`, `HashVerified`, `0` `.part` files. |
| **T6a–e** | Safe Mutations | Create folder, Rename file (`shaMatch=True`), Rename non-empty folder (`childPreserved=True`), Delete Declined (`Cancelled`, file preserved), Delete File Accepted (`deleted=1`, gone), Recursive Folder Delete Accepted (`DataLossPossible=True`, recursive warning present, gone). |
| **T7a** | Mid-Transfer Upload Cancel (`92 MiB`) | Cancelled at `5 MiB` while `Running` -> `State=Cancelled`, `PartialFileState="Upload cancelled mid-stream; remote destination may contain incomplete bytes until overwritten or removed."` Verified on handset: `remoteExists=True, remoteSize=5,701,632` B (honest reporting matched reality). |
| **T7b** | Mid-Transfer Download Cancel (`92 MiB`) | Cancelled at `5 MiB` while `Running` -> `State=Cancelled`, `leftoverParts=0`, `finalDestExists=False`, `PartialFileState="Temporary part file deleted after cancellation."`. |

### 3.4 Real Physical USB Disconnect & Explicit SQLite Recovery (8a–8b)
Sentinel file staged inside the disposable directory prior to disconnect tests: `sentinel_do_not_corrupt.bin` (`256 KiB`, SHA-256 `345907d6426aea40abcb57d93af94365e0ca6df3737fbdcb6a1b4af5ffdc6af0`).

- **8a — Mid-Upload Physical USB Unplug (`768 MiB`):**
  - Job `20349ed2-a927-42fc-a9f4-8a7008161f41` (`TransportId=5`) actively streaming; USB cable physically unplugged mid-transfer.
  - Captured result: `FinalState=Failed` (`FalseCompleted=False`), `Transferred=722,010,112 / 805,306,368` B (`~688.6 / 768 MiB`), `IntegrityStatus=None`, `PartialFileState="Upload failed before device OKAY acknowledgement; remote destination should be treated as incomplete."`, `ErrorMessage="The ADB Sync stream was interrupted (device disconnected or connection reset)."`, SQLite persisted state `Failed`.
  - **Reconnect & Explicit SQLite Retry (`TransportId=6`):**
    - Verified `adbd` unlinked the incomplete remote file upon hard USB disconnect (`ls: No such file or directory`), contrasting with soft cancel (T7a) where a `5.7 MB` partial file remained.
    - Executed `RetryJobAsync(20349ed2-a927-42fc-a9f4-8a7008161f41)` on the persisted SQLite record -> `State=Completed`, `805,306,368 / 805,306,368` B, `Integrity=HashCalculated`, independent remote `sha256sum` matched (`e1f0d1c2f037e37a...`), `SentinelIntact=True` (`345907d6426aea40...`).
- **8b — Mid-Download Physical USB Unplug (`768 MiB`):**
  - Job `051ddb73-a047-403b-a0a8-6e6b8e9e810d` (`TransportId=6`) actively downloading the verified `768 MiB` file; USB cable physically unplugged mid-transfer.
  - Captured result: `FinalState=Failed` (`FalseCompleted=False`), `Transferred=415,498,240 / 805,306,368` B (`~396.2 / 768 MiB`), `IntegrityStatus=None`, `PartialFileState="Temporary part file deleted after transfer failure."`, **`LeftoverPartFiles=0`**, **`FinalDestExists=False`**, SQLite persisted state `Failed`.
  - *(Diagnostic observation: unexpected EOF during live `RECV` unplug surfaced as `ErrorCode.MalformedOutput` / `"ADB Sync protocol error"` per existing `AdbSyncProtocolTests` EOF contract; safe failure, `.part` cleanup, and SQLite retryability all worked cleanly.)*
  - **Reconnect & Explicit SQLite Retry (`TransportId=7`):**
    - Executed `RetryJobAsync(051ddb73-a047-403b-a0a8-6e6b8e9e810d)` on the persisted SQLite record -> `State=Completed`, `805,306,368 / 805,306,368` B, `Integrity=HashVerified`, `PartialFileState="Atomic download completed and promoted from temporary part file."`, independent host SHA-256 matched (`e1f0d1c2f037e37a...`), `SentinelIntact=True` (`345907d6426aea40...`).

### 3.5 Manifest-Only Cleanup
- Manifest tracked `13` remote file entries and `3` remote directories, all strictly under `/storage/emulated/0/DroidForge_Gate33_20261202_0046`.
- Deleted `/storage/emulated/0/DroidForge_Gate33_20261202_0046` via confirmation-gated `FileManagerService.DeleteAsync` and verified gone via `StatPathAsync`.
- Immediate post-cleanup `/storage/emulated/0` integrity check against pre-test snapshot: `BeforeCount=14, AfterCount=14, RemovedPreExisting=0, AddedUnexpected=0`.
- Host scratch directory (`E:\Projects\DroidForge\.tmp\gate33`) removed and verified absent.

---

## 4. Automated Regression Verification (Post-Fix)

| Configuration | Build | Tests Passed | Failed / Skipped |
| :--- | :--- | :--- | :--- |
| **Debug** | `0` warnings, `0` errors | `197 / 197` (`Core 81`, `Platform 2`, `Application 16`, `Infrastructure 34`, `Integration 21`, `Desktop 43`) | `0` / `0` |
| **Release** | `0` warnings, `0` errors | `197 / 197` (`Core 81`, `Platform 2`, `Application 16`, `Infrastructure 34`, `Integration 21`, `Desktop 43`) | `0` / `0` |

---

## 5. Post-Review Discovery Audit: Empty FUSE vs Empty POSIX vs Inaccessible & Indeterminate Guard

To eliminate any risk that zero `DNT2` packets could misclassify a legitimate empty FUSE directory as `Restricted` — or allow an indeterminate state to authorize mutations — we executed a dedicated physical matrix on the S20 FE (`SM-G780F`, Android 13 / SDK 33, `TransportId=7`) and audited `FileManagerService`:

### 5.1 Physical S20 FE 3+ Case Matrix

| Case | Path on S20 FE | Real Mount FS | Raw `LIS2` (`entries` / `sawAnyRaw`) | `FileManagerService` Classification |
| :--- | :--- | :---: | :---: | :--- |
| **Case 1:** Readable non-empty FUSE | `/storage/emulated/0` | `fuse` | `entries=14`, `sawAnyRaw=True` | `Access=Accessible`, `CanBrowse=True`, mutations enabled |
| **Case 2:** Readable genuinely **EMPTY** FUSE | `/storage/emulated/0/DroidForge_Gate33_AuditEmpty_...` | `fuse` | `entries=0`, `sawAnyRaw=False` | **`Access=Accessible`**, `Entries=0`, `CanBrowse=True`, mutations enabled |
| **Case 2b:** Readable genuinely **EMPTY** POSIX (`f2fs`) | `/data/local/tmp/droidforge_audit_empty_...` | `f2fs` | `entries=0`, **`sawAnyRaw=True`** (emitted `.` & `..`) | **`Access=Accessible`**, `Entries=0`, `CanBrowse=True`, mutations enabled |
| **Case 2c:** Readable non-empty POSIX (`f2fs`) | `/data/local/tmp` | `f2fs` | `entries=8`, `sawAnyRaw=True` | `Access=Accessible`, `Entries=8` |
| **Case 3a:** Inaccessible App Sandbox (`f2fs`) | `/data/data` | `f2fs` | `entries=0`, **`sawAnyRaw=False`** | **`Access=Restricted`**, `CanBrowse=False`, all mutations disabled |
| **Case 3b:** Inaccessible SELinux dir (`f2fs`) | `/data/system` | `f2fs` | `entries=0`, **`sawAnyRaw=False`** | **`Access=Restricted`**, `CanBrowse=False`, all mutations disabled |
| **Case 3c:** Scoped-storage `sdcardfs` | `/storage/emulated/0/Android/data` | `sdcardfs` | `entries=227`, `sawAnyRaw=True` | `Access=Accessible`, `IsScoped=True`, honest restriction notice |

Cleanup verified immediately after audit: both temporary empty directories deleted (`delFuse=True`, `delPosix=True`), `/storage/emulated/0` count unchanged (`RootBefore=13`, `RootAfter=13`).

### 5.2 Signal Basis & Indeterminate-Access Hardening
1. **Signal basis (combined mount metadata + wire protocol, NOT zero entries alone):**
   - On known POSIX non-FUSE mounts (`f2fs`, `ext4`, `sdcardfs`, `tmpfs`, etc.), `readdir()` always emits `.` and `..` on a successful `opendir()` (proven by Case 2b: `entries=0, sawAnyRaw=True`), so `entries=0 && sawAnyRaw=False` establishes silent `adbd` `EACCES`/SELinux denial (`PathAccessState.Restricted`).
   - On non-scoped FUSE shared storage (`/storage/emulated/0`), FUSE omits `.` and `..` (proven by Case 2: `entries=0, sawAnyRaw=False`), so genuinely empty folders remain `PathAccessState.Accessible`.
   - When mount metadata is missing (`mount is null`) OR a FUSE-backed scoped-storage directory returns zero entries with `sawAnyRaw=False`, empty vs denied **cannot** be distinguished from `LIS2` alone — `FileManagerService.ClassifyZeroEntryListing` now classifies these honestly as **`PathAccessState.Unverified` (indeterminate)** rather than claiming `Restricted`, with all mutation capabilities `false`.
2. **Indeterminate never authorizes mutations:** Hardened `FileManagerService.ValidatePathWritableAsync` so both unknown-mount non-shared paths (`mount is null`) and `ZeroEntryClassification.Indeterminate` directories are explicitly rejected with `ErrorCode.PermissionDenied` before any mutation executes (covered by regression tests in `FileManagerServiceTests`).
3. **Upload Retry Integrity Honesty Clarification:** In production, `TransferQueueService` intentionally records `TransferIntegrityStatus.HashCalculated` (never falsely `HashVerified`) on uploads because ADB Sync provides no remote checksum command; `TransferQueueService` verifies host SHA-256 calculation, device `OKAY`, and remote `Stat` regular-file size match, while the Gate 3.3 physical validation harness additionally verified byte-for-byte remote integrity externally via `adb shell sha256sum`.
