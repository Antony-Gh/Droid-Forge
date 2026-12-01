# Development Setup, Build & Execution Guide

## Prerequisites

- **.NET 10 SDK** (`10.0.100` or newer; verified with `10.0.404` via `global.json`).
  - If your machine does not have a global .NET 10 SDK installed, run `./scripts/bootstrap-dotnet.ps1` (Windows) or `./scripts/bootstrap-dotnet.sh` (macOS/Linux) to install a repository-local SDK into `.dotnet/` without modifying machine-wide state.
- **Android SDK Platform-Tools** (`adb` and `fastboot`) for real hardware detection. DroidForge launches and operates safely even when Platform-Tools are absent, surfacing actionable diagnostics and path configuration in Settings.
- **Supported Host OS**: Windows 10/11 (`x64`/`arm64`), macOS 13+ (`arm64`/`x64`), or Linux (`x64`/`arm64` with X11/Wayland).

## Restore, Build & Test

```bash
dotnet restore DroidForge.sln
dotnet build DroidForge.sln --configuration Release
dotnet test DroidForge.sln --configuration Release
```

If using the repository-local SDK on Windows PowerShell:

```powershell
.\.dotnet\dotnet.exe restore DroidForge.sln
.\.dotnet\dotnet.exe build DroidForge.sln --configuration Release
.\.dotnet\dotnet.exe test DroidForge.sln --configuration Release
```

## Running & Publishing DroidForge Desktop

```bash
dotnet run --project src/DroidForge.Desktop/DroidForge.Desktop.csproj
```

On Windows, you can also publish and launch a self-contained single-file `DroidForge.exe` using the helper script:

```bash
python scripts/build_exe.py
```

### Environment Overrides & Legacy Compatibility

- `DROIDFORGE_DATA_DIR`: Overrides the per-user data directory (`droidforge.db`, `settings.json`, `logs/`), useful for portable execution or low-disk-space system drives.
  - Legacy `DROIDLAB_DATA_DIR` is still honored automatically if `DROIDFORGE_DATA_DIR` is unset. If an override directory already contains `droidlab.db` and no `droidforge.db`, DroidForge opens `droidlab.db` directly to avoid creating a duplicate database.
- `DROIDFORGE_ADB_HOME`: Optional directory override for ADB's `.android` vendor key folder in isolated test environments (falls back to legacy `DROIDLAB_ADB_HOME` if unset).
