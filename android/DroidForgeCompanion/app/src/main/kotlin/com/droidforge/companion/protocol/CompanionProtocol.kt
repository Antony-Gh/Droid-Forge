package com.droidforge.companion.protocol

import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.GeneralSecurityException
import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Clean-room Kotlin implementation of the DroidForge Companion & Mirroring Protocol (DFCP v1).
 * Matches `DroidForge.Core.Protocols.CompanionProtocol` byte-for-byte.
 */
object CompanionProtocol {

    const val PROTOCOL_VERSION = "DFCP/1"
    const val COMPANION_SOCKET_NAME = "droidforge_companion"
    const val MIRROR_SOCKET_NAME = "droidforge_mirror"

    const val MAX_CONTROL_FRAME_BYTES = 16 * 1024 * 1024
    const val MAX_BINARY_CHUNK_BYTES = 4 * 1024 * 1024
    const val MAX_MEDIA_PACKET_BYTES = 64 * 1024 * 1024
    const val MAX_CONTROL_TEXT_BYTES = 64 * 1024
    const val BACKUP_STREAM_CHUNK_SIZE = 512 * 1024

    const val TOKEN_BYTE_LENGTH = 32
    const val TOKEN_HEX_LENGTH = 64

    const val FRAME_HELLO_CHALLENGE: Byte = 0x01
    const val FRAME_AUTH_PROOF: Byte = 0x02
    const val FRAME_AUTH_ACK: Byte = 0x03
    const val FRAME_RPC_REQUEST: Byte = 0x10
    const val FRAME_RPC_RESPONSE: Byte = 0x11
    const val FRAME_RPC_EVENT: Byte = 0x12
    const val FRAME_BINARY_CHUNK: Byte = 0x20
    val FRAME_CLOSE: Byte = 0xFF.toByte()

    const val MIRROR_PACKET_MAGIC: Short = 0x4446 // "DF"
    const val MIRROR_MEDIA_HEADER_SIZE = 16
    const val MEDIA_KIND_VIDEO: Byte = 0x01
    const val MEDIA_KIND_AUDIO: Byte = 0x02
    const val MEDIA_FLAG_CONFIG: Byte = 0x01
    const val MEDIA_FLAG_KEYFRAME: Byte = 0x02

    const val CONTROL_TOUCH: Byte = 0x01
    const val CONTROL_KEY: Byte = 0x02
    const val CONTROL_TEXT: Byte = 0x03
    const val CONTROL_SET_CLIPBOARD: Byte = 0x04
    const val CONTROL_SET_DISPLAY_POWER: Byte = 0x05

    private val ALLOWLISTED_RPC_METHODS: Set<String> = setOf(
        "companion.ping",
        "companion.capabilities",
        "pim.contacts.export",
        "pim.calllog.export",
        "pim.sms.export",
        "backup.roots",
        "backup.stream",
        "mirror.start",
        "mirror.stop",
    )

    fun isAllowlistedMethod(method: String?): Boolean =
        method != null && ALLOWLISTED_RPC_METHODS.contains(method)

    fun isKnownFrameType(type: Byte): Boolean =
        type == FRAME_HELLO_CHALLENGE ||
            type == FRAME_AUTH_PROOF ||
            type == FRAME_AUTH_ACK ||
            type == FRAME_RPC_REQUEST ||
            type == FRAME_RPC_RESPONSE ||
            type == FRAME_RPC_EVENT ||
            type == FRAME_BINARY_CHUNK ||
            type == FRAME_CLOSE

    fun parseHexToken(hex: String?): ByteArray {
        requireNotNull(hex) { "Token cannot be null." }
        val trimmed = hex.trim()
        require(trimmed.length == TOKEN_HEX_LENGTH) {
            "Companion token must be 64 hexadecimal characters."
        }
        return ByteArray(TOKEN_BYTE_LENGTH) { index ->
            val hi = Character.digit(trimmed[index * 2], 16)
            val lo = Character.digit(trimmed[index * 2 + 1], 16)
            require(hi >= 0 && lo >= 0) { "Invalid hexadecimal character in companion token." }
            ((hi shl 4) or lo).toByte()
        }
    }

    fun computeAuthProof(
        tokenBytes: ByteArray,
        serverNonce: ByteArray,
        clientNonce: ByteArray,
        purpose: String,
    ): ByteArray {
        require(tokenBytes.size == TOKEN_BYTE_LENGTH) { "Token must be 32 bytes." }
        require(serverNonce.isNotEmpty() && clientNonce.isNotEmpty()) { "Nonces cannot be empty." }
        require(purpose.isNotBlank()) { "Purpose cannot be empty." }

        return try {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(tokenBytes, "HmacSHA256"))
            mac.update(serverNonce)
            mac.update(clientNonce)
            mac.update(purpose.toByteArray(Charsets.UTF_8))
            mac.doFinal()
        } catch (ex: GeneralSecurityException) {
            throw IllegalStateException("HMAC-SHA256 unavailable.", ex)
        }
    }

    fun verifyAuthProof(
        tokenBytes: ByteArray,
        serverNonce: ByteArray,
        clientNonce: ByteArray,
        purpose: String,
        candidateProof: ByteArray?,
    ): Boolean {
        if (candidateProof == null || candidateProof.size != TOKEN_BYTE_LENGTH) {
            return false
        }
        val expected = computeAuthProof(tokenBytes, serverNonce, clientNonce, purpose)
        return MessageDigest.isEqual(expected, candidateProof)
    }

    @Throws(IOException::class)
    fun writeFrame(out: OutputStream, type: Byte, payload: ByteArray?) {
        require(isKnownFrameType(type)) { "Unknown frame type." }
        val safePayload = payload ?: ByteArray(0)
        val maxPayload = if (type == FRAME_BINARY_CHUNK) {
            MAX_BINARY_CHUNK_BYTES
        } else {
            MAX_CONTROL_FRAME_BYTES - 1
        }
        require(safePayload.size <= maxPayload) {
            "Frame payload exceeds limit: ${safePayload.size}"
        }

        val totalLen = 1 + safePayload.size
        val header = ByteBuffer.allocate(5).order(ByteOrder.BIG_ENDIAN)
            .putInt(totalLen)
            .put(type)
            .array()
        out.write(header)
        if (safePayload.isNotEmpty()) {
            out.write(safePayload)
        }
        out.flush()
    }

    @Throws(IOException::class)
    fun readFrame(input: InputStream): Frame? {
        val header = readExactOrNull(input, 5) ?: return null
        val buf = ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN)
        val totalLen = buf.getInt()
        val type = buf.get()
        if (totalLen < 1 || totalLen > MAX_CONTROL_FRAME_BYTES) {
            throw IOException("Companion frame length outside bounds: $totalLen")
        }
        if (!isKnownFrameType(type)) {
            throw IOException(String.format("Unknown companion frame type 0x%02X", type))
        }
        val payloadLen = totalLen - 1
        if (type == FRAME_BINARY_CHUNK && payloadLen > MAX_BINARY_CHUNK_BYTES) {
            throw IOException("BinaryChunk payload exceeds limit: $payloadLen")
        }
        val payload = if (payloadLen == 0) ByteArray(0) else readExactOrThrow(input, payloadLen)
        return Frame(type, payload)
    }

    fun encodeMirrorMediaHeader(
        kind: Byte,
        flags: Byte,
        ptsMicroseconds: Long,
        payloadSize: Int,
    ): ByteArray {
        require(kind == MEDIA_KIND_VIDEO || kind == MEDIA_KIND_AUDIO) {
            "Invalid mirror media kind."
        }
        require(
            (flags.toInt() and 0x03.inv()) == 0 &&
                ptsMicroseconds >= 0L &&
                payloadSize in 0..MAX_MEDIA_PACKET_BYTES,
        ) {
            "Invalid mirror media header fields."
        }
        return ByteBuffer.allocate(MIRROR_MEDIA_HEADER_SIZE)
            .order(ByteOrder.BIG_ENDIAN)
            .putShort(MIRROR_PACKET_MAGIC)
            .put(kind)
            .put(flags)
            .putLong(ptsMicroseconds)
            .putInt(payloadSize)
            .array()
    }

    fun toLowerHex(bytes: ByteArray): String = buildString(bytes.size * 2) {
        for (b in bytes) {
            val value = b.toInt() and 0xFF
            append(Character.forDigit(value ushr 4, 16))
            append(Character.forDigit(value and 0x0F, 16))
        }
    }

    @Throws(IOException::class)
    private fun readExactOrNull(input: InputStream, length: Int): ByteArray? {
        val buffer = ByteArray(length)
        var offset = 0
        while (offset < length) {
            val n = input.read(buffer, offset, length - offset)
            if (n < 0) {
                if (offset == 0) {
                    return null
                }
                throw EOFException("Truncated companion frame header.")
            }
            offset += n
        }
        return buffer
    }

    @Throws(IOException::class)
    private fun readExactOrThrow(input: InputStream, length: Int): ByteArray {
        val buffer = ByteArray(length)
        var offset = 0
        while (offset < length) {
            val n = input.read(buffer, offset, length - offset)
            if (n < 0) {
                throw EOFException("Truncated companion frame payload.")
            }
            offset += n
        }
        return buffer
    }

    data class Frame(val type: Byte, val payload: ByteArray) {
        override fun equals(other: Any?): Boolean =
            this === other || (other is Frame && type == other.type && payload.contentEquals(other.payload))

        override fun hashCode(): Int = 31 * type.toInt() + payload.contentHashCode()
    }
}
