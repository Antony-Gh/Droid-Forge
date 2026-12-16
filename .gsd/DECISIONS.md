# DECISIONS.md — Architecture Decision Records

> **Purpose**: Log significant technical decisions and their rationale for the `v4.0.0` GSD milestone.

## Decisions

## [DECISION-001] Hybrid Clean-Room DFCP/1 Audio Forwarding via On-Demand LGPL FFmpeg
**Date**: 2026-12-16
**Status**: Accepted

### Context
DroidForge `v3.0.0` defines `MEDIA_KIND_AUDIO = 0x02` in DFCP/1 (`CompanionProtocol`), while embedded mirroring only decodes video via out-of-process `FfmpegPipeVideoDecoder`.

### Decision
Capture encoded audio (Opus/AAC) inside `DroidForgeCompanion` (Android 10+ opt-in), stream packets using `MEDIA_KIND_AUDIO`, decode to raw PCM via the user's already-consented on-demand LGPL-2.1 FFmpeg binary, and play via a lightweight cross-platform `IMirrorAudioSink` abstraction.

### Rationale
Preserves `ADR-003` (zero bundled audio codecs/FFmpeg blobs), reuses the SHA-256 verified FFmpeg lifecycle, and degrades cleanly if FFmpeg or Android audio capture permission is absent.

### Consequences
Requires dual-stream / separated demux handling in `AdbMirrorSessionClient` and `CleanMirrorService`, plus OS-portable PCM output backends (or clean non-fatal fallback if an OS audio device is unavailable in headless CI).

---

## [DECISION-002] Live Reactive Localization over Restart-Required `.resx`
**Date**: 2026-12-16
**Status**: Accepted

### Context
Current `{loc:Localize Key}` markup evaluates once during XAML instantiation, so changing `UiLanguageCode` in Settings only affects newly opened views.

### Decision
Upgrade `Localization` to publish observable/property-changed updates bound cleanly with compiled-binding compatibility so switching language updates active UI strings (and Arabic RTL `FlowDirection`) immediately.

### Rationale
Delivers desktop-grade UX expected for `v4.0.0` without pulling external localization frameworks or breaking AOT/compiled bindings.

*Last updated: 2026-12-16*
