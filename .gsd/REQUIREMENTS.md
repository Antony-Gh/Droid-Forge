# REQUIREMENTS.md — DroidForge `v4.0.0`

| ID | Requirement | Source | Priority | Status |
|----|-------------|--------|----------|--------|
| `REQ-01` | Remove stale `2.0.0` version fallbacks in `App.axaml.cs` and `MainWindowViewModel.cs` and update `docs/architecture/overview.md` and `PollingFallbackUsbMonitor` docstrings to match `v4.0.0` / DB v3 / `MacOsIokitUsbMonitor` reality. | SPEC Goal 1 | High | Complete (Plans 1.1, 1.2, 1.4) |
| `REQ-02` | Align `android/DroidForgeCompanion/gradle/wrapper/gradle-wrapper.properties` with CI (`8.10.2`) and audit `build-*.yml`, `test.yml`, and repo helper scripts for drift. | SPEC Goal 1 | High | Complete (Plans 1.3, 1.4) |
| `REQ-03` | Implement opt-in Android 10+ encoded audio capture (Opus/AAC) + `MEDIA_KIND_AUDIO` DFCP/1 packetization in `DroidForgeCompanion` with clean permission/OEM failure isolation. | SPEC Goal 2 | High | Complete (Plans 2.2, 2.5) |
| `REQ-04` | Extend `AdbMirrorSessionClient`, `IMirrorAudioDecoder` / `FfmpegPipeVideoDecoder` companion audio decoder, and cross-platform `IMirrorAudioSink` playback under `CleanMirrorService` without bundling native libraries (`ADR-003`). | SPEC Goal 2 | High | Complete (Plans 2.1, 2.3, 2.4, 2.5) |
| `REQ-05` | Upgrade Avalonia UI/UX across navigation, Device Manager embedded media/mirroring controls (audio toggle + volume/mute), and module card consistency while preserving Normal/Advanced safety boundaries. | SPEC Goal 3 | Medium | Complete (Plans 3.2, 3.4, 3.5, 3.6) |
| `REQ-06` | Convert `{loc:Localize}` and `Strings` to reactive live language switching (`INotifyPropertyChanged` / Observable source) and expand `.resx` coverage across all 12 navigation sections & dialogs (`en`, `es`, `fr`, `de`, `ar`, RTL FlowDirection for `ar`). | SPEC Goal 3 | High | Complete (Plans 3.1, 3.3, 3.4, 3.5, 3.6) |
| `REQ-07` | Add deterministic JVM + `.NET` unit, integration, and headless Avalonia UI tests covering audio demux/toggle/mute paths, reactive culture switching, and `v4.0.0` release metadata. | SPEC Goal 4 | High | Complete (Plans 4.1, 4.2, 4.5, 4.6) |
| `REQ-08` | Promote version metadata, Android Companion `versionCode`/`versionName`, packaging scripts, `CHANGELOG.md`, `README.md`, and physical device verification checklist to `v4.0.0`. | SPEC Goal 4 | High | Complete (Plans 4.3, 4.4, 4.5, 4.6) |
