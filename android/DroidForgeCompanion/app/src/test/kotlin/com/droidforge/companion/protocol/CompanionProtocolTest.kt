package com.droidforge.companion.protocol

import org.json.JSONObject
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

class CompanionProtocolTest {

    @Test
    fun hexTokenParsingAndHmacProofVerificationWorkCleanly() {
        val hex = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF"
        val token = CompanionProtocol.parseHexToken(hex)
        assertEquals(32, token.size)

        val serverNonce = ByteArray(32) { i -> (i + 1).toByte() }
        val clientNonce = ByteArray(32) { i -> (0xA0 + i).toByte() }

        val proof = CompanionProtocol.computeAuthProof(token, serverNonce, clientNonce, "companion")
        assertEquals(32, proof.size)
        assertTrue(CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "companion", proof))
        assertFalse(CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "mirror", proof))

        proof[0] = (proof[0].toInt() xor 0xFF).toByte()
        assertFalse(CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "companion", proof))
    }

    @Test(expected = IllegalArgumentException::class)
    fun parseHexTokenRejectsInvalidLength() {
        CompanionProtocol.parseHexToken("ABCD")
    }

    @Test
    fun allowlistedRpcVerbsRejectShellAndUnknownMethods() {
        assertTrue(CompanionProtocol.isAllowlistedMethod("companion.ping"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("companion.logs"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("companion.telemetry"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("clipboard.get"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("clipboard.set"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("pim.contacts.export"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("backup.stream"))
        assertTrue(CompanionProtocol.isAllowlistedMethod("mirror.start"))

        assertFalse(CompanionProtocol.isAllowlistedMethod(null))
        assertFalse(CompanionProtocol.isAllowlistedMethod("shell.exec"))
        assertFalse(CompanionProtocol.isAllowlistedMethod("su"))
    }

    @Test
    fun writeAndReadFrameRoundTripsAndMediaHeaderIs16Bytes() {
        val payload = "{\"id\":\"1\"}".toByteArray(Charsets.UTF_8)
        val out = ByteArrayOutputStream()
        CompanionProtocol.writeFrame(out, CompanionProtocol.FRAME_RPC_REQUEST, payload)

        val frame = CompanionProtocol.readFrame(ByteArrayInputStream(out.toByteArray()))
        assertNotNull(frame)
        assertEquals(CompanionProtocol.FRAME_RPC_REQUEST, frame!!.type)
        assertArrayEquals(payload, frame.payload)

        val mediaHdr = CompanionProtocol.encodeMirrorMediaHeader(
            CompanionProtocol.MEDIA_KIND_VIDEO,
            (CompanionProtocol.MEDIA_FLAG_CONFIG.toInt() or CompanionProtocol.MEDIA_FLAG_KEYFRAME.toInt()).toByte(),
            123456789L,
            4096,
        )
        assertEquals(16, mediaHdr.size)
        val bb = ByteBuffer.wrap(mediaHdr).order(ByteOrder.BIG_ENDIAN)
        assertEquals(CompanionProtocol.MIRROR_PACKET_MAGIC, bb.getShort())
        assertEquals(CompanionProtocol.MEDIA_KIND_VIDEO, bb.get())
        assertEquals(0x03.toByte(), bb.get())
        assertEquals(123456789L, bb.getLong())
        assertEquals(4096, bb.getInt())
    }

    @Test
    fun adtsHeaderBuilderMatchesCoreWireBytesAndRejectsInvalidInputs() {
        assertEquals(0, CompanionProtocol.getAdtsSamplingFrequencyIndex(96_000))
        assertEquals(3, CompanionProtocol.getAdtsSamplingFrequencyIndex(48_000))
        assertEquals(4, CompanionProtocol.getAdtsSamplingFrequencyIndex(44_100))
        assertEquals(12, CompanionProtocol.getAdtsSamplingFrequencyIndex(7_350))
        assertEquals(-1, CompanionProtocol.getAdtsSamplingFrequencyIndex(47_999))

        val adtsHeader = CompanionProtocol.buildAdtsHeader(320, 48_000, 2, 2)
        assertArrayEquals(
            byteArrayOf(
                0xFF.toByte(),
                0xF1.toByte(),
                0x4C,
                0x80.toByte(),
                0x28,
                0xFF.toByte(),
                0xFC.toByte(),
            ),
            adtsHeader,
        )

        assertThrows(IllegalArgumentException::class.java) {
            CompanionProtocol.buildAdtsHeader(0)
        }
        assertThrows(IllegalArgumentException::class.java) {
            CompanionProtocol.buildAdtsHeader(8185)
        }
        assertThrows(IllegalArgumentException::class.java) {
            CompanionProtocol.buildAdtsHeader(320, sampleRateHz = 47_999)
        }
        assertThrows(IllegalArgumentException::class.java) {
            CompanionProtocol.buildAdtsHeader(320, channels = 0)
        }
        assertThrows(IllegalArgumentException::class.java) {
            CompanionProtocol.buildAdtsHeader(320, channels = 8)
        }
        assertThrows(IllegalArgumentException::class.java) {
            CompanionProtocol.buildAdtsHeader(320, audioObjectType = 5)
        }
    }

    @Test
    fun encodeAudioConfigJsonSerializesAvailableAndUnavailablePayloads() {
        val availableBytes = CompanionProtocol.encodeAudioConfigJson(available = true)
        val availableJson = JSONObject(String(availableBytes, Charsets.UTF_8))
        assertTrue(availableJson.getBoolean("available"))
        assertEquals(CompanionProtocol.AUDIO_CODEC_AAC, availableJson.getString("codec"))
        assertEquals(CompanionProtocol.AUDIO_FRAMING_ADTS, availableJson.getString("framing"))
        assertEquals(CompanionProtocol.DEFAULT_AUDIO_SAMPLE_RATE, availableJson.getInt("sampleRate"))
        assertEquals(CompanionProtocol.DEFAULT_AUDIO_CHANNELS, availableJson.getInt("channels"))
        assertEquals(CompanionProtocol.DEFAULT_AUDIO_BITS_PER_SAMPLE, availableJson.getInt("bitsPerSample"))
        assertFalse(availableJson.has("reason"))

        val unavailableBytes = CompanionProtocol.encodeAudioConfigJson(
            available = false,
            reason = "CAPTURE_AUDIO_OUTPUT denied",
        )
        val unavailableJson = JSONObject(String(unavailableBytes, Charsets.UTF_8))
        assertFalse(unavailableJson.getBoolean("available"))
        assertEquals("CAPTURE_AUDIO_OUTPUT denied", unavailableJson.getString("reason"))

        val blankReasonBytes = CompanionProtocol.encodeAudioConfigJson(
            available = false,
            reason = "   ",
        )
        val blankReasonJson = JSONObject(String(blankReasonBytes, Charsets.UTF_8))
        assertFalse(blankReasonJson.getBoolean("available"))
        assertFalse(blankReasonJson.has("reason"))
    }
}
