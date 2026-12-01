# Security Architecture

DroidForge treats device command outputs, paths, settings files, and external archives as untrusted inputs.

## 1. Process Execution Hardening (`SafeProcessRunner`)

- **Fully-Qualified Executables Only**: Rejects relative executable names to prevent current-working-directory binary hijacking.
- **No Shell Intermediaries**: Explicitly blocks `cmd`, `cmd.exe`, `powershell`, `powershell.exe`, `pwsh`, `pwsh.exe`, `sh`, `bash`, and `zsh`.
- **ArgumentList Isolation**: Every argument is appended individually to `ProcessStartInfo.ArgumentList`; NUL characters (`\0`) are rejected before process start.
- **Bounded Output Draining**: Both `StandardOutput` and `StandardError` are drained asynchronously with configurable character caps (`MaxOutputChars`) so verbose or adversarial device output cannot exhaust host memory or deadlock OS pipes.
- **Timeouts & Cancellation**: Every command runs under a linked `CancellationTokenSource` with configurable timeout (`CommandTimeoutSeconds`, 3–300 s).

## 2. Device Identity, Wireless Secrets & Concurrency Safety

- **`DeviceSerial` & `NetworkEndpoint` Validation**: Rejects leading hyphens (`-s`, `--help`), whitespace, and shell metacharacters.
- **`PairingCode` Secret Redaction**: `PairingCode.ToString()` returns `"••••••"`; pairing codes are cleared immediately from the UI upon submit and never persisted to SQLite or log files.
- **Explicit `-s <serial>` Binding**: Prevents accidental execution on an arbitrary phone when multiple devices are attached.
- **Per-Device Locking (`DeviceLockManager`)**: Enforces `Shared` (read-only) vs. `Exclusive` (state-changing) locks per device serial inside `OperationEngine`.
- **Risk-Tiered Confirmation**: Operations with `RiskLevel >= Medium` transition through `WaitingForConfirmation` and block on `IConfirmationService` before `ExecuteAsync` can run.

## 3. Data Privacy, Safe Migration & Non-Bypass Policy

- Serial numbers are masked by default (`SerialMasker.Mask`), and host user home paths are redacted as `~` in logs (`LogSanitizer`).
- Legacy `DroidLab` data migration never deletes or modifies the original legacy files and verifies copied SQLite files with `PRAGMA integrity_check;`.
- Zero telemetry, zero external network calls at runtime, and strict prohibition against bypassing Android Secure Boot, anti-rollback protections, FRP, activation locks, or screen-lock authentication.
