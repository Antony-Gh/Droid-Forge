# Phase 4 Research — Verification, Security Audit & `v4.0.0` Release Readiness

**Mode:** `research` | **Phase:** `4` | **Discovery Level:** `1`  
**Scope:** `REQ-07`, `REQ-08` (`.gsd/REQUIREMENTS.md:11-12`, `.gsd/ROADMAP.md:29-32`)

---

## 1. Complete `3.0.0` Inventory & `v4.0.0` Promotion Matrix (`REQ-08`)

Repository-wide `git grep -n "3\.0\.0"` (excluding `.gsd/`) plus `app.manifest` and Android `versionCode` inspection identified every file requiring promotion or review for `v4.0.0`.

### 1.1 Build, Application Metadata & Android Companion

| File | Current Line(s) | Current Value | Target `v4.0.0` Value | Action / Notes |
|---|---|---|---|---|
| `Directory.Build.props` | `13-16` | `<Version>3.0.0</Version>`, `<AssemblyVersion>3.0.0.0</AssemblyVersion>`, `<FileVersion>3.0.0.0</FileVersion>`, `<InformationalVersion>3.0.0</InformationalVersion>` | `4.0.0` / `4.0.0.0` | Shared MSBuild version source for all 14 `.NET 10` projects. |
| `src/DroidForge.Desktop/AppVersionResolver.cs` | `8` | `internal const string FallbackVersion = "3.0.0";` | `"4.0.0"` | Consumed by `App.axaml.cs:102` and `MainWindowViewModel.cs:51`. |
| `src/DroidForge.Desktop/app.manifest` | `3` | `<assemblyIdentity version="3.0.0.0" name="DroidForge.Desktop"/>` | `version="4.0.0.0"` | Windows assembly manifest identity. |
| `android/DroidForgeCompanion/app/build.gradle.kts` | `14-15` | `versionCode = 2`, `versionName = "3.0.0"` | `versionCode = 3`, `versionName = "4.0.0"` | Required by `REQ-08` (`.gsd/REQUIREMENTS.md:12`). |
| `android/DroidForgeCompanion/app/src/main/kotlin/com/droidforge/companion/data/CompanionDataExporter.kt` | `48-49` | `var versionName = "3.0.0"`, `var versionCode = 2L` | `versionName = "4.0.0"`, `versionCode = 3L` | Fallback metadata when `PackageManager.NameNotFoundException` occurs (`CompanionDataExporter.kt:50-55`). |

### 1.2 Packaging Scripts, Templates & CI Workflows

| File | Current Line(s) | Current Value | Target `v4.0.0` Value | Action / Notes |
|---|---|---|---|---|
| `scripts/package-windows.ps1` | `5, 11` | `-Version 3.0.0`, `[string]$Version = "3.0.0"` | `4.0.0` | Default version and `.EXAMPLE` comment. |
| `scripts/package-linux.sh` | `32` | `VERSION="${2:-3.0.0}"` | `VERSION="${2:-4.0.0}"` | Preserve LF line endings (`ReleaseReadinessTests.cs:112`). |
| `scripts/package-macos.sh` | `5` | `VERSION="${2:-3.0.0}"` | `VERSION="${2:-4.0.0}"` | Preserve LF line endings (`ReleaseReadinessTests.cs:130`). |
| `.github/workflows/release.yml` | `10, 12` | `description: 'Release semantic version (e.g. 3.0.0)'`, `default: '3.0.0'` | `'4.0.0'` | Keep `package-android-companion:`, `testReleaseUnitTest assembleRelease`, and `DROIDFORGE_ANDROID_KEYSTORE_BASE64` substrings intact (`ReleaseReadinessTests.cs:150-152`). |
| `tools/packaging/README.md` | `3` | `(currently targeting \`3.0.0\` via \`Directory.Build.props\` and release tag inputs)` | `4.0.0` | Avoid introducing `1.0.0` (`ReleaseReadinessTests.cs:210`). |
| `tools/packaging/windows/Package.wxs` | `4-5` | `Version="$(var.ProductVersion)"`, `UpgradeCode="{8F2E7D14-3B6A-4E21-9D4C-1A8B7E6F5023}"` | **No edit** | Templated via `-d "ProductVersion=$MsiVersion"` (`package-windows.ps1:124`). **Never change `UpgradeCode`.** |
| `tools/packaging/windows/AppxManifest.xml.template` | `8` | `Version="__VERSION__.0"` | **No edit** | Templated placeholder (`__VERSION__.0` -> `4.0.0.0`). |
| `tools/packaging/linux/DEBIAN/control.template` | `2` | `Version: __VERSION__` | **No edit** | Templated placeholder; preserve LF endings (`ReleaseReadinessTests.cs:96`). |
| `tools/packaging/macos/Info.plist.template` | `13, 15` | `<string>__VERSION__</string>` | **No edit** | Templated placeholder; preserve LF endings (`ReleaseReadinessTests.cs:184`). |
| `tools/packaging/linux/droidforge.desktop` | `3` | `Version=1.0` | **No edit** | Freedesktop Desktop Entry specification version (`1.0`), not app version. |

### 1.3 Documentation (`README.md`, `CHANGELOG.md`, `docs/`)

| File | Current Line(s) | Current Value / State | Target `v4.0.0` Action |
|---|---|---|---|
| `CHANGELOG.md` | `5-17` | Top entry is `## [3.0.0] — 2026-12-15` | Retain `[3.0.0]` history; add new top `## [4.0.0]` entry covering Phases 1–4 (`REQ-01`–`REQ-08`). |
| `README.md` | `15, 20-23` | `Implemented Capabilities (\`v3.0.0\` on \`master\`...)` | Promote heading/capability notes to `v4.0.0` (add `MEDIA_KIND_AUDIO` DFCP/1 audio forwarding, live reactive 5-culture `.resx` + Arabic RTL UI, UI/UX polish, and Companion `versionCode = 3` / `4.0.0`). |
| `docs/architecture/overview.md` | `3, 19-26` | `(\`v3.0.0\` layered architecture prior to \`v4.0.0\` enhancements)` | Update to `v4.0.0` architecture; add `IMirrorAudioDecoder`/`IMirrorAudioSink`, `FfmpegPipeAudioDecoder`/audio sinks, `LocalizationService`/`LocalizeExtension`. **Must preserve** `DatabaseMigrator`, `v3`, `MacOsIokitUsbMonitor`, `DroidForge.Cli`, `DroidForgeCompanion` (`Phase1BaselineTests.cs:44-47`). |
| `docs/device-support/platform-and-device-matrix.md` | `18, 25-26` | `Implemented & Automated-Test Verified (\`v3.0.0\` Scope)` and `Future \`v4.0.0\` Roadmap (Not Yet Implemented)` | Promote `v3.0.0` -> `v4.0.0 Scope`, move DFCP/1 audio forwarding + reactive `.resx`/RTL localization to implemented/automated-tested, and link the Phase 4 physical checklist. |
| `docs/release/packaging-and-phase2-plan.md` | `7, 24, 35` | `Version: 3.0.0`, `Phases 1–9 & \`v3.0.0\`` | Promote `Version: 4.0.0` and add `v4.0.0` milestone entry while retaining `v3.0.0` history. |

### 1.4 Automated Tests Referencing `3.0.0`

| File | Current Line(s) | Current Assertion / Fixture | Target `v4.0.0` Action |
|---|---|---|---|
| `tests/DroidForge.Desktop.Tests/HeadlessDesktopUiTests.cs` | `89` | `Assert.StartsWith("3.0.0", mainVm.AppVersion, StringComparison.Ordinal);` | Update to `"4.0.0"`. |
| `tests/DroidForge.Desktop.Tests/ReleaseReadinessTests.cs` | `134-210` | `SolutionVersionMetadataAndChangelog_MatchVersion300`, `3.0.0` / `3.0.0.0` assertions | Rename/update to `4.0.0` / `4.0.0.0` / `versionCode = 3` and expand packaging assertions (Section 2.3). |
| `tests/DroidForge.Application.Tests/BackupServiceTests.cs` | `375` | Mock `CompanionCapabilities(..., VersionName: "3.0.0", VersionCode: 2, ...)` | Optional fixture alignment (`"4.0.0"`, `3`), non-blocking. |
| `tests/DroidForge.Desktop.Tests/OptionCManagementUiTests.cs` | `50, 261` | Mock `LocalApkInspection`/`CompanionVerificationResult` `VersionName = "3.0.0"` | Optional fixture alignment (`"4.0.0"`, `VersionCode = 3`), non-blocking. |
| `tests/DroidForge.Desktop.Tests/Phase1BaselineTests.cs` | `44` | Asserts `"v3"` for `DatabaseMigrator` v3 in `overview.md` | **Do not change** (`DatabaseMigrator.LatestVersion` remains `3`). |

---

## 2. Phases 1–3 Audit: Security, Redaction & Test Gaps (`REQ-07`)

### 2.1 Security, Compliance & Process/Token Hygiene (`ADR-003`, `ADR-008`, `ADR-009`)

Verified directly across Phases 1–3 implementations:
- **`ADR-003` (No bundled native codecs/copyleft NuGet packages):** `Directory.Build.props`, `Directory.Packages.props`, and `android/DroidForgeCompanion/app/src/main/AndroidManifest.xml` remain clean (`CAPTURE_AUDIO_OUTPUT` is not declared in `AndroidManifest.xml:4-16`; `FfmpegPipeAudioDecoder` uses only the user-verified on-demand FFmpeg binary; `MirrorAudioSinkTests.cs:298` verifies zero `unsafe` or unmanaged pointer signatures across all host audio sinks).
- **`ADR-008` (Process Execution Hygiene):**
  - `AdbMirrorSessionClient.OpenSessionAsync` (`src/DroidForge.Infrastructure/Mirror/AdbMirrorSessionClient.cs:39-120`) validates `baseApkPath` (`RemotePath.TryCreate` + `.apk`), allowlists `VideoCodec` (`h264`|`h265`) and `AudioCodec` (`aac`|`opus`), clamps numeric bounds, and passes args strictly via `ProcessRequest.Arguments` (`ArgumentList`).
  - `FfmpegPipeAudioDecoder.StartAsync` (`src/DroidForge.Infrastructure/Mirror/FfmpegPipeAudioDecoder.cs:85-171`) enforces `Path.IsPathFullyQualified`, `UseShellExecute = false`, `psi.ArgumentList`, and tracks via `ChildProcessRegistry` (`killEntireProcessTree: true`).
  - `LinuxAudioSink` (`src/DroidForge.Infrastructure/Mirror/LinuxAudioSink.cs:29-34, 75-93`) allowlists only `/usr/bin/pw-cat`, `/usr/bin/pacat`, `/usr/bin/aplay` via `ArgumentList` and tracks via `ChildProcessRegistry`.
- **`ADR-009` (Token & Socket Hygiene):** `CompanionToken` is passed exclusively via `StandardInputText = token.ExposeSecret() + "\n"` (`AdbMirrorSessionClient.cs:112`), never in `Arguments` or `LogDescription`.

#### Hygiene / Redaction Findings to Address in Phase 4

1. **Unmasked Device Serial Logging in DFCP/1 & Mirror Transport:**
   - `src/DroidForge.Infrastructure/Mirror/AdbMirrorSessionClient.cs:118` logs `_logger.LogDebug("MirrorServer [{Serial}]: {Line}", serial.Value, line)` (raw serial + raw stderr line).
   - `src/DroidForge.Infrastructure/Mirror/AdbMirrorSessionClient.cs:169` logs `_logger.LogWarning(ex, "Mirroring DFCP session setup failed for {Serial} on port {Port}.", serial.Value, localPort)`.
   - `src/DroidForge.Infrastructure/Companion/AdbCompanionRpcClient.cs:102` and `src/DroidForge.Infrastructure/Companion/DfcpSessionAuthenticator.cs:291` also pass raw `serial.Value` into structured logs (whereas `OperationEngine.cs:174`, `DeviceRegistryService.cs:214`, `TransferQueueService.cs:709` consistently use `SerialMasker.Mask(...)`).
   - `src/DroidForge.Application/Services/CleanMirrorService.cs:923` emits `SessionEnded` with raw `endedSerial` (`$"Ended clean-room mirroring for {endedSerial}."`), which `DeviceManagerViewModel.cs:1464` surfaces directly to `EmbeddedMirrorStatusText` even when `WorkspaceContext.MaskSerialNumbers` is enabled.
2. **Unsanitized Host Path / Exception Messages in Audio Decoder & Sinks:**
   - `FfmpegPipeAudioDecoder.cs:184` logs raw FFmpeg `stderr` without `LogSanitizer.Sanitize(...)`, and lines `158, 271, 275` return raw `ex.Message` (which can include host file paths).
   - `LinuxAudioSink.cs:252, 256` and `AdbMirrorSessionClient.cs:180` return raw `ex.Message` without `LogSanitizer.Sanitize(...)` (unlike `AdbClient.cs`, `AdbSyncClient.cs`, and `CliCommandDispatcher.cs:747`).

### 2.2 Audio Pipeline Test Gaps (`REQ-07`)

Existing coverage verified: `CompanionProtocolTests` (7 tests), `AdbMirrorSessionClientTests` (4 tests), `FfmpegPipeAudioDecoderTests` (14 tests — already covers invalid/relative/nul paths, unavailable/unsupported configs, `ReadPcmStreamAsync` 4-byte framing, cancellation, and `DisposeAsync`), `MirrorAudioSinkTests` (21 tests), `CleanMirrorServiceTests` (4 tests), `DeviceManagerAudioTests` (2 tests), Kotlin `CompanionProtocolTest` (6 tests) + `MirrorServerMainTest` (7 tests).

**Remaining Deterministic Test Gaps:**
1. **`CleanMirrorServiceTests.cs` (`DroidForge.Application.Tests`):**
   - `IncludeAudio: false` (`--no-audio`): Verify `CleanMirrorService` neither opens `IMirrorAudioDecoder`/`IMirrorAudioSink` nor feeds audio packets even if an unexpected `MirrorMediaKind.Audio` packet arrives (`_audioSessionEnabled == false`).
   - **Live unmute after mute + volume clamping:** `CleanMirrorServiceTests.cs:165-172` tests `SetAudioMuted(true)` but does not test `SetAudioMuted(false)` resuming PCM writes to `IMirrorAudioSink`, nor `SetAudioVolume` clamping (`-0.5f` -> `0.0f`, `1.5f` -> `1.0f`, `float.NaN` -> `0.0f`) and `0.0f` zeroed samples.
   - **Mid-stream decoder failure & malformed `AudioStreamConfig`:** No test verifies that malformed `ConfigPacket` JSON or `FeedEncodedPacketAsync` failure mid-stream triggers non-fatal degradation (`MirrorAudioState.Unavailable`) while video frames continue arriving.
2. **`AdbMirrorSessionClientTests.cs` (`DroidForge.Infrastructure.Tests`):**
   - Verify `AudioCodec = "opus"` passes `--audio-codec=opus`, null/whitespace `AudioCodec` defaults to `--audio-codec=aac`, and stderr/failure logs mask `serial` via `SerialMasker` and never leak `CompanionToken`.
3. **`DeviceManagerAudioTests.cs` (`DroidForge.Desktop.Tests`):**
   - Verify changing `ScrcpyDisableAudio` while `IsEmbeddedMirrorActive == true` does **not** clobber live `EmbeddedAudioStatusText` (`DeviceManagerViewModel.cs:375`), and verify out-of-range `EmbeddedAudioVolume` values clamp cleanly to `[0.0f, 1.0f]`.
4. **Android JVM (`MirrorServerMainTest.kt` / `CompanionDataExporterTest`):**
   - Verify `MirrorOptions.parse` behavior for `--audio-codec=opus` (normalizes to `aac` in `MirrorServerMain.kt:527-534`) and non-default `CompanionProtocol.encodeAudioConfigJson` parameters.

### 2.3 ResX, RTL & Live Localization Edge-Case Gaps (`REQ-07`)

Existing coverage verified: `Phase3LocalizationAndUiTests.cs` (`4/4` tests: 5-culture key parity & non-empty values, 902 `{loc:Localize}` XAML keys resolving via `ResourceManager`, live `en`->`es`->`ar`->`fr`->`de`->`ar` switching + `DeviceManagerView`/`ConnectionCenterView`/`FileManagerView` `LeftToRight` pinning, and Light-theme `Button.danger` / audio controls) and `Phase9DesktopViewModelTests.cs:540`.

**Remaining Edge-Case Test Gaps:**
1. **Format Placeholder Parity (`{0}`, `{1}`, ...):** `Phase3LocalizationAndUiTests.AllResxFiles_HaveIdenticalNonEmptyKeySets_AndPreserveTestAssertedStrings` (`Phase3LocalizationAndUiTests.cs:77-132`) does **not** assert `{0}`/`{1}` placeholder parity across `Strings.{,es.,fr.,de.,ar.}resx` (this was only run as an ad-hoc script in Phase 3 verification).
2. **`Strings.cs` Static Properties & `ModuleCatalog` 5-Culture Resolution:** No automated test iterates all 12 `ModuleCatalog.All` items (`GetModuleTitle`/`GetModuleShortTitle`/`GetModuleSubtitle`) and all strongly-typed `Strings.*` properties across `en`, `es`, `fr`, `de`, `ar`.
3. **Live Refresh of C#-Cached ViewModel Collections & `ar -> en / ""` RTL Revert:**
   - No automated test asserts that `SettingsViewModel.AvailableUiLanguages[0].DisplayName` (`SettingsLanguageSystemDefault`), `MainWindowViewModel.NavigationItems` (`Title`, `GroupHeader`, `StatusBadge`), and `ModalConfirmationService` (`ConfirmationRiskFormat`) update live on `LanguageChanged`.
   - `Phase3LocalizationAndUiTests.cs:255-329` ends in `ar` RTL (`finally` resets `Strings.ApplyLanguage(null)` without testing UI-level switch back from `ar` to `""` System Default / `en` restoring `FlowDirection.LeftToRight`).
4. **RTL `LeftToRight` Pinning Coverage on Additional Views:** `MainWindow` brand medallion (`MainWindow.axaml:81`), `SettingsView` brand medallion & `.mono` paths (`SettingsView.axaml`), and `RepairCenterView` / `LogsHistoryView` `.mono` surfaces are not yet asserted alongside `DeviceManagerView`/`ConnectionCenterView`/`FileManagerView`.

### 2.4 Packaging Template & Version Assertion Gaps (`ReleaseReadinessTests.cs`)

`ReleaseReadinessTests.Phase7PackagingTemplatesAndScripts_ExistAndAreValidXml` (`ReleaseReadinessTests.cs:24-64`) only verifies file existence and raw `XDocument.Load`, and `SolutionVersionMetadataAndChangelog_MatchVersion300` (`ReleaseReadinessTests.cs:134-153`) checks `3.0.0` in `Directory.Build.props`, `CHANGELOG.md`, and `build.gradle.kts`. Missing assertions to add for `v4.0.0`:
- `tools/packaging/windows/Package.wxs`: Assert `Package/@Version == "$(var.ProductVersion)"` and `Package/@UpgradeCode == "{8F2E7D14-3B6A-4E21-9D4C-1A8B7E6F5023}"`.
- `tools/packaging/windows/AppxManifest.xml.template`: Assert `Identity/@Version == "__VERSION__.0"`, and after replacing `__VERSION__` with `"4.0.0"`, parse XML and assert `Identity/@Version == "4.0.0.0"`.
- `tools/packaging/linux/DEBIAN/control.template`: Assert `Version: __VERSION__` and substituted `Version: 4.0.0` (plus `resolve_deb_version` check in `package-linux.sh` and `VERSION="${2:-4.0.0}"`).
- `tools/packaging/macos/Info.plist.template`: Update substituted version assertion from `"3.0.0"` to `"4.0.0"` (`ReleaseReadinessTests.cs:198-205`).
- `scripts/package-windows.ps1`, `scripts/package-macos.sh`, `.github/workflows/release.yml`, `CompanionDataExporter.kt`, `build.gradle.kts`: Assert `"4.0.0"` defaults and `versionCode = 3` / `3L`.

---

## 3. Existing Release & UAT Documentation Inspection (`REQ-08`)

Inspected all files in `docs/release/`, `docs/device-support/`, and Phase 2/3 verification reports:

1. **`docs/release/ga-release-checklist.md` (163 lines):** Written for `v1.0.0` (`1.0.0-rc.1 -> 1.0.0`) with three OS packaging tracks (macOS signing/notarization, Linux `.deb` clean VM + `udev`, Windows Authenticode + clean VM) and explicit qualification boundaries (only `SM-G780F` Android 13 was physically tested; Fastboot/Unlock remained unqualified). Contains **zero** coverage of `DroidForgeCompanion`, `DFCP/1`, `MEDIA_KIND_AUDIO`, R8 Release APK, or reactive `.resx`/RTL UI checks.
2. **`docs/release/rc1-security-audit.md` (71 lines):** Documents the 6 `1.0.0-rc.1` security hardenings, Track A (`PhysicalRc1QualificationTests` on `SM-G780F` Android 13), and Track B (Windows WiX v5 MSI lifecycle). Establishes the repo's evidence-first convention (exact commands, pass/fail criteria, honest hardware scope boundaries).
3. **`docs/release/packaging-and-phase2-plan.md` (35 lines):** Currently at `Version: 3.0.0`; summarizes packaging architecture and milestones.
4. **`docs/device-support/platform-and-device-matrix.md` (26 lines):** Explicitly lists pending physical UAT items (`MacOsIokitUsbMonitor`, Linux desktop UAT, Android 10–15 `DroidForgeCompanion` / `DFCP/1` / `MirrorServerMain`).
5. **Phase 2 & 3 `VERIFICATION.md` UAT Notes:**
   - `.gsd/phases/2/VERIFICATION.md:147-153` flags: (1) Physical Android 10–15 (`API 29–35`) `REMOTE_SUBMIX` AAC-LC ADTS audio capture & OEM `CAPTURE_AUDIO_OUTPUT` denial fallback; (2) Cross-host `MacOsAudioQueueAudioSink` (`AudioToolbox.framework`) & `LinuxAudioSink` (`libpulse-simple.so.0` / `pw-cat` / `pacat` / `aplay`) live playback.
   - `.gsd/phases/3/VERIFICATION.md:147-152` flags: (1) `920x600` narrow-window visual inspection in German (`de`) and Arabic (`ar` RTL); (2) Dark vs Light theme visual inspection (`Button.danger`, `FileManagerView`, `DeviceManagerView` embedded audio controls).

### Actionable Physical-Device Verification Checklist Structure for Phase 4 (`REQ-08`)

Because `docs/release/ga-release-checklist.md` is a historical `v1.0.0` runbook, Phase 4 should create a dedicated **`docs/release/v4.0.0-physical-verification-checklist.md`** (and link it from `README.md` and `docs/device-support/platform-and-device-matrix.md`) organized into 5 verifiable sign-off gates with exact pre-conditions, commands, expected outcomes, and pass/fail checkboxes:
1. **Gate 1 — R8 Release Companion APK (`DroidForgeCompanion-4.0.0-release.apk`, `versionCode = 3`):** Install R8-minified APK (`adb install`), verify `MainActivity` displays `4.0.0` (`versionCode=3`) + X.509 SHA-256, pin signer in Connection Center / Settings, confirm `CompanionForegroundService` starts cleanly with R8 enabled, and verify `MirrorServerMain.main` executes via `app_process` without `ClassNotFoundException`/`NoSuchMethodException`.
2. **Gate 2 — `DFCP/1` Embedded Mirroring & Acceleration (`ADR-009`):** Verify H.264 & H.265 `app_process` video stream, touch/keyboard/scroll/power/clipboard injection (`IClipboard`), `PimSyncService` + `BackupService` DFCP/1 acceleration vs automatic ADB fallback when companion is unpinned/stopped.
3. **Gate 3 — Android 10–15 (`API 29–35`) `REMOTE_SUBMIX` Audio Forwarding (`REQ-03`):** Test on AOSP/Pixel and at least one OEM ROM (e.g., Samsung One UI / Xiaomi) across Android 10–15:
   - With opt-in audio enabled (`IncludeAudio = true`) + LGPL-2.1 FFmpeg installed: confirm `EmbeddedAudioStatusChip` transitions to active, audible 48 kHz stereo playback occurs, mute/unmute & volume slider (`0%`–`100%`) respond live, and `--no-audio` suppresses audio capture.
   - On OEM ROMs or Android < 10 denying `CAPTURE_AUDIO_OUTPUT` / `REMOTE_SUBMIX`: confirm non-fatal fallback (`Unavailable` status chip) with uninterrupted video mirroring and zero crash/hang.
4. **Gate 4 — Cross-Host Audio Playback & Installer/USB Lifecycle (`REQ-04`, `REQ-08`):**
   - **Windows 10/11:** `WindowsWaveOutAudioSink` playback + `package-windows.ps1` `.zip`/`.msi` upgrade from `3.0.0` -> `4.0.0` (`MajorUpgrade`, user AppData preserved).
   - **Linux (Ubuntu 22.04/24.04 / Debian 12):** `LinuxAudioSink` (`libpulse-simple.so.0` under PipeWire/PulseAudio + `pw-cat`/`pacat`/`aplay` fallback), `AF_NETLINK` USB hotplug, `.deb` install/upgrade/remove.
   - **macOS (Apple Silicon/Intel):** `MacOsAudioQueueAudioSink` (`AudioToolbox.framework`), `MacOsIokitUsbMonitor` physical attach/detach, `.app`/`.dmg` launch.
5. **Gate 5 — Live Localization, Arabic RTL & Visual Polish (`REQ-05`, `REQ-06`):** Live switching across `en`/`es`/`fr`/`de`/`ar` without restart, Arabic `RightToLeft` shell + `LeftToRight` pinned mirror viewport/QR/paths, `920x600` narrow window check, and Dark/Light theme contrast check.

---

## 4. Unknowns & Environment Boundaries

1. **Physical Hardware & Non-Windows Hosts:** Live `REMOTE_SUBMIX` capture on physical Android 10–15 handsets, `MacOsAudioQueueAudioSink` / `MacOsIokitUsbMonitor` on macOS, and `LinuxAudioSink` on Linux desktop cannot be executed inside the local Windows workspace; Phase 4 delivers automated verification + the actionable physical checklist (`docs/release/v4.0.0-physical-verification-checklist.md`) with clear qualification boundaries.
2. **Release Signing Credentials & Remote CI:** Android release keystore (`DROIDFORGE_ANDROID_KEYSTORE*`), Windows Authenticode cert, and Apple Developer ID / notary credentials are GitHub Secrets / maintainer-local only; Gradle builds locally with debug-fallback signing when unset (`app/build.gradle.kts:42`).
3. **Interactive Git Commit Signing:** `commit.gpgsign = true` requires interactive user passphrase input, so Phase 4 verification remains working-tree verified unless signed by the user.
