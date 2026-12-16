---
phase: 1
researched_at: 2026-12-16
discovery_level: 1
---

# Phase 1 Research

## Objective
Answer the three Phase 1 baseline-hygiene research questions:
1. Identify exact files and lines containing stale `1.x` / `2.0.0` / `0.1.0` version fallbacks, outdated architecture/DB/IOKit docstrings, or stale documentation in `docs/architecture/overview.md` and `src/`.
2. Compare `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties`, `gradlew`, `.github/workflows/ci.yml`, and `.github/workflows/release.yml` (including local cached Gradle distributions vs. `8.10.2`), and define a clean standardization path that preserves offline/cached local and CI runs.
3. Audit `.github/workflows/test.yml`, `build-windows.yml`, `build-linux.yml`, `build-macos.yml`, and helper scripts in `scripts/` (both tracked and untracked/gitignored) for drift and cleanup needs.

## Discovery Level
**Level 1** — Direct verification of existing files, git history, and local caches.

## Key Decisions

### Decision 1: Gradle Wrapper & CI Version Alignment
**Question:** How should `gradle-wrapper.properties`, `gradlew`, `ci.yml`, and `release.yml` be standardized without breaking offline/cached runs?
**Options Considered:**
1. **Standardize `gradle-wrapper.properties` to `8.10.2` and keep `setup-gradle@v4` caching in CI:** Matches AGP `8.7.3` (`android/DroidForgeCompanion/build.gradle.kts:2`), matches CI (`ci.yml:60`, `release.yml:103`), and already has a complete verified local cache (`gradle-8.10.2-bin\a04bxjujx95o3nb99gddekhwo` with `.ok` sentinel).
2. **Bump CI to `9.7.1`:** Risks Android Gradle Plugin `8.7.3` incompatibility with Gradle 9.x and diverges from the CI-verified `8.10.2` toolchain.

**Decision:** Standardize `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties:3` to `gradle-8.10.2-bin.zip`, and update `ci.yml` / `release.yml` to invoke `./gradlew` (backed by `gradle/actions/setup-gradle@v4` cache) or keep `gradle-version: '8.10.2'` in parity with the wrapper.
**Confidence:** High

### Decision 2: GitHub Actions Workflow Consolidation & Alignment
**Question:** How should `test.yml` and `build-{windows,linux,macos}.yml` be aligned with `ci.yml` and `release.yml`?
**Options Considered:**
1. **Retain all 6 workflows with trigger/SDK alignment:** Update `ci.yml` branch triggers (`v2.0` -> drop or align), keep `global.json` across all workflows, and stop `build-*.yml` from firing duplicate `push`/`pull_request` builds with colliding artifact names (`droidforge-<rid>`).
2. **Consolidate PR/push verification into `ci.yml` (using `global.json`) and remove/repurpose `test.yml` + `build-*.yml`:** Eliminates redundant CI runs and artifact-name collisions with `release.yml`.

**Decision:** Align `.NET` SDK setup across `ci.yml` and `release.yml` to `global-json-file: global.json`, remove stale `v2.0`/`main` branch references in `ci.yml`/`test.yml`/`build-*.yml`, and either retire or restrict `test.yml` and `build-{windows,linux,macos}.yml` (`workflow_dispatch` only) so `ci.yml` is the single PR/push CI gate.
**Confidence:** High

---

## Findings

### 1. Stale Version Fallbacks, Outdated Docstrings, and Stale Docs (`src/`, `docs/`, `tools/packaging/`)

#### A. Stale Version Fallbacks & Manifests
| File & Line | Current Content | Issue / Required Action |
|---|---|---|
| `src/DroidForge.Desktop/App.axaml.cs:95-97` | `?? "2.0.0";` | Stale `2.0.0` fallback when `AssemblyInformationalVersionAttribute` and `Assembly.GetName().Version` are null. Align fallback to current/target version (or read from shared constant). |
| `src/DroidForge.Desktop/ViewModels/MainWindowViewModel.cs:55` | `return typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString() ?? "2.0.0";` | Stale `2.0.0` fallback in `ResolveAppVersion()`. Align with `App.axaml.cs` (and consider sharing one helper). |
| `src/DroidForge.Desktop/app.manifest:3` | `<assemblyIdentity version="0.1.0.0" name="DroidForge.Desktop"/>` | Still stuck at `0.1.0.0` from initial `DroidLab` scaffold. Update to `3.0.0.0` (and `4.0.0.0` in Phase 4). |
| `tools/packaging/macos/Info.plist.template:13,15` | `<string>0.1.0</string>` for `CFBundleVersion` and `CFBundleShortVersionString` | **Real packaging bug:** `scripts/package-macos.sh:30` runs `sed "s/__VERSION__/$VERSION/g"`, which leaves `0.1.0` untouched because `__VERSION__` placeholder is missing! Replace `0.1.0` with `__VERSION__`. |
| `tools/packaging/README.md:3` | `**DroidForge 1.0.0**` | Stale `1.0.0` doc reference. |

> **Do-Not-Touch False Positives Verified:**
> - `src/DroidForge.Desktop/Resources/Strings*.resx` (`Strings.resx:52-53`, `Strings.ar.resx:7`, `Strings.de.resx:7`, `Strings.es.resx:7`, `Strings.fr.resx:7`): `<resheader name="version"><value>2.0</value></resheader>` is the standard Microsoft ResX XML schema header, **not** a DroidForge version.
> - `ScrcpyModels.cs:29,32`, `DeviceManagerViewModel.cs:198,1738,1744`, `DeviceManagerView.axaml:259`, `ScrcpyProcessLauncher.cs:145`: `2.0+` / `3.0+` refer to external `scrcpy` CLI feature flags (`--no-audio`, `--new-display`).
> - `ToolInfo.cs:20` (`1.0.41`), `AdbSyncProtocol` (`v1`/`v2`), `CompanionProtocol` (`DFCP v1`), `LocalApkInspector` (`v1/v2/v3` APK signature schemes): protocol/format versions, not product versions.
> - `tests/DroidForge.Application.Tests/CompanionSessionServiceTests.cs:65,141`, `CompanionVerificationServiceTests.cs:138`, `tests/DroidForge.Infrastructure.Tests/AdbCompanionRpcClientTests.cs:220`: test fixture `versionName = "2.0.0"` strings (may optionally be kept as arbitrary fixture versions or updated).

#### B. Outdated Architecture / DB / IOKit / Phase Docstrings in `src/`
| File & Line | Current Content | Reality / Required Update |
|---|---|---|
| `src/DroidForge.Infrastructure/Usb/UsbMonitorFactory.cs:7` | `/// <summary>Honest no-op USB monitor for platforms where native hot-plug bindings are not yet active (macOS IOKit planned).</summary>` | `MacOsIokitUsbMonitor` (`src/DroidForge.Infrastructure/Usb/MacOsIokitUsbMonitor.cs:10-15`) is implemented and wired for macOS at `UsbMonitorFactory.cs:45-48`. Update docstring on `PollingFallbackUsbMonitor` to describe it as the fallback no-op monitor for unsupported platforms where no native OS USB monitor is registered. |
| `src/DroidForge.Modules/DeviceManager/DeviceManagerModule.cs:13,25,30` | `RoadmapPhase = "Phase 1.5 (Active)"`; `"Detailed sensor and display hardware profile (Phase 2)"`; `"Fastboot integration in Phase 1.5 is strictly read-only plus reboot; partition writes remain disabled."` | Fastboot flashing (`IFastbootFlashClient`, Phase 5) and Bootloader Unlock (`IFastbootUnlockClient`, Phase 6) are now active in Firmware/Unlock centers; `DeviceManagerModule` docstring/notes still read as Phase 1.5-only. |
| `src/DroidForge.Application/Services/DiagnosticsService.cs:58` | `// 2. Fastboot host engine check (active in Phase 1.5)` | Minor historical phase comment. |
| `src/DroidForge.Modules/{Dashboard,OperationHistory,ConnectionCenter,FileManager,AppManager}/*.cs` | `RoadmapPhase` values mix `"Phase 1 (Active)"`, `"Phase 1.5 (Active)"`, `"Milestone 2B — Complete"`, `"Milestone 2C — Application Manager"` | Historical phase labels across module descriptors (`AppManagerViewModel.cs:207` also cites `Milestone 2C`). |

#### C. Stale Docs in `docs/architecture/overview.md` (and Related Architecture Docs)
- `docs/architecture/overview.md:3`: States `**DroidForge 2.0**` instead of current `3.0.0` (or version-agnostic / `4.0.0` in Phase 4).
- `docs/architecture/overview.md:18`:
  - Claims `SQLite DatabaseMigrator v2` — `DatabaseMigrator.LatestVersion` is **`3`** (`src/DroidForge.Infrastructure/Database/DatabaseMigrator.cs:11`), adding `firmware_packages`, `firmware_history`, and `undo_records` (`lines 115-177`).
  - Lists `WindowsUsbMonitor`, `LinuxUsbMonitor`, `PollingFallbackUsbMonitor` — omits **`MacOsIokitUsbMonitor`** (`src/DroidForge.Infrastructure/Usb/MacOsIokitUsbMonitor.cs:15`).
  - Omits active Phase 3–9 / v3.0 infrastructure & application components (`AdbPackageClient`, `AdbDiagnosticsClient`, `AdbRecoveryClient`, `FastbootFlashClient`, `FastbootUnlockClient`, `AdbCompanionRpcClient`, `AdbMirrorSessionClient`, `FfmpegToolManager`, `FfmpegPipeVideoDecoderFactory`, `SqliteBackupRepository`, `SqliteDiagnosticReportRepository`, `SqliteFirmwareRepository`, `SqliteUndoJournalRepository`, `AppManagerService`, `BackupService`, `RepairCenterService`, `FirmwareCenterService`, `RecoveryCenterService`, `UnlockCenterService`, `FleetExecutionService`, `PimSyncService`, `CleanMirrorService`, `DroidForge.Cli`).
- `docs/architecture/overview.md:15,17,19,20`: References Milestone 2B (`FileManagerService`, `TransferQueueService`) as current scope and omits `DroidForge.Cli` from the dependency graph (`lines 7-13`).
- Related stale docs outside `overview.md`:
  - `docs/architecture/file-manager.md:20,48`: cites `DatabaseMigrator v2` / `schema v2` (while `transfer_jobs` was added in v2, `DatabaseMigrator` is now v3).
  - `docs/device-support/platform-and-device-matrix.md:9,16,19-21`: still lists macOS `IOKit` and Phases 2–7 as `Planned (Not Yet Implemented)`.

---

### 2. Android Companion Gradle Wrapper vs. CI/Release Workflows

| Component | File & Line | Configured Version / Behavior |
|---|---|---|
| Wrapper properties | `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties:3` | `distributionUrl=https\://services.gradle.org/distributions/gradle-9.7.1-bin.zip` (`networkTimeout=10000`, `retries=0`, `validateDistributionUrl=true`) |
| Wrapper scripts | `android/DroidForgeCompanion/gradlew:1-248` (`100755`), `gradlew.bat:1-82` (`100644`), `gradle-wrapper.jar` (`47505` bytes) | Standard Gradle Wrapper (`org.gradle.wrapper.GradleWrapperMain`); executes distribution specified in `gradle-wrapper.properties`. |
| Android build plugins | `android/DroidForgeCompanion/build.gradle.kts:2-3` | `com.android.application` `8.7.3`, `org.jetbrains.kotlin.android` `2.0.21` (AGP 8.7.x targets Gradle 8.9–8.11.x). |
| CI workflow | `.github/workflows/ci.yml:57-62` | `gradle/actions/setup-gradle@v4` with `gradle-version: '8.10.2'`, runs `gradle -p android/DroidForgeCompanion testDebugUnitTest testReleaseUnitTest assembleDebug assembleRelease --no-daemon` (bypasses `./gradlew`). |
| Release workflow | `.github/workflows/release.yml:100-118` | `gradle/actions/setup-gradle@v4` with `gradle-version: '8.10.2'`, runs `gradle -p android/DroidForgeCompanion testReleaseUnitTest assembleRelease --no-daemon` (bypasses `./gradlew`). |
| Local cache | `$env:USERPROFILE\.gradle\wrapper\dists\` | **Both** `gradle-8.10.2-bin\a04bxjujx95o3nb99gddekhwo` (`gradle-core-8.10.2.jar`, `.ok` sentinel) **and** `gradle-9.7.1-bin\1w1c7tv4s851m17nbqdsro2tv` (`gradle-core-9.7.1.jar`, `.ok` sentinel) are already cached locally. |

**Standardization Plan (Offline/Cache-Safe):**
1. Change `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties:3` to `distributionUrl=https\://services.gradle.org/distributions/gradle-8.10.2-bin.zip`.
   - Local `./gradlew` / `gradlew.bat --offline` continues working immediately using the already-cached `gradle-8.10.2-bin` distribution (`a04bxjujx95o3nb99gddekhwo`).
2. In `.github/workflows/ci.yml:57-62` and `.github/workflows/release.yml:100-118`, either:
   - Keep `gradle/actions/setup-gradle@v4` (without overriding `gradle-version`, or keeping `gradle-version: '8.10.2'` for caching) and invoke `./gradlew -p android/DroidForgeCompanion ... --no-daemon` so CI tests the committed wrapper itself; or
   - Keep `gradle-version: '8.10.2'` so CI and wrapper are pinned to the exact same `8.10.2` version.
   - Note: `android/DroidForgeCompanion/gradlew` already has git mode `100755` (`git ls-files -s`), so Linux runners can execute `./gradlew` directly.

---

### 3. Audit of `.github/workflows/` and `scripts/`

#### A. GitHub Actions Workflows
- `.github/workflows/test.yml:1-26`:
  - Triggers: `push: branches: [ main, master ]`, `pull_request:`.
  - Uses `global-json-file: global.json` (`10.0.100`, `rollForward: latestFeature`).
  - Runs `restore` -> `build -c Release --no-restore` -> `test -c Release --no-build --verbosity minimal` across `[ubuntu-latest, windows-latest, macos-latest]`.
  - **Issue:** Duplicates `ci.yml`'s `test-matrix` job, references nonexistent `main` branch, and lacks `ci.yml`'s CLI smoke test + `build-android-companion` job.
- `.github/workflows/build-windows.yml`, `build-linux.yml`, `build-macos.yml` (24 lines each):
  - Triggers: `push: branches: [ main, master ]`, `pull_request:`, `workflow_dispatch:`.
  - Uses `global-json-file: global.json` and runs `dotnet publish src/DroidForge.Desktop/DroidForge.Desktop.csproj -c Release -r <rid> --self-contained false -o publish/<rid>`, uploading `droidforge-<rid>`.
  - **Issues:**
    1. Framework-dependent (`--self-contained false`) publish of Desktop only (omits `DroidForge.Cli`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `-p:Version`, and installer packaging from `scripts/package-*`).
    2. Artifact names (`droidforge-win-x64`, `droidforge-linux-x64`, `droidforge-osx-arm64`) collide with `release.yml:40,61,82`.
    3. Trigger on every `push`/`pull_request` alongside `test.yml` and `ci.yml`.
- `.github/workflows/ci.yml:1-62` & `.github/workflows/release.yml:1-131`:
  - Both use `actions/setup-dotnet@v4` with `dotnet-version: '10.0.x'` instead of `global-json-file: global.json` (inconsistent with `test.yml` and `build-*.yml`).
  - `ci.yml:6-7,10-11` triggers on `[master, v2.0]` (`v2.0` is a superseded branch).

#### B. Scripts in `scripts/`
1. **Untracked & gitignored (`!!.txt` via `.gitignore:2`)**:
   - `scripts/prompt_latest.txt` (33.7 KB): Uncommitted plain-text copy of tracked `scripts/prompt_latest.md`.
   - `scripts/round2_out.txt` (57.9 KB): Uncommitted output dump from `scripts/inspect_round2.py`.
2. **Tracked one-off research/probe scripts (commit `e86d498`)**:
   - `scripts/device_probe.py:3-4`: **Hardcodes personal Windows path** `C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools\adb.exe` **and personal device serial** `RF8NA0LLRJW`. Must be sanitized (use `shutil.which("adb")` / env/CLI args) or removed from tracked repo.
   - `scripts/verify_adb37_wire.py:3`: Hardcodes personal path `C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools\adb.exe`. Sanitize to `shutil.which("adb")` / env/CLI arg or remove.
   - `scripts/inspect_round2.py:15,27,38,48,59`: Hardcodes `D:\ADB_V2\...` external reference repo paths; obsolete competitive-analysis helper.
   - `scripts/run_proofs.py` (203 lines) & `scripts/prompt_latest.md` (1280 lines): Phase 2 feasibility proof & competitive intelligence prompt doc (no personal paths in `run_proofs.py`, though `prompt_latest.md` references `D:\ADB_V2\...`).
3. **Tracked build/packaging scripts**:
   - `scripts/bootstrap-dotnet.ps1` / `.sh`: Downloads official `dotnet-install` to install `.NET 10.0` into `.dotnet/`. Clean.
   - `scripts/build_exe.py`: Local Windows Desktop `.exe` publish/launch helper (clean, no personal paths).
   - `scripts/package-windows.ps1:5,11`, `scripts/package-linux.sh:32`, `scripts/package-macos.sh:5`: Currently default to `3.0.0` (must bump to `4.0.0` in Phase 4 / `REQ-08`; `ReleaseReadinessTests.cs:100-128` asserts CLI inclusion and LF endings).
4. **Tracked GSD validation/search scripts (commit `84df71e`)**:
   - `scripts/validate-{all,workflows,skills,agents,templates,encoding}.{ps1,sh}`, `search_repo.{ps1,sh}`, `setup_search.{ps1,sh}`.
   - `scripts/validate-all.ps1` passes completely (`27` workflows, `12` skills, `5` subagents, `24` templates, `10` scripts). Note `validate-workflows.{ps1:13,sh:14}` checks `.agent/workflows/*.md` (which exists alongside `.agents/{agents,skills}`).

## Patterns to Follow
- **Centralized version resolution:** Keep `Directory.Build.props` as the single source of truth for `.NET` version metadata, and ensure `App.axaml.cs`, `MainWindowViewModel.cs`, `app.manifest`, and `Info.plist.template` never silently fall back to obsolete `0.1.0` / `2.0.0` strings.
- **LF line endings & `ReleaseReadinessTests` parity:** Preserve LF line endings on `scripts/package-linux.sh`, `scripts/package-macos.sh`, and `android/DroidForgeCompanion/gradlew`.

## Anti-Patterns to Avoid
- **Do not edit `.resx` `<resheader name="version"><value>2.0</value></resheader>`**: That `2.0` is the Microsoft ResX schema version.
- **Do not break offline Gradle execution:** Switching `gradle-wrapper.properties` to `8.10.2` works offline locally because `gradle-8.10.2-bin` is already cached; do not pick an uncached patch version.
- **Do not commit personal paths or device serials:** Clean up `scripts/device_probe.py` and `scripts/verify_adb37_wire.py`.

## Dependencies Identified
| Package / Tool | Version | Purpose |
|---|---|---|
| Gradle Wrapper & CI | `8.10.2` | Matches AGP `8.7.3` + cached locally and in CI |
| .NET SDK (`global.json`) | `10.0.100` (`rollForward: latestFeature`) | Canonical SDK pin for all GitHub Actions workflows |

## Risks
- **Sandbox/offline Gradle runs:** Running `gradlew` without write access to `GRADLE_USER_HOME` fails on `.lck` file creation; developers/CI need writable `GRADLE_USER_HOME` (with `8.10.2` cached for offline builds).
- **Workflow consolidation:** Removing or changing `test.yml` / `build-*.yml` may affect any external branch-protection required-check names if configured on GitHub; verify branch protection rules or keep job/check names compatible when consolidating.

## Recommendations for Planning
1. Update `src/DroidForge.Desktop/App.axaml.cs:97`, `src/DroidForge.Desktop/ViewModels/MainWindowViewModel.cs:55`, `src/DroidForge.Desktop/app.manifest:3`, and `tools/packaging/macos/Info.plist.template:13,15` (`__VERSION__`).
2. Update `src/DroidForge.Infrastructure/Usb/UsbMonitorFactory.cs:7` (`PollingFallbackUsbMonitor` summary), `src/DroidForge.Modules/DeviceManager/DeviceManagerModule.cs:13,25,30` (and stale phase notes as appropriate), `docs/architecture/overview.md`, `docs/architecture/file-manager.md:20,48`, and `docs/device-support/platform-and-device-matrix.md`.
3. Align `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties:3` to `gradle-8.10.2-bin.zip` and use `./gradlew` (or unified `8.10.2` + `global.json`) in `.github/workflows/ci.yml` and `release.yml`.
4. Consolidate/align `.github/workflows/test.yml` and `build-{windows,linux,macos}.yml` with `ci.yml` (`global.json`, `master` branch), and sanitize/clean `scripts/device_probe.py`, `scripts/verify_adb37_wire.py`, `scripts/inspect_round2.py`, and untracked `scripts/*.txt` dumps.
