# OS Support, Verification Matrix & Known Limitations

## Host Operating System Matrix

| Capability | Windows 10 / 11 | Linux | macOS |
| :--- | :--- | :--- | :--- |
| Avalonia UI & Workstation Themes (Dark/Light/System) | Implemented & Live-Verified (Win 11 `10.0.26100`) | Implemented (CI workflow; pending physical desktop UAT) | Implemented (CI workflow; pending physical macOS UAT) |
| ADB & Fastboot Discovery / Enumeration | Implemented & Live-Verified (`37.0.0` / `34.0.5`) | Implemented & Unit-Tested (`IPlatformService`) | Implemented & Unit-Tested (`IPlatformService`) |
| Native USB Hot-Plug Monitoring | Implemented & Live-Verified (`Win32 WM_DEVICECHANGE` + `HWND_MESSAGE`) | Implemented & Unit-Tested (`AF_NETLINK` + `/dev/bus/usb` `inotify` via `FileSystemWatcher`) | Implemented & Unit-Tested (`MacOsIokitUsbMonitor` via IOKit `IOUSBHostDevice`/`IOUSBDevice` notifications with polling fallback) |
| Wireless ADB (`pair`, `connect`, `mdns`, QR) | Implemented; `mdns check`/`services` verified against real `adb.exe` | Implemented (shared managed code; pending Linux host UAT) | Implemented (shared managed code; pending macOS host UAT) |
| Embedded Mirroring (`DFCP/1` + opt-in LGPL-2.1 FFmpeg) | Implemented & Automated-Test Verified (`AdbMirrorSessionClient`, `FfmpegPipeVideoDecoder`) | Implemented & Automated-Test Verified (pending physical handset UAT) | Implemented & Automated-Test Verified (pending physical handset UAT) |
| Legacy DroidLab User Data Migration | Implemented & Automated-Test Verified | Implemented (shared `LegacyDataMigrator`) | Implemented (shared `LegacyDataMigrator`) |

## Feature Verification Status (Implemented vs. Automated-Tested vs. Pending Hardware UAT)

1. **Implemented & Live-Verified on Windows 11 Host**:
   - Avalonia workstation startup (`DroidForge.exe`, Dark/Light/System themes), native `.ico` icon & vector emblem rendering, 12-section navigation, `Ctrl+K` Global Command Palette, Normal/Advanced Mode switching, modal confirmation service, SQLite v3 migrations (`DatabaseMigrator` v3: `001_InitialFoundation`, `002_TransferQueueIntegrityAndPolicies`, `003_UndoJournal`), Serilog file logging (`DeferredFileLogSink` -> `droidforge-*.log`), Win32 `WM_DEVICECHANGE` native USB listener registration/teardown, real `adb.exe` / `fastboot.exe` discovery, and Samsung Galaxy S20 FE (`SM-G780F`, Android 13) File Manager physical validation (Gate 3.3).
2. **Implemented & Automated-Test Verified (`v3.0.0` Scope)**:
   - **Core & Infrastructure**: Multi-device ADB (`AdbDaemonTransport`, `AdbDeviceTracker`) + Fastboot (`FastbootClient`, `FastbootFlashClient`, `FastbootUnlockClient`) hydration, `LinuxUsbMonitor` (`AF_NETLINK` + `inotify`), `MacOsIokitUsbMonitor` (`IOKit` + polling fallback, lifecycle/stop verified in `Phase15InfrastructureTests`), `PlatformToolsDownloader`, `FfmpegToolManager`, and `FfmpegPipeVideoDecoder`.
   - **Modules (Phases 1–7)**: Device Manager, Connection Center (Wireless QR pairing + USB-to-Wi-Fi bridge), File Manager & Transfer Queue, Application Manager (`LocalApkInspector`, split/bundle staging, OEM debloater catalogs), Backup & Restore (`PimSyncService` + SHA-256 manifests), Repair Center (live Logcat ring buffer + redacted diagnostic exports), Firmware Center (11-point compatibility validator + audited flashing), Recovery & Bootloader Unlock Centers (`adb sideload`, audited `fastboot flashing unlock`), Logs & History (`undo_records` rollback), and Settings (`.resx` startup localization packs).
   - **Automation & Companion**: `DroidForge.Cli` (`droidforge-cli` headless commands with `--json` output and deterministic exit codes) and `android/DroidForgeCompanion` (`CompanionForegroundService`, `CompanionDataExporter`, `MirrorServerMain`, `DFCP/1` mutual HMAC-SHA256 framing, Debug + R8 Release Gradle builds & JUnit tests).
3. **Pending Physical Hardware & Cross-Host UAT**:
   - Interactive physical-host validation on macOS (including live `MacOsIokitUsbMonitor` IOKit hardware attach/detach verification) and Linux desktop hosts.
   - End-to-end physical Android 10–15 handset testing across OEMs for `DroidForgeCompanion` (`DFCP/1` PIM/Backup acceleration + `MirrorServerMain` H.264/H.265 embedded mirroring), Wireless QR pairing, and Fastboot Firmware/Unlock hardware flows.
4. **Future `v4.0.0` Roadmap (Not Yet Implemented)**:
   - Opt-in Android 10+ `DFCP/1` audio forwarding (`MEDIA_KIND_AUDIO`) with host PCM playback, live reactive language switching without restart across all 12 views (including Arabic RTL layout flow), and `v4.0.0` release hardening.
