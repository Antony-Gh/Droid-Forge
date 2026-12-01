# Development Setup, Build & Execution Guide

## Prerequisites

- **.NET 10 SDK** (`10.0.100` or newer; verified with `10.0.404` via `global.json`).
  - If your machine does not have a global .NET 10 SDK installed, run `./scripts/bootstrap-dotnet.ps1` (Windows) or `./scripts/bootstrap-dotnet.sh` (macOS/Linux) to install a repository-local SDK into `.dotnet/` without modifying machine-wide state.
- **Android SDK Platform-Tools** (`adb` and optionally `fastboot`) for real hardware detection. DroidLab launches and operates safely even when Platform-Tools are absent, surfacing actionable diagnostics and path configuration in Settings.
- **Supported Host OS**: Windows 10/11 (`x64`/`arm64`), macOS 13+ (`arm64`/`x64`), or Linux (`x64`/`arm64` with X11/Wayland).

## Restore, Build & Test

```bash
dotnet restore DroidLab.sln
dotnet build DroidLab.sln --configuration Release
dotnet test DroidLab.sln --configuration Release
```

If using the repository-local SDK on Windows PowerShell:

```powershell
.\.dotnet\dotnet.exe restore DroidLab.sln
.\.dotnet\dotnet.exe build DroidLab.sln --configuration Release
.\.dotnet\dotnet.exe test DroidLab.sln --configuration Release
```

## Running DroidLab Desktop

```bash
dotnet run --project src/DroidLab.Desktop/DroidLab.Desktop.csproj
```

### Useful Environment Overrides

- `DROIDLAB_DATA_DIR`: Overrides the per-user data directory (`droidlab.db`, `settings.json`, `logs/`), useful for portable execution or low-disk-space system drives.
- `DROIDLAB_ADB_HOME`: Optional directory override for ADB's `.android` vendor key folder in isolated test environments.
