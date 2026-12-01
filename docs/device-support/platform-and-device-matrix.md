# OS Support, Driver Requirements & Known Limitations

## Host Operating System Matrix

| Capability | Windows 10 / 11 | macOS | Linux |
| :--- | :--- | :--- | :--- |
| Avalonia UI & Dark Workstation | Supported (Verified on Windows 11 24H2) | Supported via shared code (Not hardware-tested in Phase 1) | Supported via shared code (Not hardware-tested in Phase 1) |
| ADB Discovery & Enumeration | Supported (`.exe`, SDK, WinGet, PATH) | Supported (`~/Library/Android/sdk`, Homebrew, PATH) | Supported (`~/Android/Sdk`, `/usr/lib/android-sdk`, PATH) |
| USB Driver / Permissions | Requires OEM USB Driver or Google USB Driver | Native USB access (approve accessory prompt on Apple Silicon) | Requires `udev` rules (`android-udev-rules`) / `plugdev` |
| `usb:` Port Path in `adb devices -l` | Omitted by Google's Windows `adb.exe` (transport marked `USB (inferred)` in Advanced Mode) | Reported explicitly (`usb:...`) | Reported explicitly (`usb:...`) |

## Known Limitations in v0.1.0 (Phase 1)

1. **Polling-Based Device Discovery**: Phase 1 uses non-aggressive periodic `adb devices -l` polling (default 5s, configurable 2–300s, paused automatically if ADB is missing). Native OS USB hot-plug notifications (`WM_DEVICECHANGE` / WMI, `IOKit`, `libudev`) are scheduled for Phase 1.5.
2. **Fastboot Enumeration Deferred to Phase 1.5**: Phase 1 detects and validates the `fastboot` binary and version; bootloader transport enumeration and read-only `fastboot getvar` queries arrive in Phase 1.5.
3. **Android Scoped Storage & Privacy**: Modern Android restricts unprivileged ADB access to `/data/data` and certain hardware serial properties (`ro.serialno` often returns empty on Android 10+ unless privileged). DroidLab displays unavailable properties honestly as `"Unavailable"`.
4. **No Flashing or Unlocking in Phase 1**: Partition writes, firmware flashing, and bootloader unlocking are intentionally unimplemented in v0.1.0 per Phase 1 safety rules.
5. **Cross-Platform Verification**: Phase 1 compilation, automated tests, and live desktop startup were executed and verified on Windows (`Microsoft Windows NT 10.0.26100.0`). macOS and Linux builds are configured in GitHub Actions CI workflows and share 100% of managed code, but were not executed on physical macOS/Linux hosts during this session.
