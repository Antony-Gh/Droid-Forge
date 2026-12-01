# ADB, Fastboot & Wireless Debugging Protocol Integration

## Official Platform Tools Policy

DroidForge communicates with Android devices exclusively through official Google **Android SDK Platform-Tools** (`adb` and `fastboot`) executed via `SafeProcessRunner` (`ProcessStartInfo.ArgumentList`).

### Allowlisted ADB Operations (`IAdbClient`)

| Method | Exact ArgumentList | Purpose |
| :--- | :--- | :--- |
| `ListDevicesAsync` | `["devices", "-l"]` | Enumerate transports, states (`device`, `unauthorized`, `offline`, `recovery`, `sideload`, `bootloader`, `rescue`, `no permissions`), and attributes |
| `GetPropertiesAsync` | `["-s", serial, "shell", "getprop"]` | Read Android system build, hardware, slot, and lock properties |
| `GetBatteryAsync` | `["-s", serial, "shell", "dumpsys", "battery"]` | Read battery level, charging state, voltage, and temperature |
| `GetStorageAsync` | `["-s", serial, "shell", "df", "-k", "/data"]` | Read internal user data partition capacity and usage |
| `GetSharedStorageAsync` | `["-s", serial, "shell", "df", "-k", "/storage/emulated"]` (fallback `"/sdcard"`) | Read accessible shared storage capacity and usage |
| `GetUserDeviceNameAsync` | `["-s", serial, "shell", "settings", "get", "global", "device_name"]` | Read user-assigned device name |
| `GetKernelVersionAsync` | `["-s", serial, "shell", "uname", "-r"]` | Read Linux kernel version |
| `GetUptimeAsync` | `["-s", serial, "shell", "cat", "/proc/uptime"]` | Read kernel uptime in seconds |
| `RebootAsync` | `["-s", serial, "reboot", ...]` | Reboot into System, Recovery, Bootloader, or Sideload |
| `CheckMdnsAsync` | `["mdns", "check"]` | Verify host Wireless Debugging mDNS support |
| `ListMdnsServicesAsync` | `["mdns", "services"]` | Discover `_adb-tls-pairing._tcp` and `_adb-tls-connect._tcp` LAN services |
| `PairWirelessAsync` | `["pair", endpoint, pairingCode]` | Pair Android 11+ Wireless Debugging (ephemeral pairing code never logged or persisted) |
| `ConnectWirelessAsync` | `["connect", endpoint]` | Connect Wireless ADB endpoint (verifying `connected to` stdout to catch exit-code-0 refusals) |
| `DisconnectWirelessAsync` | `["disconnect", endpoint]` | Disconnect Wireless ADB endpoint |
| `StartServerAsync` / `KillServerAsync` | `["start-server"]` / `["kill-server"]` | Manage host ADB server daemon |

### Allowlisted Fastboot Operations (`IFastbootClient` — Phase 1.5)

| Method | Exact ArgumentList | Purpose |
| :--- | :--- | :--- |
| `ListDevicesAsync` | `["devices", "-l"]` | Enumerate Bootloader and userspace `fastbootd` devices (handling empty 0-device stdout and permission errors) |
| `GetBootloaderInfoAsync` | `["-s", serial, "getvar", "all"]` (with per-variable fallback) | Read-only inspection of `product`, `variant`, `version-bootloader`, `unlocked`, `secure`, `current-slot`, `slot-count`, `is-userspace`, `serialno` across `stderr`/`stdout` |
| `RebootAsync` | `["-s", serial, "reboot"]` / `["-s", serial, "reboot", "bootloader"]` | Reboot Fastboot device to System or Bootloader |

Partition flashing, erasing, and bootloader unlocking remain intentionally excluded until Phase 5/6.
