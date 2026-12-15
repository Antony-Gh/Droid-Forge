package com.droidforge.companion.mirror

import com.droidforge.companion.protocol.CompanionProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

class MirrorServerMainTest {

    @Test
    fun controlMessageDecodesTouchKeyTextClipboardAndPowerMessages() {
        val touchBuf = ByteBuffer.allocate(22).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_TOUCH)
            .put(0.toByte())
            .putLong(7L)
            .putShort(32768.toShort())
            .putShort(16384.toShort())
            .putShort(1080.toShort())
            .putShort(2400.toShort())
            .putShort(65535.toShort())
            .putShort(1.toShort())

        val touch = MirrorServerMain.ControlMessage.readNext(ByteArrayInputStream(touchBuf.array()))
        assertNotNull(touch)
        assertEquals(CompanionProtocol.CONTROL_TOUCH, touch!!.type)
        assertEquals(7L, touch.pointerId)
        assertEquals(32768, touch.normalizedX)
        assertEquals(1080, touch.screenWidth)
        assertEquals(2400, touch.screenHeight)

        val textBytes = "Hi DF".toByteArray(Charsets.UTF_8)
        val textBuf = ByteBuffer.allocate(5 + textBytes.size).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_TEXT)
            .putInt(textBytes.size)
            .put(textBytes)
        val textMsg = MirrorServerMain.ControlMessage.readNext(ByteArrayInputStream(textBuf.array()))
        assertNotNull(textMsg)
        assertEquals("Hi DF", textMsg!!.text)

        val powerOff = MirrorServerMain.ControlMessage.readNext(
            ByteArrayInputStream(byteArrayOf(CompanionProtocol.CONTROL_SET_DISPLAY_POWER, 0)),
        )
        assertNotNull(powerOff)
        assertFalse(powerOff!!.powerOn)

        val clipBytes = "ClipboardSync".toByteArray(Charsets.UTF_8)
        val clipBuf = ByteBuffer.allocate(6 + clipBytes.size).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_SET_CLIPBOARD)
            .put(1.toByte())
            .putInt(clipBytes.size)
            .put(clipBytes)
        val clipMsg = MirrorServerMain.ControlMessage.readNext(ByteArrayInputStream(clipBuf.array()))
        assertNotNull(clipMsg)
        assertTrue(clipMsg!!.pasteAfterSet)
        assertEquals("ClipboardSync", clipMsg.text)
    }

    @Test
    fun mirrorOptionsParseClampsBoundsAndSupportsH265() {
        val opts = MirrorServerMain.MirrorOptions.parse(
            arrayOf("--max-size=1600", "--fps=90", "--bitrate=14000000", "--codec=H265"),
        )
        assertEquals(1600, opts.maxSize)
        assertEquals(90, opts.maxFps)
        assertEquals(14_000_000, opts.bitrateBps)
        assertEquals("h265", opts.codec)
    }

    @Test(expected = IOException::class)
    fun controlMessageRejectsZeroScreenDimensions() {
        val badTouch = ByteBuffer.allocate(22).order(ByteOrder.BIG_ENDIAN)
            .put(CompanionProtocol.CONTROL_TOUCH)
            .put(0.toByte())
            .putLong(0L)
            .putShort(100.toShort())
            .putShort(100.toShort())
            .putShort(0.toShort())
            .putShort(1920.toShort())
            .putShort(0.toShort())
            .putShort(0.toShort())
        MirrorServerMain.ControlMessage.readNext(ByteArrayInputStream(badTouch.array()))
    }

    @Test
    fun computeScaledSizeAlignsToMultipleOf8AndPreservesAspect() {
        val scaled = MirrorServerMain.computeScaledSize(1080, 2400, 1280)
        assertEquals(1280, scaled.height)
        assertEquals(0, scaled.width % 8)
        assertTrue(scaled.width in 501..599)
    }
}
