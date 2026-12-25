package com.droidforge.companion.data

import com.droidforge.companion.protocol.CompanionProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class CompanionDataExporterTest {

    @Test
    fun audioCodecMappingOnlyAdvertisesSupportedAacCodec() {
        assertEquals(
            CompanionProtocol.AUDIO_CODEC_AAC,
            CompanionDataExporter.mapEncoderMimeToCodec("audio/mp4a-latm", video = false),
        )
        assertNull(CompanionDataExporter.mapEncoderMimeToCodec("audio/opus", video = false))
        assertNull(CompanionDataExporter.mapEncoderMimeToCodec("audio/flac", video = false))
    }

    @Test
    fun videoCodecMappingSupportsH264H265AndAv1() {
        assertEquals("h264", CompanionDataExporter.mapEncoderMimeToCodec("video/avc", video = true))
        assertEquals("h265", CompanionDataExporter.mapEncoderMimeToCodec("video/hevc", video = true))
        assertEquals("av1", CompanionDataExporter.mapEncoderMimeToCodec("video/av01", video = true))
        assertNull(CompanionDataExporter.mapEncoderMimeToCodec("video/x-vnd.on2.vp8", video = true))
    }
}
