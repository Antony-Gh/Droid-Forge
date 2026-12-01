# Security Architecture

DroidLab treats device command outputs, paths, settings files, and external archives as untrusted inputs.

## 1. Process Execution Hardening (`SafeProcessRunner`)

- **Fully-Qualified Executables Only**: Rejects relative executable names to prevent current-working-directory binary hijacking.
- **No Shell Intermediaries**: Explicitly blocks `cmd`, `cmd.exe`, `powershell`, `powershell.exe`, `pwsh`, `pwsh.exe`, `sh`, `bash`, and `zsh`.
- **ArgumentList Isolation**: Every argument is appended individually to `ProcessStartInfo.ArgumentList`; NUL characters (`\0`) are rejected before process start.
- **Bounded Output Draining**: Both `StandardOutput` and `StandardError` are drained asynchronously with configurable character caps (`MaxOutputChars`) so verbose or adversarial device output cannot exhaust host memory or deadlock OS pipes.
- **Timeouts & Cancellation**: Every command runs under a linked `CancellationTokenSource` with configurable timeout (`CommandTimeoutSeconds`, 3–300s).

## 2. Device Identity & Concurrency Safety

- **`DeviceSerial` Validation**: Rejects leading hyphens (`-s`, `--help`) and shell metacharacters (`^[A-Za-z0-9._:\[\]%@\-]+$`, max 128 chars).
- **Explicit `-s <serial>` Binding**: Prevents accidental execution on an arbitrary phone when multiple devices are attached.
- **Per-Device Locking (`DeviceLockManager`)**: Enforces `Shared` (read-only) vs. `Exclusive` (state-changing) locks per device serial inside `OperationEngine`.
- **Risk-Tiered Confirmation**: Any operation with `RiskLevel >= Medium` transitions through `WaitingForConfirmation` and blocks on `IConfirmationService` before `ExecuteAsync` can run.

## 3. Data Privacy & Non-Bypass Policy

- Serial numbers are masked by default (`SerialMasker.Mask`, e.g., `R58•••••••DE`).
- Host user home paths are redacted as `~` in logs (`LogSanitizer`).
- Zero telemetry, zero external network calls at runtime, and zero storage of passwords or authentication tokens.
- Strict prohibition against bypassing Android Secure Boot, anti-rollback protections, FRP, activation locks, or screen-lock authentication.
