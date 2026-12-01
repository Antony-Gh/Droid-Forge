# Bundled ADB Directory

DroidForge resolves `adb` in the following order unless an explicit path override is configured in **Settings**:

1. `<AppBaseDirectory>/tools/adb/` (or `tools/platform-tools/`)
2. `ANDROID_HOME/platform-tools` and `ANDROID_SDK_ROOT/platform-tools`
3. Absolute entries on `PATH`
4. Standard Android Studio SDK locations (`%LOCALAPPDATA%\Android\Sdk\platform-tools`, `~/Library/Android/sdk/platform-tools`, `~/Android/Sdk/platform-tools`)
5. Well-known distribution locations (WinGet links, Homebrew, `/usr/lib/android-sdk/platform-tools`)

Official Android SDK Platform-Tools binaries are **not** committed to Git. To bundle `adb` locally during packaging, extract the official Google `platform-tools` archive here (`adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll` on Windows; `adb` on macOS/Linux).
