# Packaging & Release Tooling

This directory holds platform packaging manifests and scripts planned for Phase 7:

- **Windows**: MSIX / MSI installer manifests and code-signing configuration (`signtool` / Azure Trusted Signing).
- **macOS**: `.app` bundle layout, `Info.plist`, entitlements, Developer ID codesign, notarization, and `.dmg` creation.
- **Linux**: AppImage recipe and Debian (`.deb`) control metadata plus optional `udev` rule documentation.

See `docs/release/packaging.md` for platform build and signing requirements.
