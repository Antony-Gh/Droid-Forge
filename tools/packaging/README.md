# DroidForge Packaging & Release Tooling

This directory holds icon assets and platform packaging templates for **DroidForge 0.1.0**:

- **`icons/`**: Original geometric DroidForge emblem in SVG (`droidforge-logo.svg`), multi-size PNG (`16`–`512`), and Windows/Avalonia `.ico` (`droidforge.ico`).
- **`linux/droidforge.desktop`**: Freedesktop `.desktop` launcher template for `.AppImage` and `.deb` packaging.
- **`macos/Info.plist.template`**: macOS `.app` bundle metadata template using the provisional identifier `io.droidforge.workstation.provisional` (replace with a registered reverse-domain identifier before Developer ID signing/notarization).
- **Windows**: `DroidForge.Desktop.csproj` embeds `Assets\droidforge.ico` and `app.manifest` (`asInvoker`).

See `docs/release/packaging-and-phase2-plan.md` for full build and signing requirements.
