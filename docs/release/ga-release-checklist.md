# DroidForge `v1.0.0` GA Cross-Platform Qualification & Release Runbook

This runbook covers the remaining external-host and signing steps required to promote **`1.0.0-rc.1`** to **`1.0.0` GA**. Do **not** tag `v1.0.0` until all checks below are signed off.

---

## 1. Dependency & License Audit (`Directory.Packages.props`)

All 20 NuGet dependencies are centrally pinned in [Directory.Packages.props](file:///E:/Projects/DroidForge/Directory.Packages.props) with `NuGetAudit=true` and `NuGetAuditMode=all` in [Directory.Build.props](file:///E:/Projects/DroidForge/Directory.Build.props):

| Package Group | Packages | Version | License |
| :--- | :--- | :--- | :--- |
| **Avalonia UI** | `Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, `Avalonia.Fonts.Inter`, `Avalonia.Headless.XUnit` | `11.3.23` | MIT |
| **MVVM** | `CommunityToolkit.Mvvm` | `8.4.2` | MIT |
| **Microsoft Extensions & SQLite** | `Microsoft.Extensions.Hosting`, `.Hosting.Abstractions`, `.DependencyInjection`, `.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `Microsoft.Data.Sqlite` | `10.0.15` | MIT |
| **Logging** | `Serilog` (`4.4.1`), `Serilog.Extensions.Hosting` (`10.0.0`), `Serilog.Extensions.Logging` (`10.0.0`), `Serilog.Sinks.File` (`7.0.0`) | `4.4.1`–`10.0.0` | Apache-2.0 |
| **Data Access** | `Dapper` | `2.1.100` | Apache-2.0 |
| **Test Tooling** *(non-shipped)* | `Microsoft.NET.Test.Sdk` (`18.12.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.1.5`), `coverlet.collector` (`10.1.1`) | Test-only | MIT / Apache-2.0 |

All runtime dependencies are permissive OSI-approved licenses (MIT / Apache-2.0) compatible with DroidForge's MIT license.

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

3. **Clean Windows VM Check**: Install signed MSI on a clean Windows 10/11 VM without `.NET 10` preinstalled, launch from Start Menu, verify startup and ADB detection, then uninstall cleanly.

---

## 5. Final GA Promotion Checklist (`1.0.0-rc.1` → `1.0.0`)

- [ ] Track 1 (macOS signed/notarized `.dmg` clean install & launch) — **PASS**
- [ ] Track 2 (Linux `.deb` clean install, udev/ADB, upgrade & uninstall) — **PASS**
- [ ] Track 3 (Windows Authenticode signed `.exe`/`.msi` + timestamp + clean VM launch) — **PASS**
- [ ] Bump version from `1.0.0-rc.1` → `1.0.0` in `Directory.Build.props`, `App.axaml.cs`, `MainWindow.axaml`, `MainWindowViewModel.cs`, `CHANGELOG.md`, `README.md`
- [ ] Run full Debug & Release `dotnet test DroidForge.sln` (`0` warnings, `0` errors)
- [ ] Archive exact published artifacts with signed combined `SHA256SUMS.txt` release manifest
- [ ] Create annotated Git tag `v1.0.0` and publish GitHub Release with release notes explicitly disclosing that Fastboot flashing and Bootloader Unlock are advanced, OEM-dependent features not physically qualified across all device families.
