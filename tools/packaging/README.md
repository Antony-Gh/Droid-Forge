# DroidForge Packaging & Release Tooling

This directory holds icon assets and platform packaging templates for **DroidForge** (currently targeting `7.10.0` via `Directory.Build.props` and release tag inputs):

- **`icons/`**: Original geometric DroidForge emblem in SVG (`droidforge-logo.svg`), multi-size PNG (`16`–`512`), and Windows/Avalonia `.ico` (`droidforge.ico`).
- **`windows/`**: WiX Toolset v5 `.msi` definition (`Package.wxs`) and MSIX manifest template (`AppxManifest.xml.template`). Use `scripts/package-windows.ps1` to publish, build `.zip`/`.msi`, optionally Authenticode-sign, and generate `SHA256SUMS.txt`.
- **`macos/`**: `Info.plist.template` (provisional bundle ID `io.droidforge.workstation.provisional`) and CoreCLR Hardened Runtime `entitlements.plist`. Use `scripts/package-macos.sh` to build `.app`/`.dmg`, sign, notarize, and generate `SHA256SUMS.txt`.
- **`linux/`**: Freedesktop `droidforge.desktop` and `DEBIAN/control.template`. Use `scripts/package-linux.sh` to publish `.tar.gz`, build `.deb`, and generate `SHA256SUMS.txt`.

See `docs/release/packaging-and-phase2-plan.md` and `.github/workflows/release.yml` for automated cross-platform release workflows.
