# Contributing to DroidForge

Thank you for contributing to **DroidForge**! Please follow these engineering rules on every pull request:

1. **Architecture Boundaries**:
   - `DroidForge.Core` must never reference Avalonia, SQLite, OS APIs, or external packages.
   - UI views (`*.axaml` / `*.axaml.cs`) must contain presentation markup only; keep state in ViewModels and business logic in `DroidForge.Application`.
2. **Command & Device Safety**:
   - Execute external tools exclusively through `IProcessRunner` (`SafeProcessRunner`) using `ProcessStartInfo.ArgumentList`. Never construct shell command strings or invoke `cmd.exe` / `powershell` / `sh` / `bash`.
   - Every device-specific ADB or Fastboot command must bind to a validated `DeviceSerial` via `-s <serial>`.
   - State-changing or destructive operations must declare an appropriate `RiskLevel` and require explicit user confirmation via `IConfirmationService`.
3. **Honest Telemetry & Platform Boundaries**:
   - Represent unavailable properties as `null` / `"Unavailable"`. Never fabricate values or use hardcoded sample devices outside automated test suites.
   - Never implement FRP bypasses, screen-lock bypasses, activation-lock circumvention, or exploit-based protocols.
4. **Build & Test Bar**:
   - `dotnet build DroidForge.sln` must succeed with **0 warnings** (`TreatWarningsAsErrors=true`).
   - All unit, integration, and headless UI tests (`dotnet test DroidForge.sln`) must pass without requiring a physical phone attached to CI runners.
