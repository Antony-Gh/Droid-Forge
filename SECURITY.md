# Security Policy

## Core Security Invariants

DroidLab is designed around strict host and device safety guarantees:

- **Least Privilege**: Runs as a standard unprivileged user (`asInvoker` on Windows; never requests `sudo` on macOS/Linux).
- **Zero Shell Interpolation**: External tools (`adb`, `fastboot`) are invoked strictly via `ProcessStartInfo.ArgumentList` from validated, fully-qualified paths. Relative `PATH` entries and shell intermediaries (`cmd.exe`, `powershell`, `pwsh`, `sh`, `bash`) are rejected.
- **Explicit Device Targeting**: Every device operation validates its serial via `DeviceSerial` (rejecting leading `-` option injection and shell metacharacters) and passes `-s <serial>` explicitly so multi-device workstations never target the wrong phone.
- **Explicit User Confirmation**: Operations classified at `RiskLevel.Medium` or higher require interactive confirmation displaying target device identity, prerequisites, and data-loss disclosures.
- **Zero Unauthorized Bypasses**: DroidLab strictly respects Android Secure Boot, OEM cryptographic signature checks, anti-rollback counters, Factory Reset Protection (FRP), screen-lock authentication, and enterprise device ownership policies.
- **Privacy & Local-Only Data**: No telemetry, credentials, Google account tokens, or private user files are collected or transmitted externally. Serial numbers are masked by default in the UI (`SerialMasker`), and host user home paths are sanitized in logs (`LogSanitizer`).

## Reporting a Vulnerability

Do not open public issues for security vulnerabilities (such as argument injection, path traversal in archive/backup inspection, or unintended command execution). Report security findings privately to the repository maintainers with reproduction steps and affected versions.
