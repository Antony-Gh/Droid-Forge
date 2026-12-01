# DroidForge — Milestone 2A Implementation Prompt & Specification

## Process Execution Hardening, Device Session Caching & Serialized Operation Persistence

> **Product:** DroidForge (`0.1.0` -> `0.2.0` Foundation) — *Control. Diagnose. Engineer.*
> **Prerequisite Gate:** Must be 100% implemented, tested, and verified **before** starting Milestone 2B (File Manager with isolated ADB Sync component) or Milestone 2C (Application Manager).

---

## 1. Mission & Strict Scope Boundary

You are acting as a Principal .NET / Systems Engineer hardening DroidForge's foundational runtime infrastructure in `E:\Projects\DroidForge`.

- **DO implement:**
  1. **Process Execution Infrastructure (`Core` + `Infrastructure`):**
     - Streaming stdout/stderr line delivery with accurate `\r` and `\n` handling (`IProcessRunner.RunStreamingAsync` / `ProcessStreamHandlers`).
     - Sensitive standard-input delivery (`ProcessRequest.StandardInputText`, strictly excluded from logs/errors) and migration of `AdbClient.PairWirelessAsync` so wireless pairing codes are delivered via `adb pair <endpoint>` stdin instead of process CLI arguments.
     - Binary stdout capture (`IProcessRunner.RunBinaryAsync` with `MaxOutputBytes` hard bound) for screenshots (`exec-out screencap -p`) and binary payloads.
     - `IChildProcessRegistry` + `ChildProcessRegistry` for tracking, cancelling, and gracefully terminating long-lived child processes on shutdown (wired into DI and `App.axaml.cs` exit cleanup) to guarantee zero orphan processes.
     - Preserve `UseShellExecute = false`, `ProcessStartInfo.ArgumentList`, shell-intermediary blocking, NUL rejection, fully-qualified path enforcement, timeouts, and cancellation.
  2. **Device Session Caching (`Application`):**
     - Cache immutable per-session device properties (`getprop`, `uname -r`, `settings get global device_name`) inside `DeviceRegistryService` so steady-state 5-second auto-refreshes stop spawning ~7 redundant ADB subprocesses per device.
     - Refresh volatile telemetry (`dumpsys battery`, `df -k /data`, `df -k /storage/emulated`, `/proc/uptime`) while serving cached static properties.
     - Invalidate the device's session cache immediately upon disconnect, reconnect, mode change, status change, transport change, or explicit forced refresh (`RefreshAsync(forceFullRefresh: true)`).
  3. **Serialized, Awaited Operation Persistence (`Application`):**
     - Replace fire-and-forget `_ = SaveQuietlyAsync(record);` writes in `OperationEngine` with serialized, awaited per-operation persistence so every state transition (`Created -> Validating -> WaitingForConfirmation -> Running -> Verifying -> Completed/Failed/Cancelled`) persists in strict chronological order to SQLite.
     - Make persistence failures observable (structured `ILogger` error + `PersistenceFailed` event / tracked diagnostic counter on `IOperationEngine`) instead of silently losing errors.
  4. **Deterministic Regression & Read-Only Hardware Verification (`Tests`):**
     - Add comprehensive automated tests for streaming (`\r` & `\n`), mid-stream cancellation, stdin delivery, pairing-code exclusion from argv & logs, binary stdout capture & byte-cap protection, `IChildProcessRegistry` orphan-free cleanup, session caching & invalidation, serialized persistence ordering & failure observability, and multi-device concurrency / SQLite consistency.
     - Preserve all 62 existing automated tests (100% passing) and verify zero warnings/errors in both Debug and Release builds.
     - Validate read-only binary capture and session caching against any connected physical Android device (without mutating user data).

- **DO NOT:**
  - Start implementing File Manager (`Milestone 2B`) or Application Manager (`Milestone 2C`).
  - Introduce Electron, Tauri, React, Rust, or any new external NuGet packages.
  - Copy code or assets from GPL-licensed `ADBKit` or any unlicensed/third-party reference repository.
  - Allow ViewModels to execute ADB/Fastboot commands directly.
  - Rewrite Git history or weaken security controls.

---

## 2. Mandatory Execution Order (Atomic Commits)

1. **Audit current repository** (`git status`, `IProcessRunner`, `SafeProcessRunner`, `AdbClient`, `DeviceRegistryService`, `OperationEngine`, `App.axaml.cs`, existing tests).
2. **Commit 1 — Process Execution Infrastructure:** `Core` contracts (`IProcessRunner`, `ProcessRequest`, `ProcessStreamHandlers`, `BinaryProcessResult`, `IChildProcessRegistry`) + `Infrastructure` (`SafeProcessRunner`, `ChildProcessRegistry`, `AdbClient.PairWirelessAsync` stdin migration, DI registration) + `Desktop` shutdown cleanup (`App.axaml.cs`).
3. **Commit 2 — Device Session Caching & Serialized Persistence:** `DeviceRegistryService` immutable property cache + invalidation rules; `OperationEngine` serialized awaited persistence + observable persistence failure reporting.
4. **Commit 3 — Comprehensive Milestone 2A Tests & Verification:** Add deterministic tests across `Core.Tests`, `Infrastructure.Tests`, `Application.Tests`, and `Integration.Tests`; verify Debug + Release builds (`0 Warning(s), 0 Error(s)`), all tests passing, and read-only live hardware probe if a handset is attached.

---

## 3. Non-Negotiable Acceptance Criteria

| # | Acceptance Criterion | Verification Method |
| --- | --- | --- |
| 1 | Streaming stdout/stderr splits accurately on both `\r` and `\n`, respects `MaxOutputChars`, and terminates cleanly on cancellation/timeout | Unit tests with real child processes (`Infrastructure.Tests`) |
| 2 | `AdbClient.PairWirelessAsync` passes ONLY `["pair", endpoint]` in `ArgumentList`, delivers `PairingCode` exclusively via stdin, and leaks zero secret bytes to logs/errors/UI | Unit + Integration tests + real `adb.exe` stdin verification |
| 3 | `RunBinaryAsync` captures exact binary bytes without UTF-8 corruption, enforces `MaxOutputBytes`, and handles cancellation | Unit tests + optional read-only `exec-out screencap -p` PNG header verification |
| 4 | `IChildProcessRegistry` tracks active long-lived child processes and terminates all cleanly on `TerminateAllAsync` and desktop shutdown | Unit tests spawning live child process + verifying process exit |
| 5 | Steady-state device refreshes skip `getprop`/`uname`/`device_name` when cached; disconnect/reconnect/mode/status change invalidates cache immediately | Unit + Integration tests counting exact ADB invocations (`Application.Tests`, `Integration.Tests`) |
| 6 | `OperationEngine` persists every state transition in strict order (zero out-of-order SQLite races) and surfaces persistence failures via `PersistenceFailed` | Concurrency & failing-repository tests (`Application.Tests`) |
| 7 | Multi-device concurrency + SQLite consistency verified under parallel operations | Integration tests (`Integration.Tests`) |
| 8 | Zero warnings, zero errors in Debug & Release; all 62 pre-existing tests + all new Milestone 2A tests pass | `dotnet build` (Debug + Release) & `dotnet test` |
