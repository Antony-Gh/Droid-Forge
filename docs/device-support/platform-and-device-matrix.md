# OS Support, Verification Matrix & Known Limitations

## Host Operating System Matrix

| Capability | Windows 10 / 11 | Linux | macOS |
| :--- | :--- | :--- | :--- |
| Avalonia UI & Dark Graphite Workstation | Implemented & Live-Verified (Win 11 `10.0.26100`) | Implemented (CI workflow; not physically run in session) | Implemented (CI workflow; not physically run in session) |
| ADB & Fastboot Discovery / Enumeration | Implemented & Live-Verified (`37.0.0` / `34.0.5`) | Implemented & Unit-Tested (`IPlatformEnvironment`) | Implemented & Unit-Tested (`IPlatformEnvironment`) |
| Native USB Hot-Plug Monitoring | Implemented & Live-Verified (`Win32 WM_DEVICECHANGE` + `HWND_MESSAGE`) | Implemented & Temp-Dir Tested (`/dev/bus/usb` `inotify` via `FileSystemWatcher`) | Planned (`PollingFallbackUsbMonitor` active; native `IOKit` planned) |
| Wireless ADB (`pair`, `connect`, `mdns`) | Implemented; `mdns check`/`services` verified against real `adb.exe` | Implemented (shared managed code) | Implemented (shared managed code) |
| Legacy DroidLab User Data Migration | Implemented & Automated-Test Verified | Implemented (shared `LegacyDataMigrator`) | Implemented (shared `LegacyDataMigrator`) |

## Feature Verification Status (Implemented vs. Tested vs. Planned)

1. **Implemented & Live-Verified on Windows 11 Host**:
   - Avalonia dark graphite workstation startup (`DroidForge.exe`), native `.ico` icon & vector emblem rendering, 12-section navigation, Normal/Advanced Mode switching, modal confirmation service, SQLite v1 migration, Serilog file logging (`droidforge-*.log`), Win32 `WM_DEVICECHANGE` native USB listener registration/teardown, and real `adb.exe` (`37.0.0`) / `fastboot.exe` (`37.0.0`) discovery, `devices -l`, `mdns check`, and `mdns services` execution.
2. **Implemented & Automated-Test Verified (Pending Physical Android Handset Validation)**:
   - Multi-device ADB + Fastboot hydration, `getprop` / `fastboot getvar` variable fallback, Battery/Storage/Kernel telemetry, Wireless `adb pair` / `adb connect` / `adb disconnect` end-to-end device attachment, confirmation-gated `adb`/`fastboot` reboots, and legacy `DroidLab` SQLite/settings/log copy-migration + fallback behavior. No physical Android phone was connected during this session, so handset-specific OEM behavior still requires validation on physical phones.
3. **Planned (Not Yet Implemented)**:
   - macOS native `IOKit` USB hot-plug notifications (currently uses periodic polling fallback).
   - Phase 2 File Manager & Application Manager, Phase 3 Backup & Restore, Phase 4 Repair Center, Phase 5 Firmware Center, Phase 6 Recovery & Unlock Centers, and Phase 7 signed OS installers.
