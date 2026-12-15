# DroidForge Companion & Clean-Room Mirroring Protocol (`DFCP v1`)

> Status: **Accepted (Milestone 1 — 2026-12-15)** · Governed by [ADR-003, ADR-008 & ADR-009](../research/competitive-analysis/decision-records.md).

## 1. Overview & Trust Boundaries

DroidForge uses a single unified first-party Android APK (`com.droidforge.companion`) that exposes two strictly separated, authenticated loopback sockets—never exposing LAN ports or arbitrary shell execution:

1. **Companion App Service (`localabstract:droidforge_companion`):** Runs inside the Android app UID using explicit Android runtime permissions (`READ_CONTACTS`, `READ_CALL_LOG`, `READ_SMS`, scoped storage / `MANAGE_EXTERNAL_STORAGE` when granted) for structured Contacts, Call Logs, SMS, Backup/Restore streaming, and device capability inspection.
2. **Embedded Mirroring Server (`localabstract:droidforge_mirror`):** Runs via `adb -s <serial> shell CLASSPATH=<base_apk> app_process / com.droidforge.companion.mirror.MirrorServerMain` (ADB `shell` UID 2000) for zero-prompt screen/audio capture and input injection.

All host-side protocol framing, constants, tokens, and allowlisted RPC verbs are implemented in pure `.NET 10` inside `DroidForge.Core.Protocols`.

---

## 2. Connection Establishment & Authentication

1. **Pre-Flight Package Verification (`DF-REQ-08`)**: Host calls `ICompanionVerificationService.InspectCompanionAsync(...)` and verifies `CompanionVerificationState.Verified` against the pinned X.509 SHA-256 certificate digest before starting or connecting to either service.
2. **Loopback Forwarding**: Host reserves an ephemeral loopback port via `adb -s <serial> forward tcp:0 localabstract:<socket_name>` (`127.0.0.1:<port>` only).
3. **Ephemeral 256-Bit Session Secret (`CompanionToken`)**:
   - Generated per session using `RandomNumberGenerator` (32 bytes / 64 hex chars).
   - Delivered to the device service exclusively through ADB-restricted intent extra or `StandardInputText` (never logged, never stored in SQLite).
4. **Challenge-Response Handshake**:
   - Server immediately emits a `HelloChallenge` frame containing a 32-byte server nonce + protocol version (`DFCP/1`).
   - Host replies with `AuthProof` = `HMAC-SHA256(CompanionToken, serverNonce || clientNonce || sessionPurpose)`.
   - Server validates `AuthProof` using constant-time comparison before accepting any RPC or streaming media packets.

---

## 3. Control Frame Wire Format (`CompanionFrameCodec`)

Every control message on `droidforge_companion` (and JSON metadata control messages) uses a big-endian framed envelope:

```text
+--------+--------+------------------+
| Length |  Type  |   UTF-8 Payload  |
| 4 B BE |  1 B   |   (Length - 1)   |
+--------+--------+------------------+
```

- **Minimum `Length`:** `1` (empty payload with valid 1-byte `Type`).
- **Maximum Control `Length`:** `16 MiB` (`16 * 1024 * 1024` bytes). Any frame outside `[1, MaxControlFrameBytes]` is rejected immediately with `ErrorCode.ValidationFailed` or `ErrorCode.MalformedOutput`.
- **Defined Frame Types (`CompanionFrameType`):**
  - `0x01` `HelloChallenge`
  - `0x02` `AuthProof`
  - `0x03` `AuthAck`
  - `0x10` `RpcRequest`
  - `0x11` `RpcResponse`
  - `0x12` `RpcEvent`
  - `0x20` `BinaryChunk` (bounded ≤ `4 MiB` per chunk for streamed backup files)
  - `0xFF` `Close`

---

## 4. Allowlisted Companion RPC Verbs (`CompanionRpcMethod`)

Only explicitly allowlisted method names are accepted. Unknown verbs, whitespace, control characters, and shell/command verbs (`shell`, `exec`, `su`, `sh`) are unconditionally rejected:

| Method | Lock Mode | Purpose |
| :--- | :--- | :--- |
| `companion.ping` | `Shared` | Verify live authenticated channel and measure RTT |
| `companion.capabilities` | `Shared` | Query granted Android permissions, SDK level, and supported codecs |
| `pim.contacts.export` | `Shared` | Export structured contacts JSON (`ContactsContract`) |
| `pim.calllog.export` | `Shared` | Export structured call history JSON (`CallLog.Calls`) |
| `pim.sms.export` | `Shared` | Export structured SMS/MMS metadata JSON (`Telephony.Sms`) |
| `backup.roots` | `Shared` | Enumerate user-accessible storage/media collections |
| `backup.stream` | `Exclusive` | Stream verifiable file/collection chunks with SHA-256 digests |
| `mirror.start` | `Exclusive` | Negotiate display ID, max size, FPS, bitrate, codec, and audio |
| `mirror.stop` | `Exclusive` | Gracefully stop active mirroring session |

---

## 5. Mirroring Binary Media & Control Streams (`MirrorBinaryHeader`)

### 5.1 Video & Audio Media Packet Header (16 bytes, Big-Endian)

```text
+-------+-------+-------+--------------------+-------------------+
| Magic | Kind  | Flags |   PTS (us, i64)    | PayloadSize (u32) |
| 2 B   | 1 B   | 1 B   |        8 B         |       4 B         |
+-------+-------+-------+--------------------+-------------------+
```
- **Magic:** `0x44 0x46` (`"DF"`).
- **Stream Kind (`MirrorMediaKind`):** `0x01` Video, `0x02` Audio.
- **Flags (`MirrorMediaFlags`):** `0x01` Config/Codec Extra Data (`SPS`/`PPS`/DecoderConfig), `0x02` KeyFrame (`IDR`).
- **Bounds:** `PayloadSize` ≤ `64 MiB` (`64 * 1024 * 1024`), non-negative PTS (`>= 0`).

### 5.2 Host → Device Input Control Messages (`MirrorControlCodec`)

Fixed big-endian compact binary messages (max 64 KiB text/clipboard payload):

- **`0x01` Touch (`22 bytes`):** `[Type:1][Action:1][PointerId:8][NormalizedX:u16][NormalizedY:u16][Width:u16][Height:u16][Pressure:u16][Buttons:u16]`
  - Normalized coordinates are validated as `0..65535` (mapping `[0.0, 1.0]`).
- **`0x02` Key (`13 bytes`):** `[Type:1][Action:1][AndroidKeyCode:i32][Repeat:u16][MetaState:i32][Flags:u8]`
- **`0x03` Text (`5 + N bytes`):** `[Type:1][Utf8Len:u32][Utf8Bytes:N]` (`N <= 65536`)
- **`0x04` SetClipboard (`6 + N bytes`):** `[Type:1][PasteFlag:1][Utf8Len:u32][Utf8Bytes:N]` (`N <= 65536`)
- **`0x05` SetDisplayPower (`2 bytes`):** `[Type:1][PowerOn:1]` (`0` or `1`)
