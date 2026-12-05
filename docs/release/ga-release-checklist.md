# DroidForge `v1.0.0` GA Cross-Platform Qualification & Release Runbook

> **Application Source Code Freeze:** Application source is frozen for `1.0.0-rc.1` GA qualification following the App Manager icon/Deep-Sleeping bug-fix commit and third-party notices audit. Only release-operations updates (signing, clean-VM verification, version promotion, and release notes) should follow until `v1.0.0` is released. Do **not** tag `v1.0.0` until all mandatory checks below pass.

---

## 1. Complete Dependency, Native Library & Third-Party Redistribution Audit

Full attribution notices live in [THIRD-PARTY-NOTICES.md](file:///E:/Projects/DroidForge/THIRD-PARTY-NOTICES.md) and are automatically bundled alongside [LICENSE](file:///E:/Projects/DroidForge/LICENSE) into every Windows (`.zip`/`.msi`), macOS (`.app`/`.dmg`), and Linux (`.tar.gz`/`.deb`) release artifact by the packaging scripts.

### 1.1 Direct & Transitive Managed NuGet Dependencies (`65` resolved packages in `DroidForge.Desktop`)

All direct packages are centrally pinned in [Directory.Packages.props](file:///E:/Projects/DroidForge/Directory.Packages.props) with `NuGetAudit=true` and `NuGetAuditMode=all` in [Directory.Build.props](file:///E:/Projects/DroidForge/Directory.Build.props). Inspecting the full resolved `DroidForge.Desktop` dependency graph (`project.assets.json`) confirms **65 packages total, zero copyleft (GPL/LGPL/AGPL) dependencies**:

| Package Group (Direct + Transitive) | Version(s) | License |
| :--- | :--- | :--- |
| **Avalonia UI** (`Avalonia`, `.Desktop`, `.Themes.Fluent`, `.Skia`, `.Win32`, `.X11`, `.FreeDesktop`, `.Native`, `.Remote.Protocol`, `.BuildServices`) | `11.3.23` (`11.3.2`) | MIT |
| **Avalonia.Fonts.Inter** (wrapper + Inter typeface) | `11.3.23` | MIT (package) / SIL OFL-1.1 (Inter font) |
| **CommunityToolkit.Mvvm** | `8.4.2` | MIT |
| **Microsoft.Data.Sqlite** & `Microsoft.Data.Sqlite.Core` | `10.0.15` | MIT |
| **Microsoft.Extensions.*** (`Configuration.*`, `DependencyInjection.*`, `Diagnostics.*`, `FileProviders.*`, `FileSystemGlobbing`, `Hosting.*`, `Logging.*`, `Options.*`, `Primitives`, `System.Diagnostics.EventLog`) | `10.0.15` | MIT |
| **Serilog** (`Serilog`, `.Extensions.Hosting`, `.Extensions.Logging`, `.Sinks.File`) | `4.4.1`–`10.0.0` | Apache-2.0 |
| **Dapper** | `2.1.100` | Apache-2.0 |
| **SkiaSharp** & **HarfBuzzSharp** (managed bindings) | `2.88.9` / `8.3.1.1` | MIT |
| **SQLitePCLRaw** (`bundle_e_sqlite3`, `core`, `provider.e_sqlite3`) | `2.1.13` | Apache-2.0 |
| **MicroCom.Runtime** & **Tmds.DBus.Protocol** | `0.11.0` / `0.21.3` | MIT |
| **Test Tooling** *(non-shipped)*: `Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio`, `coverlet.collector`, `Avalonia.Headless.XUnit` | Test-only | MIT / Apache-2.0 |

### 1.2 Native Libraries & Platform-Specific Binaries Shipped in Self-Contained Builds

| Native Asset | Source NuGet Package | Target OS | License / Attribution |
| :--- | :--- | :--- | :--- |
| **ANGLE (`libEGL.dll`, `libGLESv2.dll`)** | `Avalonia.Angle.Windows.Natives` `2.1.25547.20250602` | Windows | BSD-3-Clause (The ANGLE Project Authors) |
| **Avalonia Native (`libAvaloniaNative.dylib`)** | `Avalonia.Native` `11.3.23` | macOS | MIT |
| **Skia (`libSkiaSharp`)** | `SkiaSharp.NativeAssets.{Win32,macOS,Linux}` `2.88.9` | Win / macOS / Linux | MIT + BSD-3-Clause (Skia) |
| **HarfBuzz (`libHarfBuzzSharp`)** | `HarfBuzzSharp.NativeAssets.{Win32,macOS,Linux}` `8.3.1.1` | Win / macOS / Linux | MIT + Old MIT (HarfBuzz) |
| **SQLite (`e_sqlite3`)** | `SQLitePCLRaw.lib.e_sqlite3` `2.1.13` | Win / macOS / Linux | Apache-2.0 + Public Domain (SQLite) |
| **.NET 10 Self-Contained Runtime** | .NET SDK `10.0.x` | Win / macOS / Linux | MIT |

### 1.3 ADB & Fastboot Redistribution Policy

- **Android Platform-Tools (`adb`, `fastboot`) are NOT bundled or redistributed** in any DroidForge installer or portable archive.
- DroidForge detects and invokes host-installed or user-configured Platform-Tools, avoiding redistribution obligations under the Android SDK Terms and Conditions (users obtain Platform-Tools from Google or OS packages such as Debian `android-sdk-platform-tools`).

---

## 2. Track 1 — macOS Build, Signing, Notarization & Clean-Machine Check

*Requires an Apple Silicon / Intel macOS host with Xcode Command Line Tools and an Apple Developer ID Application certificate.*

1. **Replace Provisional Bundle ID** in `tools/packaging/macos/Info.plist.template` (`io.droidforge.workstation.provisional` → officially registered reverse-domain identifier).
2. **Store Notarytool Keychain Profile** (once per build machine):

   ```bash
   xcrun notarytool store-credentials "DROIDFORGE_NOTARY" \
     --apple-id "<apple-id>" --team-id "<team-id>" --password "<app-specific-password>"
   ```

3. **Build, Sign, Notarize, Staple & Hash**:

   ```bash
   export APPLE_DEVELOPER_ID="Developer ID Application: <Org Name> (<TEAMID>)"
   export APPLE_NOTARY_PROFILE="DROIDFORGE_NOTARY"
   bash ./scripts/package-macos.sh osx-arm64 1.0.0
   bash ./scripts/package-macos.sh osx-x64 1.0.0
   ```

4. **Verify Signatures & Clean-Machine Lifecycle**:
   - `codesign --verify --deep --strict --verbose=2 artifacts/release/osx-arm64/DroidForge.app`
   - `spctl -a -t exec -vv artifacts/release/osx-arm64/DroidForge.app`
   - Mount `.dmg` on a clean macOS user/VM, drag `DroidForge.app` to `/Applications`, launch cleanly past Gatekeeper, confirm ADB/Fastboot detection, then drag to Trash and verify clean removal.

---

## 3. Track 2 — Linux `.deb` Build & Clean-Machine Qualification

*Requires a supported Linux x64/arm64 environment (Ubuntu 22.04/24.04 or Debian 12+).*

### 3.1 Preliminary WSL 2 Packaging & Lifecycle Smoke Evidence (`Ubuntu 24.04.2 LTS`, `e9fd206` payload)

Preliminary checks on WSL 2 verified the corrected Linux packaging revision (staging on POSIX `TMPDIR`/`/tmp` across both native ext4 and DrvFs `/mnt/e`, Debian tilde prerelease mapping `1.0.0~rc.1 < 1.0.0`, `Exec=/usr/bin/droidforge`, zero-hint `Categories=Utility;`, and runtime `Depends:`):

- **Artifact Checksums & Notices (from `e9fd206` payload):**
  - `DroidForge-1.0.0-rc.1-linux-x64-portable.tar.gz`: `0/0` ownership, `0755` executables/`*.so`, `0644` managed DLLs/notices, byte-for-byte `LICENSE` + `THIRD-PARTY-NOTICES.md`, `0` bundled `adb`/`fastboot`.
  - `droidforge_1.0.0~rc.1_amd64.deb`: `root/root` ownership, `0755` dirs/executables/`*.so`, `0644` regular files/control/desktop/notices, `Version: 1.0.0~rc.1`, byte-for-byte notices under `/opt/droidforge/` and `/usr/share/doc/droidforge/`. *(Rebuild final Linux artifacts from the latest Linux packaging commit before GA.)*
- **Verified ELF / Chroot / `apt` Runtime Dependencies:**
  - `Depends: libc6, libfontconfig1, libgcc-s1, libice6, libicu76 | libicu74 | libicu72 | libicu70 | libicu67 | libicu66 | libicu63, libsm6, libstdc++6, libx11-6`
  - **Repository OR-Alternative Mapping:** `libicu76` (Debian 13 *trixie*), `libicu74` (Ubuntu 24.04 *noble*), `libicu72` (Debian 12 *bookworm*), `libicu70` (Ubuntu 22.04 *jammy*), `libicu67` (Debian 11 *bullseye*), `libicu66` (Ubuntu 20.04 *focal*). Simulated `apt-get install -s` on Ubuntu 24.04 verified clean resolution of `droidforge_1.0.0~rc.1_amd64.deb` + `Recommends` even when `libicu76` is absent.
  - Minimal Ubuntu 24.04 chroot execution proved hard startup failures without `libicu*` (`InvariantGlobalization=false`), `libfontconfig1` (`libSkiaSharp.so`), or `libice6` (`Avalonia.X11` `IceAddConnectionWatch`), direct `DT_NEEDED libstdc++.so.6` on `DroidForge`/CoreCLR, and clean launch (`RC=124`) with **either** `libicu74` (Ubuntu 24.04) **or** `libicu72` only (Debian 12) alongside `libx11-6`, `libice6`, `libsm6`, `libfontconfig1`, and `libstdc++6`.
- **Desktop Validation & Non-Root WSLg Lifecycle:**
  - `desktop-file-validate` exited **`0`** with **zero errors, warnings, or hints** (`Categories=Utility;`, `Exec=/usr/bin/droidforge` resolves via symlink to `/opt/droidforge/DroidForge` `0755`).
  - `dpkg -i` (without `--force-depends`), non-root launch as `uid=1001` under WSLg (`timeout` exit `124`), reinstall, live `1.0.0~rc.1 -> 1.0.0` `dpkg -i` upgrade, post-upgrade launch, user-data sentinel preservation, and `dpkg -r droidforge` cleanup all passed.
  - **WSL Boundary:** WSL 2 lacks clean minimal-OS `apt` installation across Ubuntu 24.04 / Ubuntu 22.04 / Debian 12, physical USB/`udev` hotplug, and a native desktop session manager; therefore **WSL results do not satisfy clean-VM qualification**.

### 3.2 Clean Minimal Container `apt`, Xvfb Launch, Upgrade & Uninstall Evidence (`09b309d` `.deb`)

Verified inside fresh minimal official Docker images (`--platform linux/amd64`, zero preinstalled X11/ICU libraries, zero `--force-depends`):

| Distribution Image | ICU Resolved via `Depends` | Fresh `apt-get install` | Non-Root `Xvfb :99` Launch (`1.0.0~rc.1`) | `1.0.0~rc.1` → `1.0.0` Upgrade + Sentinel | Post-Upgrade Launch | `apt-get remove` Cleanup + Data Preserved | `android-sdk-platform-tools(-common)` Candidate |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **`ubuntu:24.04`** (`24.04.5 LTS`) | `libicu74=74.2-1ubuntu3.2` | **PASS** | **PASS** (`RC=124`) | **PASS** | **PASS** (`RC=124`) | **PASS** | `28.0.2+9` |
| **`ubuntu:22.04`** (`22.04.5 LTS`) | `libicu70=70.1-2ubuntu1.1` | **PASS** | **PASS** (`RC=124`) | **PASS** | **PASS** (`RC=124`) | **PASS** | `28.0.2+6` |
| **`debian:12`** (`bookworm`) | `libicu72=72.1-3+deb12u1` | **PASS** | **PASS** (`RC=124`) | **PASS** | **PASS** (`RC=124`) | **PASS** | `28.0.2+9` |

- **Container Boundary:** Containers prove minimal-OS `apt` dependency resolution, `Depends` completeness, non-root X11 startup (`Xvfb`), RC→GA upgrade, and clean removal across Ubuntu 24.04, Ubuntu 22.04, and Debian 12; they **do not** prove real desktop-environment launcher UX or physical USB/`udev` Android hardware detection.

### 3.3 Mandatory Hardware/Desktop VM Checks (Still Pending)

1. **Build Portable `.tar.gz`, `.deb` & `SHA256SUMS.txt`** on a clean Ubuntu/Debian host:

   ```bash
   bash ./scripts/package-linux.sh linux-x64 1.0.0
   ```

2. **Clean Ubuntu/Debian VM Install, `apt` Dependency Resolution, USB/`udev` & Lifecycle Checks**:

   ```bash
   sudo apt update
   sudo apt install ./artifacts/release/linux-x64/droidforge_1.0.0_amd64.deb
   droidforge &                          # Launch as non-root desktop user; confirm UI + ADB/udev device detection
   sudo apt install --reinstall ./artifacts/release/linux-x64/droidforge_1.0.0_amd64.deb
   sudo apt remove droidforge            # Verify /opt/droidforge, /usr/bin/droidforge & desktop files removed
   ```

   - Confirm `apt` resolves `Depends` cleanly on a minimal VM without `--force-depends`, `Recommends` (`android-sdk-platform-tools`, `android-sdk-platform-tools-common` udev rules) work for non-root USB ADB access, RC-to-GA upgrade preserves user data, and `/usr/share/doc/droidforge/{copyright,THIRD-PARTY-NOTICES.md}` are present.

---

## 4. Track 3 — Windows Authenticode Signing & Clean-Machine Verification

*MSI install, repair, RC→GA `MajorUpgrade`, downgrade rejection (`1603`), and clean uninstall are already locally verified on `1.0.0-rc.1` (`0.99.901` → `1.0.0`). Remaining GA step is Authenticode signing + clean VM smoke check.*

1. **Build & Sign with EV/OV Authenticode Certificate** (or Azure Trusted Signing):

   ```powershell
   $env:SIGN_CERT_THUMBPRINT = "<40-HEX-CERT-THUMBPRINT>"
   .\scripts\package-windows.ps1 -Runtime win-x64 -Version 1.0.0 -SelfContained:$true
   ```

2. **Verify Authenticode Signatures & RFC-3161 Timestamp**:

   ```powershell
   signtool verify /pa /v artifacts\release\win-x64\publish\DroidForge.exe
   signtool verify /pa /v artifacts\release\win-x64\DroidForge-1.0.0-win-x64.msi
   ```

3. **Clean Windows VM Check & Upgrade Stability**:
   - Confirm `UpgradeCode="{8F2E7D14-3B6A-4E21-9D4C-1A8B7E6F5023}"` in [Package.wxs](file:///E:/Projects/DroidForge/tools/packaging/windows/Package.wxs) remains unchanged across all releases.
   - Install signed MSI on a clean Windows 10/11 VM without `.NET 10` preinstalled, launch from Start Menu, verify startup, ADB detection, and presence of `LICENSE` + `THIRD-PARTY-NOTICES.md` in `%LOCALAPPDATA%\Programs\DroidForge`.
   - Test upgrading over a previously installed DroidForge release and confirm `%APPDATA%\DroidForge` / `%LOCALAPPDATA%\DroidForge` user settings and SQLite database are preserved intact, then uninstall cleanly.

---

## 5. Final GA Promotion Checklist (`1.0.0-rc.1` → `1.0.0`)

- [ ] Track 1 (macOS signed/notarized `.dmg` clean install, notices check & launch) — **PASS**
- [ ] Track 2 (Linux `.deb` clean install, udev/ADB, upgrade, `/usr/share/doc/droidforge` notices & uninstall) — **PASS**
- [ ] Track 3 (Windows Authenticode signed `.exe`/`.msi` + timestamp + clean VM launch & upgrade user-data preservation) — **PASS**
- [ ] Verify backup restore summaries/logs continue to distinguish `HashVerifiedFiles` (`<= 32 MiB`) from `SizeOnlyVerifiedFiles` (`> 32 MiB`)
- [ ] Bump version from `1.0.0-rc.1` → `1.0.0` in `Directory.Build.props`, `App.axaml.cs`, `MainWindow.axaml`, `MainWindowViewModel.cs`, `CHANGELOG.md`, `README.md`
- [ ] Run full Debug & Release `dotnet test DroidForge.sln` (`0` warnings, `0` errors) and verify clean Git tree
- [ ] Archive exact published artifacts with signed combined `SHA256SUMS.txt` release manifest
- [ ] Create annotated Git tag `v1.0.0` and publish GitHub Release with release notes **accurately stating which device and OS combinations were tested** (Samsung Galaxy S20 FE `SM-G780F` Android 13 + qualified OS installers) and **never representing unqualified Fastboot flashing or Bootloader Unlock as physically qualified**.
