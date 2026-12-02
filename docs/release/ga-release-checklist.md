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

1. **Build Portable `.tar.gz`, `.deb` & `SHA256SUMS.txt`**:

   ```bash
   bash ./scripts/package-linux.sh linux-x64 1.0.0
   ```

2. **Clean-Machine Install, USB/ADB & Lifecycle Checks**:

   ```bash
   sudo apt update
   sudo apt install ./artifacts/release/linux-x64/droidforge_1.0.0_amd64.deb
   droidforge &                          # Launch and confirm UI + ADB/udev device detection
   sudo apt install --reinstall ./artifacts/release/linux-x64/droidforge_1.0.0_amd64.deb
   sudo apt remove droidforge            # Verify /opt/droidforge & /usr/bin/droidforge removed
   ```

   - Verify `android-sdk-platform-tools` and `android-sdk-platform-tools-common` (udev rules) recommendations resolve cleanly.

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
