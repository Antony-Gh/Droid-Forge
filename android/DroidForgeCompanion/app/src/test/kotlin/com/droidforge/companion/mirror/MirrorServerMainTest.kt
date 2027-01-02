package com.droidforge.companion.mirror

import com.droidforge.companion.protocol.CompanionProtocol
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.atomic.AtomicReference
import kotlin.concurrent.thread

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

    @Test
    fun mirrorOptionsParseHandlesAudioFlagsAndDefaults() {
        val defaults = MirrorServerMain.MirrorOptions.parse(emptyArray())
        assertTrue(defaults.includeAudio)
        assertEquals(CompanionProtocol.AUDIO_CODEC_AAC, defaults.audioCodec)

        val disabled = MirrorServerMain.MirrorOptions.parse(
            arrayOf("--no-audio", "--audio-codec=AAC"),
        )
        assertFalse(disabled.includeAudio)
        assertEquals(CompanionProtocol.AUDIO_CODEC_AAC, disabled.audioCodec)

        val reEnabledWithAac = MirrorServerMain.MirrorOptions.parse(
            arrayOf("--no-audio", "--audio", "--audio-codec=aac"),
        )
        assertTrue(reEnabledWithAac.includeAudio)
        assertEquals(CompanionProtocol.AUDIO_CODEC_AAC, reEnabledWithAac.audioCodec)
    }

    @Test
    fun writeMirrorMediaPacketIsAtomicUnderConcurrentVideoAndAudioWrites() {
        val out = ByteArrayOutputStream()
        val outLock = Any()
        val startGate = CountDownLatch(1)
        val threadError = AtomicReference<Throwable?>(null)

        val videoWriter = thread(start = true) {
            try {
                startGate.await()
                for (i in 0 until 100) {
                    val payload = ByteArray(128 + i) { (i and 0xFF).toByte() }
                    CompanionProtocol.writeMirrorMediaPacket(
                        out = out,
                        outLock = outLock,
                        kind = CompanionProtocol.MEDIA_KIND_VIDEO,
                        flags = CompanionProtocol.MEDIA_FLAG_KEYFRAME,
                        ptsMicroseconds = i * 16_666L,
                        payload = payload,
                    )
                }
            } catch (t: Throwable) {
                threadError.compareAndSet(null, t)
            }
        }

        val audioWriter = thread(start = true) {
            try {
                startGate.await()
                for (i in 0 until 100) {
                    val rawAac = ByteArray(200 + i) { ((i + 17) and 0xFF).toByte() }
                    val adts = CompanionProtocol.buildAdtsHeader(rawAac.size)
                    CompanionProtocol.writeMirrorMediaPacket(
                        out = out,
                        outLock = outLock,
                        kind = CompanionProtocol.MEDIA_KIND_AUDIO,
                        flags = 0.toByte(),
                        ptsMicroseconds = i * 21_333L,
                        payload = rawAac,
                        prefix = adts,
                    )
                }
            } catch (t: Throwable) {
                threadError.compareAndSet(null, t)
            }
        }

        startGate.countDown()
        videoWriter.join(10_000)
        audioWriter.join(10_000)
        assertFalse(videoWriter.isAlive)
        assertFalse(audioWriter.isAlive)
        assertNull(threadError.get())

        val bytes = out.toByteArray()
        val buf = ByteBuffer.wrap(bytes).order(ByteOrder.BIG_ENDIAN)
        var videoCount = 0
        var audioCount = 0
        while (buf.hasRemaining()) {
            assertTrue(buf.remaining() >= CompanionProtocol.MIRROR_MEDIA_HEADER_SIZE)
            assertEquals(CompanionProtocol.MIRROR_PACKET_MAGIC, buf.getShort())
            val kind = buf.get()
            val flags = buf.get()
            val pts = buf.getLong()
            val payloadSize = buf.getInt()
            assertTrue(pts >= 0L)
            assertTrue(payloadSize > 0)
            assertTrue(buf.remaining() >= payloadSize)
            val payload = ByteArray(payloadSize)
            buf.get(payload)
            when (kind) {
                CompanionProtocol.MEDIA_KIND_VIDEO -> {
                    assertEquals(CompanionProtocol.MEDIA_FLAG_KEYFRAME, flags)
                    videoCount++
                }
                CompanionProtocol.MEDIA_KIND_AUDIO -> {
                    assertEquals(0.toByte(), flags)
                    assertTrue(payload.size > CompanionProtocol.ADTS_HEADER_SIZE)
                    assertEquals(0xFF.toByte(), payload[0])
                    assertEquals(0xF1.toByte(), payload[1])
                    audioCount++
                }
                else -> throw AssertionError("Unexpected DFCP media kind: $kind")
            }
        }

        assertEquals(100, videoCount)
        assertEquals(100, audioCount)
    }

    @Test
    fun audioUnavailableConfigPacketFramesCleanlyWithNonFatalReason() {
        val out = ByteArrayOutputStream()
        val outLock = Any()
        val configPayload = CompanionProtocol.encodeAudioConfigJson(
            available = false,
            reason = "REMOTE_SUBMIX denied",
        )

        CompanionProtocol.writeMirrorMediaPacket(
            out = out,
            outLock = outLock,
            kind = CompanionProtocol.MEDIA_KIND_AUDIO,
            flags = CompanionProtocol.MEDIA_FLAG_CONFIG,
            ptsMicroseconds = 0L,
            payload = configPayload,
        )

        val buf = ByteBuffer.wrap(out.toByteArray()).order(ByteOrder.BIG_ENDIAN)
        assertEquals(CompanionProtocol.MIRROR_PACKET_MAGIC, buf.getShort())
        assertEquals(CompanionProtocol.MEDIA_KIND_AUDIO, buf.get())
        assertEquals(CompanionProtocol.MEDIA_FLAG_CONFIG, buf.get())
        assertEquals(0L, buf.getLong())
        val payloadSize = buf.getInt()
        assertEquals(configPayload.size, payloadSize)

        val decodedPayload = ByteArray(payloadSize)
        buf.get(decodedPayload)
        assertFalse(buf.hasRemaining())

        val json = JSONObject(String(decodedPayload, Charsets.UTF_8))
        assertFalse(json.getBoolean("available"))
        assertEquals("REMOTE_SUBMIX denied", json.getString("reason"))
    }

    @Test
    fun mirrorOptionsRejectsOpusAndUnknownAudioCodecsWithoutFallback_AndAudioConfigEncodesNonDefaults() {
        for (badCodec in listOf("opus", "unknown", "mp3", "")) {
            var thrown: IllegalArgumentException? = null
            try {
                MirrorServerMain.MirrorOptions.parse(arrayOf("--audio", "--audio-codec=$badCodec"))
            } catch (ex: IllegalArgumentException) {
                thrown = ex
            }
            assertNotNull("Expected IllegalArgumentException for --audio-codec=$badCodec", thrown)
            assertTrue(thrown!!.message!!.contains("Only 'aac'", ignoreCase = false))
        }

        val configPayload = CompanionProtocol.encodeAudioConfigJson(
            available = true,
            codec = CompanionProtocol.AUDIO_CODEC_AAC,
            framing = CompanionProtocol.AUDIO_FRAMING_ADTS,
            sampleRateHz = 44_100,
            channels = 1,
            bitsPerSample = 16,
            reason = "custom-rate",
        )
        val json = JSONObject(String(configPayload, Charsets.UTF_8))
        assertTrue(json.getBoolean("available"))
        assertEquals(CompanionProtocol.AUDIO_CODEC_AAC, json.getString("codec"))
        assertEquals(CompanionProtocol.AUDIO_FRAMING_ADTS, json.getString("framing"))
        assertEquals(44_100, json.getInt("sampleRate"))
        assertEquals(1, json.getInt("channels"))
        assertEquals(16, json.getInt("bitsPerSample"))
        assertEquals("custom-rate", json.getString("reason"))
    }

    @Test
    fun resolveDisplayStrategyOrder_PrioritizesVirtualDisplayOnAndroid14PlusAndSurfaceControlEarlier() {
        assertEquals(
            listOf(
                MirrorServerMain.MirrorDisplayStrategy.SURFACE_CONTROL,
                MirrorServerMain.MirrorDisplayStrategy.VIRTUAL_DISPLAY,
            ),
            MirrorServerMain.resolveDisplayStrategyOrder(33),
        )
        assertEquals(
            listOf(
                MirrorServerMain.MirrorDisplayStrategy.VIRTUAL_DISPLAY,
                MirrorServerMain.MirrorDisplayStrategy.SURFACE_CONTROL,
            ),
            MirrorServerMain.resolveDisplayStrategyOrder(34),
        )
        assertEquals(
            listOf(
                MirrorServerMain.MirrorDisplayStrategy.VIRTUAL_DISPLAY,
                MirrorServerMain.MirrorDisplayStrategy.SURFACE_CONTROL,
            ),
            MirrorServerMain.resolveDisplayStrategyOrder(35),
        )
    }

    @Test
    fun partitionTextForInjection_SplitsAsciiAndArabicOrEmojiSegmentsCleanly() {
        val segments = MirrorServerMain.partitionTextForInjection("Hi مرحبا! 😀") { ch ->
            ch.code in 0x20..0x7E
        }

        assertEquals(4, segments.size)
        assertEquals(MirrorServerMain.TextInjectionSegment("Hi ", true), segments[0])
        assertEquals(MirrorServerMain.TextInjectionSegment("مرحبا", false), segments[1])
        assertEquals(MirrorServerMain.TextInjectionSegment("! ", true), segments[2])
        assertEquals(MirrorServerMain.TextInjectionSegment("😀", false), segments[3])
    }

    @Test
    fun mirrorOptionsParseVirtualDisplaySpecClampsAndRejectsMalformedSpecs() {
        val autoOpts = MirrorServerMain.MirrorOptions.parse(arrayOf("--new-display=auto"))
        assertNotNull(autoOpts.virtualDisplaySpec)
        assertEquals(1280, autoOpts.virtualDisplaySpec!!.width)
        assertEquals(720, autoOpts.virtualDisplaySpec!!.height)
        assertEquals(240, autoOpts.virtualDisplaySpec!!.densityDpi)

        val customOpts = MirrorServerMain.MirrorOptions.parse(arrayOf("--new-display=1920x1080/320"))
        assertNotNull(customOpts.virtualDisplaySpec)
        assertEquals(1920, customOpts.virtualDisplaySpec!!.width)
        assertEquals(1080, customOpts.virtualDisplaySpec!!.height)
        assertEquals(320, customOpts.virtualDisplaySpec!!.densityDpi)

        assertNull(MirrorServerMain.MirrorOptions.parseNewDisplaySpec("bad;rm"))
        assertNull(MirrorServerMain.MirrorOptions.parseNewDisplaySpec(""))
    }
}
