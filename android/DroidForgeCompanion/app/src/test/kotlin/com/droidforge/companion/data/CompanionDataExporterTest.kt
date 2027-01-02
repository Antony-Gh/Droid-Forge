package com.droidforge.companion.data

import android.Manifest
import android.os.Build
import com.droidforge.companion.protocol.CompanionProtocol
import com.droidforge.companion.service.CompanionForegroundService
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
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

    @Test
    fun contentUriDetectionAndSafTreeLabelFormattingHandleEdgeCases() {
        assertTrue(CompanionDataExporter.isContentUri("content://com.android.externalstorage.documents/tree/primary%3ADCIM"))
        assertTrue(CompanionDataExporter.isContentUri("  CONTENT://provider/doc/1"))
        assertFalse(CompanionDataExporter.isContentUri("/storage/emulated/0/.AME/file.bin"))

        assertEquals("SAF Folder (DCIM/Camera)", CompanionDataExporter.formatSafTreeLabel("primary:DCIM/Camera"))
        assertEquals("SAF Backup Folder (Root)", CompanionDataExporter.formatSafTreeLabel("primary:"))
        assertEquals("SAF Backup Folder", CompanionDataExporter.formatSafTreeLabel("   "))
    }

    @Test
    fun dfcpLogFilteringShowsAllOrOnlyWarningsAndErrors() {
        val sampleLogs = listOf(
            "12:00:01.000 [I] CompanionForegroundService created",
            "12:00:02.100 [W] DFCP handshake rejected: proof mismatch",
            "12:00:03.250 [E] DFCP RPC 'backup.stream' threw IOException: closed",
        )

        assertEquals(3, CompanionForegroundService.filterLogs(sampleLogs, warningsAndErrorsOnly = false).size)
        val warnErr = CompanionForegroundService.filterLogs(sampleLogs, warningsAndErrorsOnly = true)
        assertEquals(2, warnErr.size)
        assertFalse(warnErr.any { it.contains("[I]") })
    }

    @Test
    fun telemetryMappersFormatBatteryThermalAndPluggedSourcesCleanly() {
        assertEquals("Charging", CompanionDataExporter.mapBatteryStatus(2))
        assertEquals("Full", CompanionDataExporter.mapBatteryStatus(5))
        assertEquals("USB", CompanionDataExporter.mapPluggedSource(2))
        assertEquals("Wireless", CompanionDataExporter.mapPluggedSource(4))
        assertEquals("None", CompanionDataExporter.mapPluggedSource(0))
        assertEquals("Nominal", CompanionDataExporter.mapThermalStatus(0))
        assertEquals("Moderate", CompanionDataExporter.mapThermalStatus(2))
        assertEquals("Unavailable", CompanionDataExporter.mapThermalStatus(null))
    }

    @Test
    fun mediaReadGrantSupportsAndroid14UserSelectedPartialAccess() {
        // Android 12 (API 32) relies on READ_EXTERNAL_STORAGE
        assertTrue(
            CompanionDataExporter.hasMediaReadGrant(32) { it == Manifest.permission.READ_EXTERNAL_STORAGE },
        )
        assertFalse(
            CompanionDataExporter.hasMediaReadGrant(32) { it == Manifest.permission.READ_MEDIA_IMAGES },
        )

        // Android 13 (API 33) requires READ_MEDIA_IMAGES / VIDEO / AUDIO
        assertTrue(
            CompanionDataExporter.hasMediaReadGrant(33) { it == Manifest.permission.READ_MEDIA_VIDEO },
        )
        assertFalse(
            CompanionDataExporter.hasMediaReadGrant(33) { it == Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED },
        )

        // Android 14+ (API 34+) accepts READ_MEDIA_VISUAL_USER_SELECTED partial access
        assertTrue(
            CompanionDataExporter.hasMediaReadGrant(Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                it == Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED
            },
        )
        assertTrue(
            CompanionDataExporter.hasMediaReadGrant(35) {
                it == Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED
            },
        )
    }

    @Test
    fun stopRequestAuthorizationRejectsUnauthenticatedIntentsAndAcceptsSecretOrActiveToken() {
        val activeTokenHex = "0123456789abcdef".repeat(4)
        val activeTokenBytes = CompanionProtocol.parseHexToken(activeTokenHex)
        val expectedSecret = "secret-uuid-value"

        // Unauthenticated spoofing attempts must fail
        assertFalse(
            CompanionForegroundService.isStopRequestAuthorized(
                providedSecret = null,
                providedTokenHex = null,
                expectedSecret = expectedSecret,
                activeTokenBytes = activeTokenBytes,
            ),
        )
        assertFalse(
            CompanionForegroundService.isStopRequestAuthorized(
                providedSecret = "wrong-secret",
                providedTokenHex = "ffffffff".repeat(8),
                expectedSecret = expectedSecret,
                activeTokenBytes = activeTokenBytes,
            ),
        )

        // Matching process-internal secret or matching active DFCP token succeeds
        assertTrue(
            CompanionForegroundService.isStopRequestAuthorized(
                providedSecret = expectedSecret,
                providedTokenHex = null,
                expectedSecret = expectedSecret,
                activeTokenBytes = null,
            ),
        )
        assertTrue(
            CompanionForegroundService.isStopRequestAuthorized(
                providedSecret = null,
                providedTokenHex = activeTokenHex,
                expectedSecret = expectedSecret,
                activeTokenBytes = activeTokenBytes,
            ),
        )
    }
}
