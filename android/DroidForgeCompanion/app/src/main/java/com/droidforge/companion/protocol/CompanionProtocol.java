package com.droidforge.companion.protocol;

import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.Set;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/**
 * Clean-room Java implementation of the DroidForge Companion &amp; Mirroring Protocol (DFCP v1).
 * Matches {@code DroidForge.Core.Protocols.CompanionProtocol} byte-for-byte.
 */
public final class CompanionProtocol {

    public static final String PROTOCOL_VERSION = "DFCP/1";
    public static final String COMPANION_SOCKET_NAME = "droidforge_companion";
    public static final String MIRROR_SOCKET_NAME = "droidforge_mirror";

    public static final int MAX_CONTROL_FRAME_BYTES = 16 * 1024 * 1024;
    public static final int MAX_BINARY_CHUNK_BYTES = 4 * 1024 * 1024;
    public static final int MAX_MEDIA_PACKET_BYTES = 64 * 1024 * 1024;
    public static final int MAX_CONTROL_TEXT_BYTES = 64 * 1024;
    public static final int BACKUP_STREAM_CHUNK_SIZE = 512 * 1024;

    public static final int TOKEN_BYTE_LENGTH = 32;
    public static final int TOKEN_HEX_LENGTH = 64;

    public static final byte FRAME_HELLO_CHALLENGE = 0x01;
    public static final byte FRAME_AUTH_PROOF = 0x02;
    public static final byte FRAME_AUTH_ACK = 0x03;
    public static final byte FRAME_RPC_REQUEST = 0x10;
    public static final byte FRAME_RPC_RESPONSE = 0x11;
    public static final byte FRAME_RPC_EVENT = 0x12;
    public static final byte FRAME_BINARY_CHUNK = 0x20;
    public static final byte FRAME_CLOSE = (byte) 0xFF;

    public static final short MIRROR_PACKET_MAGIC = 0x4446; // "DF"
    public static final int MIRROR_MEDIA_HEADER_SIZE = 16;
    public static final byte MEDIA_KIND_VIDEO = 0x01;
    public static final byte MEDIA_KIND_AUDIO = 0x02;
    public static final byte MEDIA_FLAG_CONFIG = 0x01;
    public static final byte MEDIA_FLAG_KEYFRAME = 0x02;

    public static final byte CONTROL_TOUCH = 0x01;
    public static final byte CONTROL_KEY = 0x02;
    public static final byte CONTROL_TEXT = 0x03;
    public static final byte CONTROL_SET_CLIPBOARD = 0x04;
    public static final byte CONTROL_SET_DISPLAY_POWER = 0x05;

    private static final Set<String> ALLOWLISTED_RPC_METHODS = Collections.unmodifiableSet(
        new HashSet<>(Arrays.asList(
            "companion.ping",
            "companion.capabilities",
            "pim.contacts.export",
            "pim.calllog.export",
            "pim.sms.export",
            "backup.roots",
            "backup.stream",
            "mirror.start",
            "mirror.stop"
        ))
    );

    private CompanionProtocol() {
    }

    public static boolean isAllowlistedMethod(String method) {
        return method != null && ALLOWLISTED_RPC_METHODS.contains(method);
    }

    public static boolean isKnownFrameType(byte type) {
        return type == FRAME_HELLO_CHALLENGE
            || type == FRAME_AUTH_PROOF
            || type == FRAME_AUTH_ACK
            || type == FRAME_RPC_REQUEST
            || type == FRAME_RPC_RESPONSE
            || type == FRAME_RPC_EVENT
            || type == FRAME_BINARY_CHUNK
            || type == FRAME_CLOSE;
    }

    public static byte[] parseHexToken(String hex) {
        if (hex == null) {
            throw new IllegalArgumentException("Token cannot be null.");
        }
        String trimmed = hex.trim();
        if (trimmed.length() != TOKEN_HEX_LENGTH) {
            throw new IllegalArgumentException("Companion token must be 64 hexadecimal characters.");
        }
        byte[] result = new byte[TOKEN_BYTE_LENGTH];
        for (int i = 0; i < TOKEN_BYTE_LENGTH; i++) {
            int hi = Character.digit(trimmed.charAt(i * 2), 16);
            int lo = Character.digit(trimmed.charAt(i * 2 + 1), 16);
            if (hi < 0 || lo < 0) {
                throw new IllegalArgumentException("Invalid hexadecimal character in companion token.");
            }
            result[i] = (byte) ((hi << 4) | lo);
        }
        return result;
    }

    public static byte[] computeAuthProof(byte[] tokenBytes, byte[] serverNonce, byte[] clientNonce, String purpose) {
        if (tokenBytes == null || tokenBytes.length != TOKEN_BYTE_LENGTH) {
            throw new IllegalArgumentException("Token must be 32 bytes.");
        }
        if (serverNonce == null || serverNonce.length == 0 || clientNonce == null || clientNonce.length == 0) {
            throw new IllegalArgumentException("Nonces cannot be empty.");
        }
        if (purpose == null || purpose.trim().isEmpty()) {
            throw new IllegalArgumentException("Purpose cannot be empty.");
        }
        try {
            Mac mac = Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(tokenBytes, "HmacSHA256"));
            mac.update(serverNonce);
            mac.update(clientNonce);
            mac.update(purpose.getBytes(StandardCharsets.UTF_8));
            return mac.doFinal();
        } catch (GeneralSecurityException ex) {
            throw new IllegalStateException("HMAC-SHA256 unavailable.", ex);
        }
    }

    public static boolean verifyAuthProof(
        byte[] tokenBytes,
        byte[] serverNonce,
        byte[] clientNonce,
        String purpose,
        byte[] candidateProof
    ) {
        if (candidateProof == null || candidateProof.length != 32) {
            return false;
        }
        byte[] expected = computeAuthProof(tokenBytes, serverNonce, clientNonce, purpose);
        return MessageDigest.isEqual(expected, candidateProof);
    }

    public static void writeFrame(OutputStream out, byte type, byte[] payload) throws IOException {
        if (!isKnownFrameType(type)) {
            throw new IllegalArgumentException("Unknown frame type.");
        }
        byte[] safePayload = payload == null ? new byte[0] : payload;
        int maxPayload = type == FRAME_BINARY_CHUNK ? MAX_BINARY_CHUNK_BYTES : (MAX_CONTROL_FRAME_BYTES - 1);
        if (safePayload.length > maxPayload) {
            throw new IllegalArgumentException("Frame payload exceeds limit: " + safePayload.length);
        }

        int totalLen = 1 + safePayload.length;
        byte[] header = ByteBuffer.allocate(5).order(ByteOrder.BIG_ENDIAN)
            .putInt(totalLen)
            .put(type)
            .array();
        out.write(header);
        if (safePayload.length > 0) {
            out.write(safePayload);
        }
        out.flush();
    }

    public static Frame readFrame(InputStream in) throws IOException {
        byte[] header = readExactOrNull(in, 5);
        if (header == null) {
            return null;
        }
        ByteBuffer buf = ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN);
        int totalLen = buf.getInt();
        byte type = buf.get();
        if (totalLen < 1 || totalLen > MAX_CONTROL_FRAME_BYTES) {
            throw new IOException("Companion frame length outside bounds: " + totalLen);
        }
        if (!isKnownFrameType(type)) {
            throw new IOException(String.format("Unknown companion frame type 0x%02X", type));
        }
        int payloadLen = totalLen - 1;
        if (type == FRAME_BINARY_CHUNK && payloadLen > MAX_BINARY_CHUNK_BYTES) {
            throw new IOException("BinaryChunk payload exceeds limit: " + payloadLen);
        }
        byte[] payload = payloadLen == 0 ? new byte[0] : readExactOrThrow(in, payloadLen);
        return new Frame(type, payload);
    }

    public static byte[] encodeMirrorMediaHeader(byte kind, byte flags, long ptsMicroseconds, int payloadSize) {
        if (kind != MEDIA_KIND_VIDEO && kind != MEDIA_KIND_AUDIO) {
            throw new IllegalArgumentException("Invalid mirror media kind.");
        }
        if ((flags & ~0x03) != 0 || ptsMicroseconds < 0 || payloadSize < 0 || payloadSize > MAX_MEDIA_PACKET_BYTES) {
            throw new IllegalArgumentException("Invalid mirror media header fields.");
        }
        return ByteBuffer.allocate(MIRROR_MEDIA_HEADER_SIZE)
            .order(ByteOrder.BIG_ENDIAN)
            .putShort(MIRROR_PACKET_MAGIC)
            .put(kind)
            .put(flags)
            .putLong(ptsMicroseconds)
            .putInt(payloadSize)
            .array();
    }

    public static String toLowerHex(byte[] bytes) {
        StringBuilder sb = new StringBuilder(bytes.length * 2);
        for (byte b : bytes) {
            sb.append(Character.forDigit((b >>> 4) & 0xF, 16));
            sb.append(Character.forDigit(b & 0xF, 16));
        }
        return sb.toString();
    }

    private static byte[] readExactOrNull(InputStream in, int length) throws IOException {
        byte[] buffer = new byte[length];
        int offset = 0;
        while (offset < length) {
            int n = in.read(buffer, offset, length - offset);
            if (n < 0) {
                if (offset == 0) {
                    return null;
                }
                throw new EOFException("Truncated companion frame header.");
            }
            offset += n;
        }
        return buffer;
    }

    private static byte[] readExactOrThrow(InputStream in, int length) throws IOException {
        byte[] buffer = new byte[length];
        int offset = 0;
        while (offset < length) {
            int n = in.read(buffer, offset, length - offset);
            if (n < 0) {
                throw new EOFException("Truncated companion frame payload.");
            }
            offset += n;
        }
        return buffer;
    }

    public static final class Frame {
        public final byte type;
        public final byte[] payload;

        public Frame(byte type, byte[] payload) {
            this.type = type;
            this.payload = payload;
        }
    }
}
