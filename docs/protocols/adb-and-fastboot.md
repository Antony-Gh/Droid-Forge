# ADB & Fastboot Protocol Integration

## Official Platform Tools Policy

DroidLab communicates with Android devices primarily through official Google **Android SDK Platform-Tools** (`adb` and `fastboot`).

### Phase 1 Allowlisted ADB Operations (`IAdbClient`)

DroidLab does **not** expose raw shell interpolation. Only verified, structured commands are executed via `ProcessStartInfo.ArgumentList`:

| Method | Exact ArgumentList | Purpose |
| :--- | :--- | :--- |
| `ListDevicesAsync` | `["devices", "-l"]` | Enumerate transports, states, and USB/product/model attributes |
| `GetPropertiesAsync` | `["-s", serial, "shell", "getprop"]` | Read Android system build & hardware properties |
| `GetBatteryAsync` | `["-s", serial, "shell", "dumpsys", "battery"]` | Read battery level, charging state, voltage, and temperature |
| `GetStorageAsync` | `["-s", serial, "shell", "df", "-k", "/data"]` | Read user data partition capacity, usage, and free space |
| `GetUserDeviceNameAsync` | `["-s", serial, "shell", "settings", "get", "global", "device_name"]` | Read user-assigned device name |
| `GetUptimeAsync` | `["-s", serial, "shell", "cat", "/proc/uptime"]` | Read kernel uptime in seconds |
| `RebootAsync` | `["-s", serial, "reboot", ...]` | Reboot into System, Recovery, Bootloader, or Sideload |
| `StartServerAsync` | `["start-server"]` | Start host ADB server |
| `KillServerAsync` | `["kill-server"]` | Stop host ADB server |

### Shared ADB Server Protection

`AdbClient` sets `ProcessRequest.KillEntireProcessTree = false` when invoking `adb` so cancelling a timed-out client query terminates only that client process and never kills a shared `adb` daemon spawned earlier.

### Fastboot Foundation

In Phase 1, `ToolLocator` discovers `fastboot` and validates `fastboot --version`. Bootloader device enumeration (`fastboot devices -l`) and read-only variable queries (`fastboot -s <serial> getvar ...`) are scheduled for Phase 1.5. Partition flashing is prohibited until Phase 5's 11-point compatibility engine is complete.
