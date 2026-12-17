---
phase: 2
researched_at: 2026-12-16
discovery_level: 2
---

# Phase 2 Research — DFCP/1 Live Audio Forwarding (`MEDIA_KIND_AUDIO`)

## Objective
Determine the clean-room, `ADR-003`-compliant architecture for Phase 2 (`REQ-03`, `REQ-04`):
1. How `MEDIA_KIND_AUDIO` is currently defined and how `DFCP/1` mirror packets are demuxed across C# and Kotlin, plus how to carry audio codec metadata cleanly without breaking existing H.264/H.265 video streams.
2. How `DroidForgeCompanion` / `MirrorServerMain` (Android 10+ / API 29–35) should capture and `MediaCodec`-encode device audio under `ADR-003` with non-fatal fallback to video-only when permission, `AppOps`, or SELinux denies capture.
3. The safest, zero-new-copyleft-dependency cross-platform design (Windows, Linux, Ubuntu, macOS) for host PCM decoding via the user's on-demand LGPL-2.1 FFmpeg binary (aligned with `FfmpegPipeVideoDecoder` and `SafeProcessRunner` / `IChildProcessRegistry` rules) and `IMirrorAudioSink` PCM playback.

## Discovery Level
**Level 2** — Standard architectural & protocol integration research across C# (`.NET 10`), Kotlin (`API 29–35`), FFmpeg pipe framing, and OS-native PCM output APIs.

---

## Key Decisions

### Decision 1: Audio Codec & Wire Metadata Framing in `DFCP/1`
**Question:** How should audio codec metadata (codec, sample rate, channels, container/framing) be carried over `DFCP/1` without breaking existing 16-byte `MirrorMediaHeader` parsing or H.264/H.265 video streams?

**Options Considered:**
1. **Expand `MirrorMediaHeader` beyond 16 bytes**: Breaks wire compatibility with `CompanionProtocol.cs:23`, `CompanionProtocol.kt:43`, and existing unit tests (`CompanionProtocolTests`, `AdbMirrorSessionClientTests`, `MirrorServerMainTest`). Rejected.
2. **Send raw `MediaCodec` AAC/Opus buffers with `Flags = ConfigPacket (0x01)` carrying raw CSD only**: Raw 2-byte AAC `AudioSpecificConfig` cannot distinguish AAC from Opus without out-of-band signaling, and FFmpeg's `ffmpeg -i pipe:0` CLI cannot demux raw AAC without ADTS headers (`-f aac`) or raw Opus packets without an Ogg/Matroska container (`-f ogg`).
3. **Keep 16-byte `MirrorMediaHeader` unchanged; carry JSON `AudioStreamConfig` in the initial `Kind = Audio (0x02), Flags = ConfigPacket (0x01)` packet, and stream self-describing ADTS-framed AAC-LC (primary) or Ogg-framed/length-framed Opus frames with `Flags = None (0x00)`**:
   - Zero changes to `MirrorMediaHeader` (`Magic=0x4446`, `Kind`, `Flags`, `PtsMicroseconds`, `PayloadSize`).
   - Zero impact on `MEDIA_KIND_VIDEO` (`0x01`) Annex-B SPS/PPS `ConfigPacket` payloads.
   - Enables lazy host audio-decoder + audio-sink startup only when the device actually reports `"available": true`, and cleanly carries `"available": false, "reason": "..."` when Android denies capture.

**Decision:** **Option 3**, defaulting to **AAC-LC (`audio/mp4a-latm`) with 7-byte ADTS headers** (`48000 Hz`, stereo `2 ch`, `128 kbps` default) and optional **Opus (`audio/opus`)** support (wrapped in a minimal Ogg/Opus byte stream before feeding `ffmpeg -f ogg -i pipe:0`).
**Confidence:** High.

### Decision 2: Android 10+ Audio Capture & Non-Fatal Isolation in `MirrorServerMain`
**Question:** How should `MirrorServerMain` (`app_process` running as ADB `shell` UID 2000) capture internal audio on Android 10–15 (API 29–35) cleanly under `ADR-003`?

**Options Considered:**
1. **`AudioPlaybackCaptureConfiguration` + `MediaProjection`**: Requires an interactive `Activity` consent dialog and `MediaProjection` token; unusable inside headless `adb shell app_process` (`MirrorServerMain.kt:573`). Rejected.
2. **Adding `RECORD_AUDIO` to `AndroidManifest.xml` inside `CompanionForegroundService`**: Captures microphone instead of internal playback audio, requires user mic permission, and triggers Android privacy mic indicators even when users only use Contacts/Backup. Rejected.
3. **`AudioRecord` with `MediaRecorder.AudioSource.REMOTE_SUBMIX` (`8`) gated to `Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q` (API 29+) on a dedicated daemon thread (`df-mirror-audio`) with `outLock` synchronization**:
   - Uses standard Android SDK `AudioRecord` + `MediaCodec` APIs (zero copied GPL/upstream code, 100% clean-room `ADR-003`).
   - Catches `SecurityException`, `IllegalStateException`, `UnsupportedOperationException`, `MediaCodec.CodecException`, and `Throwable` inside the audio thread only, logs to `System.err`, emits a non-fatal JSON status packet (`{"available":false,"reason":"..."}`), and exits the audio thread while leaving `streamEncodedVideo` and `runControlLoop` running normally.

**Decision:** **Option 3**.
**Confidence:** Medium-High (AOSP/standard Android 10–15 behavior verified against SDK 35 APIs; OEM ROMs such as MIUI/ColorOS/Knox may revoke `CAPTURE_AUDIO_OUTPUT` from `shell`, which is why the non-fatal fallback is mandatory and flagged for physical-device UAT).

### Decision 3: Host FFmpeg PCM Decoding & Cross-Platform `IMirrorAudioSink`
**Question:** How should the desktop host decode `MEDIA_KIND_AUDIO` packets and play PCM across Windows, Linux, Ubuntu, and macOS with zero copyleft dependencies in DroidForge?

**Options Considered:**
1. **Add MIT/Apache NuGet audio libraries (`NAudio`, `SDL2-CS`, `PortAudioSharp2`)**: `NAudio` is Windows-only; `SDL2`/`PortAudio` require bundling native C binaries inside DroidForge installers (contradicting the zero-bundled-native-audio-blob discipline noted in `THIRD-PARTY-NOTICES.md:4` and `docs/research/competitive-analysis/licensing-audit.md:27`). Rejected.
2. **Out-of-process FFmpeg PCM decoder (`FfmpegPipeAudioDecoder` outputting `s16le` 48 kHz 2 ch to `pipe:1`) + zero-dependency OS-native `IMirrorAudioSink` backends matching `src/DroidForge.Infrastructure/Usb/` P/Invoke patterns + `NullMirrorAudioSink` headless fallback**:
   - **Windows**: `WindowsWaveOutAudioSink` via built-in `winmm.dll` (`waveOutOpen`, `waveOutPrepareHeader`, `waveOutWrite`, `waveOutUnprepareHeader`, `waveOutReset`, `waveOutClose`). Zero `unsafe` blocks, zero COM boilerplate.
   - **macOS**: `MacOsAudioQueueAudioSink` via built-in `/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox` (`AudioQueueNewOutput`, `AudioQueueAllocateBuffer`, `AudioQueueEnqueueBuffer`, `AudioQueueStart`, `AudioQueueStop`, `AudioQueueDispose`). Matches `MacOsIokitUsbMonitor.cs:19-38`.
   - **Linux / Ubuntu**: `LinuxPulseAudioSink` dynamically probing host `libpulse-simple.so.0` (`pa_simple_new`, `pa_simple_write`, `pa_simple_drain`, `pa_simple_free` — supported natively by both PulseAudio on Ubuntu 20.04/22.04 and `pipewire-pulse` on Ubuntu 22.10+/24.04, Fedora, Arch), with automatic fallback to `SafeProcessRunner`-style `ArgumentList` piping into host `pw-cat`, `pacat`, or `aplay`, and final graceful fallback to `NullMirrorAudioSink` in headless/CI environments.

**Decision:** **Option 2**. Keeps `Directory.Packages.props` and `THIRD-PARTY-NOTICES.md` completely free of copyleft packages and bundled native libraries.
**Confidence:** High (architecture and P/Invoke patterns match `Usb/` and `FfmpegPipeVideoDecoder.cs`; runtime execution on physical Linux/macOS audio daemons requires cross-host UAT).

---

## Findings

### 1. Existing `DFCP/1` `MEDIA_KIND_AUDIO` Definition & Demuxing
- **C# Protocol (`src/DroidForge.Core/Protocols/CompanionProtocol.cs`)**:
  - `CompanionProtocolConstants.MirrorPacketMagic = 0x4446` (`"DF"`, `:22`) and `MirrorMediaHeaderSize = 16` (`:23`).
  - `MirrorMediaKind : byte` already defines `Video = 0x01` (`:182`) and `Audio = 0x02` (`:183`).
  - `MirrorMediaFlags : byte` (`[Flags]`) defines `None = 0` (`:189`), `ConfigPacket = 0x01` (`:190`), `KeyFrame = 0x02` (`:191`). Both `MirrorMediaHeader.Encode` (`:207`) and `MirrorMediaHeader.Decode` (`:258`) reject any flag bit outside `0x03`, reject negative `PtsMicroseconds` (`:212`, `:266`), and cap `PayloadSize` at `MaxMediaPacketBytes` (`64 MiB`, `:19`, `:217`, `:272`).
- **Kotlin Protocol (`android/.../protocol/CompanionProtocol.kt`)**:
  - Matches C# byte-for-byte: `MIRROR_PACKET_MAGIC = 0x4446` (`:42`), `MIRROR_MEDIA_HEADER_SIZE = 16` (`:43`), `MEDIA_KIND_VIDEO = 0x01` (`:44`), `MEDIA_KIND_AUDIO = 0x02` (`:45`), `MEDIA_FLAG_CONFIG = 0x01` (`:46`), `MEDIA_FLAG_KEYFRAME = 0x02` (`:47`), and `encodeMirrorMediaHeader(...)` (`:175-199`).
- **Session Launch & Option Gap (`IMirrorSessionClient.cs`, `AdbMirrorSessionClient.cs`, `DeviceManagerViewModel.cs`)**:
  - `CleanMirrorStartOptions` already exposes `bool IncludeAudio = true` (`src/DroidForge.Core/Interfaces/IMirrorSessionClient.cs:13`).
  - `DeviceManagerViewModel.StartEmbeddedMirrorAsync` already passes `IncludeAudio: !ScrcpyDisableAudio` (`src/DroidForge.Desktop/ViewModels/DeviceManagerViewModel.cs:1206`).
  - **Gap:** `AdbMirrorSessionClient.OpenSessionAsync` (`src/DroidForge.Infrastructure/Mirror/AdbMirrorSessionClient.cs:81-93`) currently passes `--max-size`, `--fps`, `--bitrate`, and `--codec` to `MirrorServerMain`, but does **not** pass `--audio` / `--no-audio` (or `--audio-codec=...`), and `MirrorServerMain.MirrorOptions.parse` (`MirrorServerMain.kt:217-244`) does not parse audio flags yet.
- **Demuxing & Routing (`AdbMirrorSessionClient.cs`, `CleanMirrorService.cs`)**:
  - `LoopbackMirrorSession.ReadMediaPacketsAsync` (`AdbMirrorSessionClient.cs:227-279`) already reads the 16-byte `MirrorMediaHeader` + `PayloadSize` bytes and emits `MirrorMediaPacket(hdr.Kind, hdr.Flags, hdr.PtsMicroseconds, payload)` (`IMirrorSessionClient.cs:16-20`) for **both** `Video` and `Audio`.
  - **Gap:** `CleanMirrorService.StartAsync` (`src/DroidForge.Application/Services/CleanMirrorService.cs:210-217`) currently filters `if (packet.Kind == MirrorMediaKind.Video && !packet.Payload.IsEmpty)` (`:213`) and silently drops `MirrorMediaKind.Audio` packets.
  - **Concurrency Bug Prevention on Device:** `MirrorServerMain.streamEncodedVideo` (`MirrorServerMain.kt:168-176`) currently writes `out.write(header); out.write(packetBytes); out.flush()` without a lock. Adding a parallel audio encoder thread requires synchronizing all `out.write` + `out.flush` calls with a dedicated lock (`outLock`) so video and audio packets never interleave mid-packet.

### 2. Carrying Audio Codec Metadata Cleanly
- Because `MirrorMediaFlags` already includes `ConfigPacket = 0x01`, `MirrorServerMain` can emit a UTF-8 JSON payload in the first `MEDIA_KIND_AUDIO` (`0x02`) + `MEDIA_FLAG_CONFIG` (`0x01`) packet (`PtsMicroseconds = 0`):
  - Active stream example: `{"available":true,"codec":"aac","framing":"adts","sampleRate":48000,"channels":2,"bitsPerSample":16}` (or `"codec":"opus","framing":"raw"` + `"csdBase64":"..."` if Opus is selected).
  - Denied/unavailable fallback example: `{"available":false,"reason":"Audio capture denied by Android AudioRecord/CAPTURE_AUDIO_OUTPUT; continuing video-only."}`
- **Why AAC-ADTS (`"aac"`, `"framing":"adts"`) is the safest primary codec for `ffmpeg -i pipe:0`**:
  - `CompanionDataExporter.detectSupportedEncoders` (`android/.../data/CompanionDataExporter.kt:265-270`) already probes `"opus"` (`audio/opus`), `"aac"` (`audio/mp4a-latm`), and `"flac"` (`audio/flac`).
  - Android `MediaCodec` (`MIMETYPE_AUDIO_AAC`) outputs raw AAC frames plus a 2-byte `AudioSpecificConfig` (`BUFFER_FLAG_CODEC_CONFIG`). Prepending a 7-byte ADTS header (`0xFFF` syncword, MPEG-4 AAC-LC profile `objectType - 1`, sample-rate index, channel count, `7 + frameLen`) in `MirrorServerMain.kt` makes every `MEDIA_KIND_AUDIO` data packet (`Flags = 0x00`) immediately decodable by FFmpeg's built-in LGPL `aac` demuxer/decoder (`-f aac -i pipe:0`) with zero container framing overhead.
  - Note: Android 10+ `MediaCodec` Opus (`audio/opus`) outputs raw Opus frames whose FFmpeg CLI demuxer (`-f opus`) expects Ogg pages (`OggS` + `OpusHead` + `OpusTags` + CRC-32), NOT raw frames. If Opus is also supported in Phase 2, either wrap it in a minimal pure-C# Ogg/Opus byte stream before writing to FFmpeg's `stdin` or keep AAC-ADTS as the default and Opus as opt-in.

### 3. Android 10+ (`API 29–35`) Audio Capture & `ADR-003` Compliance
- `android/DroidForgeCompanion/app/build.gradle.kts:12-13` targets `minSdk = 26`, `targetSdk = 35`, `compileSdk = 35`.
- `MirrorServerMain` executes as `uid=2000(shell)` via `app_process`, **not** inside `CompanionForegroundService`. On AOSP/standard Android 10–15 (`Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q`), `com.android.shell` holds `CAPTURE_AUDIO_OUTPUT` and can open `AudioRecord` with `MediaRecorder.AudioSource.REMOTE_SUBMIX` (`8`) at `48000 Hz`, `CHANNEL_IN_STEREO`, `ENCODING_PCM_16BIT`.
- **API 31–35 (`Android 12–15`) `Context` / `AttributionSource` caveat**: Newer Android versions validate `AttributionSource` / package identity inside `AudioRecord.Builder`. Obtaining a system `Context` via `ActivityThread` reflection (matching `MirrorServerMain.kt:374, 518, 557` patterns) or falling back to `AudioRecord(...)` constructor, wrapped in `try/catch (Throwable)`, prevents unhandled startup crashes across API 29–35.
- **Graceful Degradation (`REQ-03`)**:
  - If `Build.VERSION.SDK_INT < Build.VERSION_CODES.Q`, `--no-audio` is passed, `AudioRecord` initialization throws `SecurityException` / `IllegalStateException` (`STATE != STATE_INITIALIZED`), `AudioRecord.read()` returns persistent errors (`< 0`), or `MediaCodec` fails to configure/start, the audio thread logs to `System.err`, optionally sends the `ConfigPacket` JSON `available:false` status, releases `AudioRecord` and audio `MediaCodec`, and terminates **only the audio thread**. Video mirroring and input control remain unaffected.
  - Keep `AndroidManifest.xml:4-16` untouched (no `RECORD_AUDIO` permission needed on the Companion app APK).

### 4. Host FFmpeg PCM Decoder & `SafeProcessRunner` / `IChildProcessRegistry` Alignment
- `FfmpegPipeVideoDecoder.cs:36-92` establishes the exact pattern:
  - Validate `ffmpegExecutablePath` (`!string.IsNullOrWhiteSpace`, `Path.IsPathFullyQualified`, `File.Exists`), matching `SafeProcessRunner.ValidateRequest` (`SafeProcessRunner.cs:215-220`).
  - Use `ProcessStartInfo` with `UseShellExecute = false`, `CreateNoWindow = true`, `RedirectStandardInput = true`, `RedirectStandardOutput = true`, `RedirectStandardError = true`, `WorkingDirectory` fallback, and `psi.ArgumentList.Add(...)` (zero shell interpolation, `SafeProcessRunner.cs:258-283`).
  - **Improvement for `FfmpegPipeAudioDecoder` (and optionally `FfmpegPipeVideoDecoder`)**: Inject `IChildProcessRegistry?` (`ChildProcessRegistry.cs:30`) into `FfmpegPipeAudioDecoderFactory` so the long-lived audio `ffmpeg` child process is tracked and terminated on app shutdown (`ChildProcessRegistry.TerminateAllAsync` at `:66`).
  - **FFmpeg Audio Pipe Command**:
    - Input (AAC-ADTS): `-hide_banner -loglevel error -fflags nobuffer -flags low_delay -probesize 32 -analyzeduration 0 -f aac -i pipe:0`
    - Output (Canonical Host PCM): `-vn -sn -dn -f s16le -acodec pcm_s16le -ar 48000 -ac 2 pipe:1`
  - **Sample Alignment & Testability**: Read `stdout` in `4`-byte-aligned `s16le` stereo chunks (e.g., `3840` bytes = 20 ms @ 48 kHz stereo, carrying any partial `< 4` byte remainder across reads) via a `public static async Task ReadPcmStreamAsync(...)` helper analogous to `FfmpegPipeVideoDecoder.ReadBmpStreamAsync` (`FfmpegPipeVideoDecoder.cs:164`) for FFmpeg-free unit tests.

### 5. Cross-Platform `IMirrorAudioSink` (Zero New NuGet / Copyleft Dependencies)
- `Directory.Build.props:4, 8` enforces `net10.0`, `TreatWarningsAsErrors = true`, and `AllowUnsafeBlocks` is **not** set.
- `src/DroidForge.Infrastructure/Usb/` establishes the exact cross-platform P/Invoke convention:
  - `UsbMonitorFactory.cs:35-51`: `OperatingSystem.IsWindows()`, `OperatingSystem.IsLinux()`, `OperatingSystem.IsMacOS()`, with a safe no-op fallback (`PollingFallbackUsbMonitor`).
  - `[SupportedOSPlatform("windows")]` (`WindowsUsbMonitor.cs:13`) and `[SupportedOSPlatform("macos")]` (`MacOsIokitUsbMonitor.cs:14`) with `[DllImport(...)]` (no `unsafe` blocks), explicit delegate keep-alive fields (`_wndProcKeepAlive`, `_matchedCallbackKeepAlive`), and clean `ShutdownTimeout` teardown.
- **Recommended `IMirrorAudioSink` Backends**:
  1. **Windows (`WindowsWaveOutAudioSink`)**: `[SupportedOSPlatform("windows")]` + `[DllImport("winmm.dll")]` (`waveOutGetNumDevs`, `waveOutOpen`, `waveOutPrepareHeader`, `waveOutWrite`, `waveOutUnprepareHeader`, `waveOutReset`, `waveOutClose`). Uses pinned `GCHandle` or unmanaged ring buffers (`WAVEHDR`) with `CALLBACK_EVENT` (`AutoResetEvent`) — zero `unsafe`, zero COM.
  2. **macOS (`MacOsAudioQueueAudioSink`)**: `[SupportedOSPlatform("macos")]` + `[DllImport("/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox")]` (`AudioQueueNewOutput`, `AudioQueueAllocateBuffer`, `AudioQueueEnqueueBuffer`, `AudioQueueStart`, `AudioQueueStop`, `AudioQueueDispose`). Uses `AudioStreamBasicDescription` (`48000 Hz`, `lpcm`, `s16le`, `2 ch`) and a kept-alive callback delegate.
  3. **Linux / Ubuntu (`LinuxAudioSink`)**: `[SupportedOSPlatform("linux")]` primary `[DllImport("libpulse-simple.so.0")]` (`pa_simple_new`, `pa_simple_write`, `pa_simple_drain`, `pa_simple_free`) inside `try/catch (DllNotFoundException)` — covers Ubuntu PulseAudio and modern PipeWire (`pipewire-pulse`) seamlessly; falls back cleanly to `ArgumentList` piping into `/usr/bin/pw-cat`, `/usr/bin/pacat`, or `/usr/bin/aplay` (tracked via `IChildProcessRegistry`); falls back to `NullMirrorAudioSink` if no audio server or device exists.
  4. **Headless / Unsupported Fallback (`NullMirrorAudioSink`)**: Reports `IsAudioOutputActive = false` and `MechanismDescription` clearly without failing `CleanMirrorService.StartAsync`.
- **Host Volume & Mute**: Apply `IsMuted` and `Volume` (`0.0f`–`1.0f`) by scaling `s16le` PCM samples in managed `Span<short>` (with `Math.Clamp` to `[short.MinValue, short.MaxValue]`) inside `CleanMirrorService` or an audio-sink wrapper before `WritePcmAsync`. This gives identical, instant, glitch-free mute/volume across Windows, Linux, and macOS without OS-specific mixer quirks and skips writing/allocating audio buffers when muted!

---

## Patterns to Follow
- **Protocol Parity (`CompanionProtocol.cs` & `CompanionProtocol.kt`)**: Keep DFCP/1 constants and 16-byte `MirrorMediaHeader` identical across C# and Kotlin, backed by byte-level unit tests (`CompanionProtocolTests.cs`, `CompanionProtocolTest.kt`).
- **OS Factory + Native P/Invoke + Fallback (`src/DroidForge.Infrastructure/Usb/`)**: Dispatch `IMirrorAudioSink` via `MirrorAudioSinkFactory.CreateForCurrentPlatform(...)` using `OperatingSystem.IsWindows/IsLinux/IsMacOS()`, `[SupportedOSPlatform(...)]`, zero `unsafe` blocks, and non-fatal fallback (`NullMirrorAudioSink`).
- **Static Stream Parser for Tests (`FfmpegPipeVideoDecoder.ReadBmpStreamAsync`)**: Expose `FfmpegPipeAudioDecoder.ReadPcmStreamAsync` and ADTS/Ogg header builders as `public static` / `internal static` for deterministic tests without spawning real `ffmpeg` or requiring physical Android hardware.
- **Process Safety (`SafeProcessRunner.cs` & `ChildProcessRegistry.cs`)**: Use `ArgumentList` exclusively, `UseShellExecute = false`, `CreateNoWindow = true`, fully-qualified executable path checks, and `IChildProcessRegistry.Track(...)` for any long-lived `ffmpeg` or Linux CLI audio child process.

## Anti-Patterns to Avoid
- **Changing the 16-byte `MirrorMediaHeader` wire layout**: Would break existing `DFCP/1` parsers and tests.
- **Piping raw Opus frames directly to `ffmpeg -f opus -i pipe:0`**: FFmpeg's `opus` demuxer requires Ogg framing (`OggS`/`OpusHead`/`OpusTags`), not raw `MediaCodec` frames.
- **Unsynchronized socket writes in `MirrorServerMain.kt`**: Writing video and audio packets from two threads without a shared `outLock` corrupts the 16-byte `DF` frame stream.
- **Aborting mirroring when audio fails**: Audio permission denial (`CAPTURE_AUDIO_OUTPUT` / SELinux / `AudioRecord` failure) or missing host audio hardware (headless CI) MUST degrade cleanly to video-only mirroring.
- **Bundling native audio libraries (`SDL2.dll`, `portaudio`, `NAudio` Windows-only lock-in)**: Violates `ADR-003` and cross-platform packaging simplicity.
- **Adding `RECORD_AUDIO` to `AndroidManifest.xml`**: Unnecessary for `app_process` (`shell` UID 2000) and degrades Companion APK privacy posture.

---

## Dependencies Identified
| Package | Version | Purpose |
|---------|---------|---------|
| *(None added)* | — | Zero new NuGet or Gradle packages required; `.NET 10` BCL + OS-native P/Invoke (`winmm.dll`, `AudioToolbox`, `libpulse-simple.so.0`/CLI) + user's optional LGPL-2.1 FFmpeg binary suffice. |

---

## Risks
- **Android OEM `REMOTE_SUBMIX` / SELinux Restrictions**: Some OEM ROMs (MIUI/HyperOS, ColorOS, Knox) restrict `CAPTURE_AUDIO_OUTPUT` for `shell` (UID 2000) or mute local device speakers during `REMOTE_SUBMIX` capture. *Mitigation:* Isolate audio capture in a daemon thread with non-fatal fallback (`available: false` status) + clear UI status text, and document physical multi-OEM verification in UAT.
- **A/V Drift Under Backpressure**: If the host audio sink stalls or buffers grow unboundedly, audio latency drifts behind video. *Mitigation:* Bound audio sink ring/queue depth (e.g., max ~150–200 ms) and drop stale queued audio chunks on overflow rather than blocking `ReadMediaPacketsAsync` (which would stall video frames too!).
- **Missing FFmpeg or Headless Audio Device in CI**: Unit/integration tests run on headless Windows/Linux/macOS runners without `ffmpeg` or physical audio hardware. *Mitigation:* Keep FFmpeg optional/injectable (`IMirrorAudioDecoderFactory`), expose `ReadPcmStreamAsync` for in-memory tests, and ensure `IMirrorAudioSink` degrades cleanly to `NullMirrorAudioSink` when no device/daemon is present.
- **No Physical Android Device in Local Sandbox**: Cannot execute live `AudioRecord` / `MediaCodec` end-to-end on hardware locally. *Mitigation:* Verify ADTS header generation, `MirrorOptions` CLI parsing (`--no-audio`, `--audio-codec`), `ConfigPacket` JSON encoding, and `outLock` framing in JVM JUnit tests + `.NET` loop-back tests, and produce an explicit physical-device UAT checklist.

---

## Recommendations for Planning
1. **Plan 2.1 — Protocol, Options & Android `MirrorServerMain` Audio Capture**:
   - Extend `CleanMirrorStartOptions` (`AudioCodec = "aac"`, keeping `IncludeAudio = true`), pass `--no-audio` / `--audio-codec=...` in `AdbMirrorSessionClient.OpenSessionAsync`, and parse them in `MirrorServerMain.MirrorOptions`.
   - Define `MirrorAudioStreamConfig` JSON payload for `MEDIA_KIND_AUDIO` + `MEDIA_FLAG_CONFIG` (`CompanionProtocol.cs` / `CompanionProtocol.kt` helpers + tests).
   - Add synchronized `outLock` + `df-mirror-audio` daemon thread in `MirrorServerMain.kt` (API 29+ `AudioRecord` `REMOTE_SUBMIX` -> `MediaCodec` AAC + 7-byte ADTS header builder, with non-fatal `available: false` fallback).
2. **Plan 2.2 — Host `IMirrorAudioDecoder` (`FfmpegPipeAudioDecoder`) & Cross-Platform `IMirrorAudioSink`**:
   - Add `IMirrorAudioDecoder`, `IMirrorAudioDecoderFactory`, `DecodedAudioChunk`, `IMirrorAudioSink`, and `MirrorAudioSinkStatus` in `DroidForge.Core.Interfaces`.
   - Implement `FfmpegPipeAudioDecoder` (with `IChildProcessRegistry` tracking, `SafeProcessRunner`-parity validation, and `ReadPcmStreamAsync`) + `WindowsWaveOutAudioSink`, `MacOsAudioQueueAudioSink`, `LinuxAudioSink`, `NullMirrorAudioSink`, and `MirrorAudioSinkFactory` in `DroidForge.Infrastructure/Mirror/`.
3. **Plan 2.3 — `CleanMirrorService` Audio Demuxing, Mute/Volume & Device Manager UI Wiring + Tests**:
   - Update `CleanMirrorService` to handle `MirrorMediaKind.Audio` (`ConfigPacket` lazy audio-pipeline startup, bounded queue / non-blocking audio feed so audio never stalls video, `IsAudioActive`, `IsAudioMuted`, `AudioVolume`, `AudioStatusText` / event).
   - Expose embedded mirror audio toggle, live mute button, volume slider, and non-fatal audio status indicator in `DeviceManagerViewModel` & `DeviceManagerView` (without breaking headless Avalonia tests).
   - Add full `.NET` unit/integration tests + Kotlin `MirrorServerMainTest` / `CompanionProtocolTest` coverage.
