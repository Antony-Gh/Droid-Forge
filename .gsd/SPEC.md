# SPEC.md — Project Specification (`DroidForge v4.0.0`)

> **Status**: `FINALIZED`

## Vision

Evolve **DroidForge** from its `v3.0.0` clean-room companion and embedded video-mirroring foundation into **`v4.0.0`**: a cohesive, live-localized cross-platform Android workstation featuring full UI/UX polish across all 12 modules, opt-in Android 10+ DFCP/1 audio forwarding decoded through the user's on-demand LGPL-2.1 FFmpeg binary, zero stale technical debt, and verified cross-platform release readiness across Windows, Linux, Ubuntu, and macOS.

## Goals

1. **Eliminate Technical Debt & Toolchain Drift**: Remove stale `2.0.0` version fallbacks, align `gradle-wrapper.properties` with CI (`8.10.2`), update stale documentation/docstrings (`docs/architecture/overview.md`, `PollingFallbackUsbMonitor`), clean leftover crash dumps, and verify secondary CI/packaging workflows.
2. **Deliver Clean-Room DFCP/1 Live Audio Forwarding (`MEDIA_KIND_AUDIO`)**: Capture encoded Android 10+ system/device audio (Opus/AAC) in `DroidForgeCompanion` / `MirrorServerMain`, demux `MEDIA_KIND_AUDIO` packets in `AdbMirrorSessionClient`, decode to PCM via the user's optional on-demand LGPL-2.1 FFmpeg pipe, and play back cleanly through a portable cross-platform host audio output abstraction.
3. **UI/UX Redesign & Live Reactive Localization**: Upgrade navigation ergonomics, workspace visual hierarchy, responsive layouts, and Settings discovery across all 12 views, while replacing static `{loc:Localize}` startup-only lookups with live reactive resource binding across English, Spanish (`es`), French (`fr`), German (`de`), and Arabic (`ar`) including RTL awareness.
4. **Harden Cross-Platform Verification & `v4.0.0` Release**: Expand unit, integration, and headless Avalonia UI coverage (including live audio-toggle/demux tests, reactive locale tests, and cross-platform packaging smoke tests), promote version metadata to `4.0.0`, and document physical Android hardware test results cleanly.

## Non-Goals (Out of Scope)

- Bundling third-party or copyleft native binaries (`adb`, `fastboot`, `scrcpy`, `ffmpeg`, audio SDK blobs) inside DroidForge repositories or desktop installers (`ADR-003` remains mandatory).
- Arbitrary interactive shell / PTY terminals or non-allowlisted command execution (`ADR-008` remains mandatory).
- Lock-screen, FRP, MDM, or Google Play Protect bypasses, or vendor low-level flashers (Qualcomm EDL, Samsung Odin, MediaTek SP Flash).
- Requiring `DroidForgeCompanion` for core workstation ADB/Fastboot features (all standard ADB/Fastboot workflows must remain usable without any companion APK).

## Users

- **Everyday Android users**: Guided device connection, backup/PIM exports, app inspection, screen & audio mirroring without CLI expertise.
- **Android developers**: Wireless ADB/QR pairing, port forwarding presets, live Logcat/AppOps/meminfo diagnostics, clean-room embedded mirroring with keyboard/clipboard/audio controls.
- **Servicing technicians & IT administrators**: Fleet profile execution, verified firmware/OTA workflows, reproducible `droidforge-cli --json` automation, and signed companion verification (`DF-REQ-08`).

## Constraints

- **Architecture (`ADR-003`, `ADR-008`, `ADR-009`)**: Strict `ArgumentList` process safety, allowlisted ADB/Fastboot/DFCP verbs, mutual HMAC-SHA256 `localabstract` sessions, and optional on-demand LGPL-2.1 FFmpeg only after explicit license consent + SHA-256 verification.
- **Cross-Platform Parity**: Every feature (including audio playback and UI localization) must run cleanly or fail gracefully with clear capability reporting across Windows, Linux, Ubuntu, and macOS.
- **Hardware Availability**: Because no physical Android device or working nested-VM emulator is available in the local dev sandbox, Android audio/mirror runtime paths must be isolated behind clean protocol/JNI boundaries with deterministic byte-level JVM + `.NET` tests and documented physical-device UAT steps.
- **Git Signing**: Local Git uses interactive SSH commit signing (`commit.gpgsign = true`).

## Success Criteria

- [ ] Zero stale `2.0.0` fallbacks, stale `overview.md` DB/version claims, or Gradle wrapper/CI version mismatches remain.
- [ ] `MEDIA_KIND_AUDIO` DFCP/1 packets stream from `DroidForgeCompanion` (Android 10+ opt-in) through `IMirrorSession` / `CleanMirrorService`, decode to PCM via FFmpeg when available/enabled, and route to a cross-platform `IMirrorAudioSink` with graceful fallback when unpermitted or muted.
- [ ] Switching `UiLanguageCode` in Settings updates localized UI controls live without restarting DroidForge across `en`, `es`, `fr`, `de`, and `ar`.
- [ ] All `.NET 10` test projects (`>= 383` tests + new Phase 1–4 tests), `android/DroidForgeCompanion` Gradle Debug + R8 Release suites, and `v4.0.0` packaging checks pass with zero warnings/errors.
