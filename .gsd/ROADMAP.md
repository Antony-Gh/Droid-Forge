# ROADMAP.md — DroidForge `v4.0.0`

> **Current Phase**: Complete (`Phase 4` verified)
> **Milestone**: v4.0.0 (COMPLETE)

## Must-Haves (from SPEC)
- [x] Zero stale `2.0.0` fallbacks, outdated architecture docs, or Gradle wrapper/CI mismatches (`REQ-01`, `REQ-02`)
- [x] Opt-in DFCP/1 `MEDIA_KIND_AUDIO` forwarding + FFmpeg PCM decode + cross-platform host playback + UI controls (`REQ-03`, `REQ-04`)
- [x] Live reactive `.resx` UI localization (including Arabic RTL) and v4.0.0 UI/UX polish across views (`REQ-05`, `REQ-06`)
- [x] Full passing `.NET 10`, Kotlin Debug + R8 Release, packaging, and release metadata verification for `v4.0.0` (`REQ-07`, `REQ-08`)

## Phases

### Phase 1: Foundation, Technical Debt & Toolchain Alignment
**Status**: ✅ Complete
**Objective**: Resolve all mapped technical debt (`2.0.0` version fallbacks, outdated `overview.md` and `UsbMonitorFactory.cs` docs, Gradle wrapper `8.10.2` parity with CI, stale `TestResults` crash dump cleanup, and secondary CI/script audit) so `v4.0.0` builds on a clean baseline.
**Requirements**: `REQ-01`, `REQ-02`

### Phase 2: DFCP/1 Live Audio Forwarding (`MEDIA_KIND_AUDIO`)
**Status**: ✅ Complete
**Objective**: Implement clean-room Android 10+ audio capture & encoding in `DroidForgeCompanion` (`MEDIA_KIND_AUDIO`), host demuxing in `AdbMirrorSessionClient`, out-of-process FFmpeg PCM decoding, cross-platform host `IMirrorAudioSink` output, and audio mute/enable controls in `CleanMirrorService` / Device Manager.
**Requirements**: `REQ-03`, `REQ-04`

### Phase 3: UI/UX Redesign & Live Reactive Localization
**Status**: ✅ Complete
**Objective**: Modernize Avalonia UI layout/visual polish across the 12 sections and implement reactive live-reloading `{loc:Localize}` bindings (with comprehensive `.resx` keys in `en`, `es`, `fr`, `de`, `ar` plus Arabic RTL `FlowDirection`) so language changes apply immediately without restart.
**Requirements**: `REQ-05`, `REQ-06`

### Phase 4: Verification, Security Audit & `v4.0.0` Release Readiness
**Status**: ✅ Complete
**Objective**: Expand tests across all new subsystems (`REQ-07`), promote solution/Android/CI/packaging metadata to `v4.0.0`, update `README.md` and `CHANGELOG.md`, run full clean `.NET 10` + Gradle Debug/R8 Release + Windows packaging verification, and publish the physical-device verification checklist.
**Requirements**: `REQ-07`, `REQ-08`
