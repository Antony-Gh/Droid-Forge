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
- **Risk-Tiered Confirmation**: Operations with `RiskLevel >= Medium` transition through `WaitingForConfirmation` and block on `IConfirmationService` before `ExecuteAsync` can run. In headless CLI (`droidforge-cli`), ordinary mutations require `--yes`, whereas `RiskLevel.Critical` operations with `DataLossPossible = true` (such as `unlock`, `odin flash`, `fastboot-batch run`, and `root restore-app`) require **both** `--yes` and `--confirm-destructive`, without bypassing validation or allowlists.

## 3. Data Privacy, Safe Migration & Non-Bypass Policy

- Serial numbers are masked by default (`SerialMasker.Mask`), and host user home paths are redacted as `~` in logs (`LogSanitizer`).
- Legacy `DroidLab` data migration never deletes or modifies the original legacy files and verifies copied SQLite files with `PRAGMA integrity_check;`.
- Zero telemetry, zero external network calls at runtime (except user-consented official Google Platform-Tools or LGPL FFmpeg downloads verified by SHA-256), and strict prohibition against bypassing Android Secure Boot, anti-rollback protections, FRP, MDM, Play Protect, or screen-lock authentication.

## 4. First-Party Android Companion & Clean-Room Mirroring Trust Model (`ADR-009`)

- **X.509 Signer Pinning First**: Before connecting to a companion service or launching its embedded mirroring entrypoint, the host verifies the installed package via `ICompanionVerificationService` (`DF-REQ-08`) against the configured SHA-256 certificate digest (`CompanionVerificationState.Verified`).
- **Loopback-Only ADB Forwarding**: Companion and mirroring sockets bind exclusively to Android `localabstract:` Unix domain sockets forwarded via `adb -s <serial> forward tcp:0 localabstract:...` onto `127.0.0.1` (never `0.0.0.0` LAN listeners).
- **Ephemeral Session Authentication**: Every session uses a 256-bit `CompanionToken` (`ToString()` redacted as `"••••••"`) delivered strictly via ADB-restricted launch/stdin channels and verified with HMAC-SHA256 challenge-response before any RPC or media packet is processed.
- **Allowlisted Verbs & Bounded Framing**: Control frames obey strict maximum byte caps and an allowlisted `CompanionRpcMethod` catalog (`companion.*`, `pim.*`, `backup.*`, `mirror.*`)—never an arbitrary shell execution verb.
