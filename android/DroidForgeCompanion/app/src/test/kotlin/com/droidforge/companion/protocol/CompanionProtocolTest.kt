package com.droidforge.companion.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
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
}
