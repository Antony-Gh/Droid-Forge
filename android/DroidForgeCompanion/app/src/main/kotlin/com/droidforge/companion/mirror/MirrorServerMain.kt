package com.droidforge.companion.mirror

import android.annotation.SuppressLint
import android.content.ClipData
import android.content.Context
import android.graphics.Rect
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaRecorder
import android.net.LocalServerSocket
import android.os.Build
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Base64
import android.util.DisplayMetrics
import android.util.Log
import android.view.InputDevice
import android.view.InputEvent
import android.view.KeyCharacterMap
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.Surface
import com.droidforge.companion.protocol.CompanionProtocol
import org.json.JSONObject
import java.io.BufferedReader
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.InputStreamReader
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread
import kotlin.system.exitProcess

/**
 * Clean-room `app_process` mirroring server hosted inside the unified DroidForge Companion APK.
 *
 * Reads the ephemeral 256-bit `DFCP/1` session token from `stdin` line 1 (never via CLI arguments),
 * listens exclusively on `localabstract:droidforge_mirror`, authenticates via mutual HMAC-SHA256
 * challenge-response, streams H.264/H.265 elementary packets framed with 16-byte `MirrorMediaHeader`,
 * and injects touch/key/text/power control events via Android InputManager/SurfaceControl APIs.
 */
class MirrorServerMain private constructor(
    private val tokenBytes: ByteArray,
    private val options: MirrorOptions,
) {
    private val running = AtomicBoolean(true)
    private val outLock = Any()

    private fun run() {
        logInfo("Binding localabstract:${CompanionProtocol.MIRROR_SOCKET_NAME}...")
        LocalServerSocket(CompanionProtocol.MIRROR_SOCKET_NAME).use { serverSocket ->
            logInfo("Listening on localabstract:${CompanionProtocol.MIRROR_SOCKET_NAME}; waiting for host connection...")
            serverSocket.accept().use { client ->
                logInfo("Accepted mirror client; starting DFCP/1 handshake...")
                client.inputStream.use { input ->
                    client.outputStream.use { out ->
                        if (!performHandshake(input, out)) {
                            logWarn("Mirror DFCP/1 handshake failed; closing connection.")
                            return
                        }
                        logInfo("Mirror DFCP/1 mutual authentication succeeded.")

                        val displayController = DisplayController()
                        val sourceSize = displayController.queryDisplaySize()
                        val encodeSize = computeScaledSize(sourceSize.width, sourceSize.height, options.maxSize)
                        logInfo(
                            "Starting mirror streams: source=${sourceSize.width}x${sourceSize.height}, " +
                                "encode=${encodeSize.width}x${encodeSize.height}, codec=${options.codec}, " +
                                "fps=${options.maxFps}, bitrate=${options.bitrateBps}, audio=${options.includeAudio}",
                        )

                        val controlThread = thread(start = true, isDaemon = true, name = "df-mirror-ctrl") {
                            runControlLoop(input, displayController)
                        }
                        val audioThread = if (options.includeAudio) {
                            thread(start = true, isDaemon = true, name = "df-mirror-audio") {
                                streamEncodedAudio(out)
                            }
                        } else {
                            null
                        }

                        try {
                            streamEncodedVideo(out, displayController, sourceSize, encodeSize)
                        } finally {
                            running.set(false)
                            audioThread?.join(500)
                            controlThread.join(500)
                            logInfo("Mirror server session loops stopped.")
                        }
                    }
                }
            }
        }
    }

    private fun performHandshake(input: InputStream, out: OutputStream): Boolean {
        val rng = SecureRandom()
        val serverNonce = ByteArray(32).also(rng::nextBytes)

        val challenge = JSONObject().apply {
            put("version", CompanionProtocol.PROTOCOL_VERSION)
            put("serverNonce", Base64.encodeToString(serverNonce, Base64.NO_WRAP))
        }
        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_HELLO_CHALLENGE,
            challenge.toString().toByteArray(Charsets.UTF_8),
        )

        val proofFrame = CompanionProtocol.readFrame(input)
        if (proofFrame == null) {
            logWarn("Mirror handshake aborted: peer closed stream before AuthProof (EOF).")
            return false
        }
        if (proofFrame.type != CompanionProtocol.FRAME_AUTH_PROOF) {
            logWarn("Mirror handshake rejected: expected AuthProof, got frame 0x%02X.".format(proofFrame.type))
            return false
        }

        val proofObj = JSONObject(String(proofFrame.payload, Charsets.UTF_8))
        val clientNonce = Base64.decode(proofObj.optString("clientNonce", ""), Base64.DEFAULT)
        val clientProof = Base64.decode(proofObj.optString("proof", ""), Base64.DEFAULT)
        val ok = CompanionProtocol.verifyAuthProof(tokenBytes, serverNonce, clientNonce, "mirror", clientProof)

        val ack = JSONObject().apply {
            put("authenticated", ok)
            if (ok) {
                val serverProof = CompanionProtocol.computeAuthProof(tokenBytes, serverNonce, clientNonce, "mirror-ack")
                put("serverProof", Base64.encodeToString(serverProof, Base64.NO_WRAP))
            } else {
                put("message", "Invalid DFCP/1 mirror session proof.")
            }
        }

        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_AUTH_ACK,
            ack.toString().toByteArray(Charsets.UTF_8),
        )
        if (!ok) {
            logWarn("Mirror handshake rejected: invalid HMAC-SHA256 proof from host.")
        }
        return ok
    }

    private fun streamEncodedVideo(
        out: OutputStream,
        displayController: DisplayController,
        initialSourceSize: Size,
        initialEncodeSize: Size,
    ) {
        val mime = if (options.codec.equals("h265", ignoreCase = true)) {
            MediaFormat.MIMETYPE_VIDEO_HEVC
        } else {
            MediaFormat.MIMETYPE_VIDEO_AVC
        }

        var activeSourceSize = initialSourceSize
        var activeEncodeSize = initialEncodeSize

        while (running.get()) {
            val codec = MediaCodec.createEncoderByType(mime)
            var mirrorDisplay: DisplayController.MirrorDisplayHandle? = null
            var inputSurface: Surface? = null
            var codecStarted = false
            var restartForRotation = false
            try {
                configureVideoEncoderWithFallback(codec, mime, activeEncodeSize)
                inputSurface = codec.createInputSurface()
                mirrorDisplay = displayController.createMirrorDisplay("droidforge-mirror", activeSourceSize, activeEncodeSize, inputSurface)
                codec.start()
                codecStarted = true

                val info = MediaCodec.BufferInfo()
                var lastRotationPollMs = SystemClock.uptimeMillis()
                while (running.get()) {
                    val index = codec.dequeueOutputBuffer(info, 20_000L)
                    if (index >= 0) {
                        try {
                            val encoded = codec.getOutputBuffer(index)
                            if (encoded != null && info.size > 0) {
                                encoded.position(info.offset)
                                encoded.limit(info.offset + info.size)
                                val packetBytes = ByteArray(info.size)
                                encoded.get(packetBytes)

                                var flags = 0
                                if ((info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) {
                                    flags = flags or CompanionProtocol.MEDIA_FLAG_CONFIG.toInt()
                                }
                                if ((info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0) {
                                    flags = flags or CompanionProtocol.MEDIA_FLAG_KEYFRAME.toInt()
                                }

                                val pts = maxOf(0L, info.presentationTimeUs)
                                CompanionProtocol.writeMirrorMediaPacket(
                                    out,
                                    outLock,
                                    CompanionProtocol.MEDIA_KIND_VIDEO,
                                    flags.toByte(),
                                    pts,
                                    packetBytes,
                                )
                            }
                        } finally {
                            codec.releaseOutputBuffer(index, false)
                        }
                        if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            break
                        }
                    }

                    val nowMs = SystemClock.uptimeMillis()
                    if (options.virtualDisplaySpec == null && nowMs - lastRotationPollMs >= 250L) {
                        lastRotationPollMs = nowMs
                        val observedSize = displayController.tryQueryLogicalDisplaySize()
                        if (observedSize != null && (observedSize.width != activeSourceSize.width || observedSize.height != activeSourceSize.height)) {
                            val nextEncodeSize = computeScaledSize(observedSize.width, observedSize.height, options.maxSize)
                            logInfo(
                                "Mirror orientation changed (${activeSourceSize.width}x${activeSourceSize.height} -> " +
                                    "${observedSize.width}x${observedSize.height}); reconfiguring encoder to ${nextEncodeSize.width}x${nextEncodeSize.height}.",
                            )
                            activeSourceSize = observedSize
                            activeEncodeSize = nextEncodeSize
                            restartForRotation = true
                            break
                        }
                    }
                }
            } finally {
                if (codecStarted) {
                    try {
                        codec.stop()
                    } catch (ex: Exception) {
                        logWarn("Error stopping video MediaCodec: ${ex.message}")
                    }
                }
                try {
                    codec.release()
                } catch (_: Exception) {
                }
                inputSurface?.release()
                mirrorDisplay?.release()
            }

            if (!restartForRotation) {
                break
            }
        }
    }

    private fun configureVideoEncoderWithFallback(codec: MediaCodec, mime: String, size: Size) {
        fun buildFormat(includeExtendedHints: Boolean): MediaFormat =
            MediaFormat.createVideoFormat(mime, size.width, size.height).apply {
                setInteger(MediaFormat.KEY_BIT_RATE, options.bitrateBps)
                setInteger(MediaFormat.KEY_FRAME_RATE, options.maxFps)
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
                if (includeExtendedHints) {
                    // Repeat previous surface frame every 100 ms so static screens immediately flush and keep telemetry alive.
                    setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        setInteger(MediaFormat.KEY_MAX_FPS_TO_ENCODER, options.maxFps)
                    }
                }
            }

        try {
            codec.configure(buildFormat(includeExtendedHints = true), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        } catch (ex: Exception) {
            logWarn("Video encoder rejected extended timing hints (${ex.javaClass.simpleName}: ${ex.message}); retrying base format.")
            codec.configure(buildFormat(includeExtendedHints = false), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        }
    }

    @SuppressLint("MissingPermission")
    private fun streamEncodedAudio(out: OutputStream) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            emitAudioUnavailable(
                out,
                "Android 10 (API 29) or higher is required for device audio capture.",
            )
            return
        }

        var audioRecord: AudioRecord? = null
        var audioCodec: MediaCodec? = null
        var audioCodecStarted = false
        try {
            val sampleRate = CompanionProtocol.DEFAULT_AUDIO_SAMPLE_RATE
            val channels = CompanionProtocol.DEFAULT_AUDIO_CHANNELS
            val channelMask = AudioFormat.CHANNEL_IN_STEREO
            val encoding = AudioFormat.ENCODING_PCM_16BIT
            val minBufferSize = AudioRecord.getMinBufferSize(sampleRate, channelMask, encoding)
            if (minBufferSize <= 0) {
                throw IllegalStateException("AudioRecord.getMinBufferSize returned $minBufferSize")
            }
            val bufferSize = maxOf(minBufferSize * 2, 8192)

            audioRecord = createRemoteSubmixAudioRecord(sampleRate, channelMask, encoding, bufferSize)

            val audioFormat = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_AAC, sampleRate, channels).apply {
                setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC)
                setInteger(MediaFormat.KEY_BIT_RATE, 128_000)
                setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, 16_384)
            }
            val encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC)
            audioCodec = encoder
            encoder.configure(audioFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            encoder.start()
            audioCodecStarted = true
            audioRecord.startRecording()

            if (audioRecord.recordingState != AudioRecord.RECORDSTATE_RECORDING) {
                throw IllegalStateException("AudioRecord did not enter RECORDSTATE_RECORDING.")
            }

            CompanionProtocol.writeMirrorMediaPacket(
                out,
                outLock,
                CompanionProtocol.MEDIA_KIND_AUDIO,
                CompanionProtocol.MEDIA_FLAG_CONFIG,
                0L,
                CompanionProtocol.encodeAudioConfigJson(
                    available = true,
                    codec = CompanionProtocol.AUDIO_CODEC_AAC,
                    framing = CompanionProtocol.AUDIO_FRAMING_ADTS,
                    sampleRateHz = sampleRate,
                    channels = channels,
                    bitsPerSample = CompanionProtocol.DEFAULT_AUDIO_BITS_PER_SAMPLE,
                ),
            )

            val pcmBuffer = ByteArray(4096)
            val info = MediaCodec.BufferInfo()
            val startNs = System.nanoTime()
            var consecutiveReadErrors = 0
            var endOfStream = false

            while (running.get() && !endOfStream) {
                val bytesRead = audioRecord.read(pcmBuffer, 0, pcmBuffer.size)
                if (bytesRead < 0) {
                    consecutiveReadErrors++
                    if (consecutiveReadErrors >= 5) {
                        val errReason = "AudioRecord stopped after $consecutiveReadErrors consecutive read errors (code $bytesRead)."
                        logWarn(errReason)
                        if (running.get()) {
                            emitAudioUnavailable(out, errReason)
                        }
                        break
                    }
                    continue
                }
                consecutiveReadErrors = 0

                if (bytesRead > 0) {
                    val inputIndex = encoder.dequeueInputBuffer(10_000L)
                    if (inputIndex >= 0) {
                        val inputBuf = encoder.getInputBuffer(inputIndex)
                        if (inputBuf != null) {
                            inputBuf.clear()
                            val count = minOf(bytesRead, inputBuf.remaining())
                            inputBuf.put(pcmBuffer, 0, count)
                            val ptsUs = maxOf(0L, (System.nanoTime() - startNs) / 1000L)
                            encoder.queueInputBuffer(inputIndex, 0, count, ptsUs, 0)
                        } else {
                            encoder.queueInputBuffer(inputIndex, 0, 0, 0L, 0)
                        }
                    }
                }

                var drainTimeoutUs = 10_000L
                while (running.get()) {
                    val outputIndex = encoder.dequeueOutputBuffer(info, drainTimeoutUs)
                    drainTimeoutUs = 0L
                    if (outputIndex >= 0) {
                        try {
                            val encoded = encoder.getOutputBuffer(outputIndex)
                            val isCodecConfig = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                            if (encoded != null && info.size > 0 && !isCodecConfig) {
                                encoded.position(info.offset)
                                encoded.limit(info.offset + info.size)
                                val aacBytes = ByteArray(info.size)
                                encoded.get(aacBytes)

                                if (aacBytes.size <= 8191 - CompanionProtocol.ADTS_HEADER_SIZE) {
                                    val adtsHeader = CompanionProtocol.buildAdtsHeader(
                                        aacBytes.size,
                                        sampleRate,
                                        channels,
                                    )
                                    val ptsUs = maxOf(0L, info.presentationTimeUs)
                                    CompanionProtocol.writeMirrorMediaPacket(
                                        out,
                                        outLock,
                                        CompanionProtocol.MEDIA_KIND_AUDIO,
                                        0.toByte(),
                                        ptsUs,
                                        aacBytes,
                                        adtsHeader,
                                    )
                                }
                            }
                        } finally {
                            encoder.releaseOutputBuffer(outputIndex, false)
                        }
                        if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            endOfStream = true
                            break
                        }
                    } else if (outputIndex == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        continue
                    } else {
                        break
                    }
                }
            }
        } catch (t: Throwable) {
            logWarn("DFCP mirror audio disabled (${t.javaClass.simpleName}): ${t.message}")
            if (running.get()) {
                try {
                    emitAudioUnavailable(
                        out,
                        "Audio capture unavailable: ${t.javaClass.simpleName}: ${t.message ?: "denied"}",
                    )
                } catch (_: Exception) {
                }
            }
        } finally {
            if (audioRecord != null) {
                try {
                    if (audioRecord.recordingState == AudioRecord.RECORDSTATE_RECORDING) {
                        audioRecord.stop()
                    }
                } catch (_: Exception) {
                }
                try {
                    audioRecord.release()
                } catch (_: Exception) {
                }
            }
            if (audioCodec != null) {
                if (audioCodecStarted) {
                    try {
                        audioCodec.stop()
                    } catch (_: Exception) {
                    }
                }
                try {
                    audioCodec.release()
                } catch (_: Exception) {
                }
            }
        }
    }

    private fun emitAudioUnavailable(out: OutputStream, reason: String) {
        try {
            CompanionProtocol.writeMirrorMediaPacket(
                out,
                outLock,
                CompanionProtocol.MEDIA_KIND_AUDIO,
                CompanionProtocol.MEDIA_FLAG_CONFIG,
                0L,
                CompanionProtocol.encodeAudioConfigJson(
                    available = false,
                    reason = reason,
                ),
            )
        } catch (_: IOException) {
        }
    }

    @SuppressLint("MissingPermission")
    private fun createRemoteSubmixAudioRecord(
        sampleRate: Int,
        channelMask: Int,
        encoding: Int,
        bufferSize: Int,
    ): AudioRecord {
        val record = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            try {
                val audioFormat = AudioFormat.Builder()
                    .setEncoding(encoding)
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelMask)
                    .build()
                val builder = AudioRecord.Builder()
                    .setAudioSource(MediaRecorder.AudioSource.REMOTE_SUBMIX)
                    .setAudioFormat(audioFormat)
                    .setBufferSizeInBytes(bufferSize)
                val sysContext = resolveSystemContextBestEffort()
                if (sysContext != null) {
                    try {
                        AudioRecord.Builder::class.java
                            .getMethod("setContext", Context::class.java)
                            .invoke(builder, sysContext)
                    } catch (_: Throwable) {
                    }
                }
                builder.build()
            } catch (_: Throwable) {
                AudioRecord(
                    MediaRecorder.AudioSource.REMOTE_SUBMIX,
                    sampleRate,
                    channelMask,
                    encoding,
                    bufferSize,
                )
            }
        } else {
            AudioRecord(
                MediaRecorder.AudioSource.REMOTE_SUBMIX,
                sampleRate,
                channelMask,
                encoding,
                bufferSize,
            )
        }

        if (record.state != AudioRecord.STATE_INITIALIZED) {
            try {
                record.release()
            } catch (_: Exception) {
            }
            throw IllegalStateException("AudioRecord failed to initialize REMOTE_SUBMIX.")
        }
        return record
    }

    private fun resolveSystemContextBestEffort(): Context? = try {
        val activityThreadClass = Class.forName("android.app.ActivityThread")
        val currentThread = activityThreadClass.getMethod("currentActivityThread").invoke(null)
            ?: activityThreadClass.getMethod("systemMain").invoke(null)
        if (currentThread != null) {
            activityThreadClass.getMethod("getSystemContext").invoke(currentThread) as? Context
        } else {
            null
        }
    } catch (_: Throwable) {
        null
    }

    private fun runControlLoop(input: InputStream, displayController: DisplayController) {
        try {
            while (running.get()) {
                val msg = ControlMessage.readNext(input) ?: break
                when (msg.type) {
                    CompanionProtocol.CONTROL_TOUCH -> displayController.injectTouch(msg)
                    CompanionProtocol.CONTROL_KEY -> displayController.injectKey(msg)
                    CompanionProtocol.CONTROL_TEXT -> displayController.injectText(msg.text)
                    CompanionProtocol.CONTROL_SET_DISPLAY_POWER -> displayController.setDisplayPower(msg.powerOn)
                    CompanionProtocol.CONTROL_SET_CLIPBOARD -> displayController.setClipboard(msg.text, msg.pasteAfterSet)
                }
            }
        } catch (ex: EOFException) {
            if (running.get()) {
                logInfo("Mirror control loop ended (EOF).")
            }
        } catch (ex: IOException) {
            if (running.get()) {
                logWarn("Mirror control loop ended with I/O error: ${ex.javaClass.simpleName}: ${ex.message}")
            }
        } catch (t: Throwable) {
            logError("Mirror control loop failed unexpectedly.", t)
        } finally {
            running.set(false)
        }
    }

    data class Size(val width: Int, val height: Int)

    data class VirtualDisplaySpec(val width: Int, val height: Int, val densityDpi: Int)

    data class MirrorOptions(
        val maxSize: Int,
        val maxFps: Int,
        val bitrateBps: Int,
        val codec: String,
        val includeAudio: Boolean = true,
        val audioCodec: String = CompanionProtocol.AUDIO_CODEC_AAC,
        val virtualDisplaySpec: VirtualDisplaySpec? = null,
    ) {
        companion object {
            fun parse(args: Array<String>?): MirrorOptions {
                var maxSize = 1280
                var maxFps = 60
                var bitrate = 8_000_000
                var codec = "h264"
                var includeAudio = true
                var audioCodec = CompanionProtocol.AUDIO_CODEC_AAC
                var virtualDisplaySpec: VirtualDisplaySpec? = null
                args?.forEach { arg ->
                    when {
                        arg.startsWith("--max-size=") -> maxSize = clampInt(arg.substring(11), 320, 4096, 1280)
                        arg.startsWith("--fps=") -> maxFps = clampInt(arg.substring(6), 15, 120, 60)
                        arg.startsWith("--bitrate=") -> bitrate = clampInt(arg.substring(10), 500_000, 50_000_000, 8_000_000)
                        arg.startsWith("--codec=") -> {
                            val value = arg.substring(8).trim()
                            if (value.equals("h264", ignoreCase = true) || value.equals("h265", ignoreCase = true)) {
                                codec = value.lowercase()
                            }
                        }
                        arg == "--audio" -> includeAudio = true
                        arg == "--no-audio" -> includeAudio = false
                        arg.startsWith("--audio-codec=") -> {
                            val value = arg.substring(14).trim().lowercase()
                            if (value != CompanionProtocol.AUDIO_CODEC_AAC) {
                                throw IllegalArgumentException(
                                    "Unsupported audio codec '$value'. Only '${CompanionProtocol.AUDIO_CODEC_AAC}' is currently supported.",
                                )
                            }
                            audioCodec = CompanionProtocol.AUDIO_CODEC_AAC
                        }
                        arg == "--new-display" -> virtualDisplaySpec = parseNewDisplaySpec("auto")
                        arg.startsWith("--new-display=") -> virtualDisplaySpec = parseNewDisplaySpec(arg.substring(14))
                    }
                }
                return MirrorOptions(maxSize, maxFps, bitrate, codec, includeAudio, audioCodec, virtualDisplaySpec)
            }

            fun parseNewDisplaySpec(raw: String?): VirtualDisplaySpec? {
                val trimmed = raw?.trim()?.lowercase() ?: return null
                if (trimmed.isEmpty()) return null
                if (trimmed == "auto") return VirtualDisplaySpec(1280, 720, 240)
                val slashIdx = trimmed.indexOf('/')
                val resPart = if (slashIdx >= 0) trimmed.substring(0, slashIdx) else trimmed
                val dpiPart = if (slashIdx >= 0) trimmed.substring(slashIdx + 1) else null
                val xIdx = resPart.indexOf('x')
                if (xIdx <= 0 || xIdx >= resPart.length - 1) return null
                val w = resPart.substring(0, xIdx).toIntOrNull()?.coerceIn(320, 3840) ?: return null
                val h = resPart.substring(xIdx + 1).toIntOrNull()?.coerceIn(320, 3840) ?: return null
                val dpi = dpiPart?.toIntOrNull()?.coerceIn(120, 640) ?: 240
                return VirtualDisplaySpec(w and 7.inv(), h and 7.inv(), dpi)
            }

            private fun clampInt(text: String, min: Int, max: Int, fallback: Int): Int =
                text.trim().toIntOrNull()?.coerceIn(min, max) ?: fallback
        }
    }

    /** Clean-room decoder for host-to-device compact binary `MirrorControlMessage` frames. */
    class ControlMessage private constructor(val type: Byte) {
        var action: Byte = 0
            private set
        var pointerId: Long = 0L
            private set
        var normalizedX: Int = 0
            private set
        var normalizedY: Int = 0
            private set
        var screenWidth: Int = 0
            private set
        var screenHeight: Int = 0
            private set
        var pressure: Int = 0
            private set
        var buttons: Int = 0
            private set
        var androidKeyCode: Int = 0
            private set
        var repeatCount: Int = 0
            private set
        var metaState: Int = 0
            private set
        var flags: Byte = 0
            private set
        var text: String = ""
            private set
        var pasteAfterSet: Boolean = false
            private set
        var powerOn: Boolean = false
            private set

        companion object {
            @Throws(IOException::class)
            fun readNext(input: InputStream): ControlMessage? {
                val first = input.read()
                if (first < 0) return null
                val type = first.toByte()
                val msg = ControlMessage(type)

                return when (type) {
                    CompanionProtocol.CONTROL_TOUCH -> {
                        val bb = ByteBuffer.wrap(readExact(input, 21)).order(ByteOrder.BIG_ENDIAN)
                        msg.action = bb.get()
                        msg.pointerId = bb.getLong()
                        msg.normalizedX = bb.getShort().toInt() and 0xFFFF
                        msg.normalizedY = bb.getShort().toInt() and 0xFFFF
                        msg.screenWidth = bb.getShort().toInt() and 0xFFFF
                        msg.screenHeight = bb.getShort().toInt() and 0xFFFF
                        msg.pressure = bb.getShort().toInt() and 0xFFFF
                        msg.buttons = bb.getShort().toInt() and 0xFFFF
                        if (msg.screenWidth <= 0 || msg.screenHeight <= 0 || msg.action !in 0..2) {
                            throw IOException("Invalid touch control message fields.")
                        }
                        msg
                    }
                    CompanionProtocol.CONTROL_KEY -> {
                        val bb = ByteBuffer.wrap(readExact(input, 12)).order(ByteOrder.BIG_ENDIAN)
                        msg.action = bb.get()
                        msg.androidKeyCode = bb.getInt()
                        msg.repeatCount = bb.getShort().toInt() and 0xFFFF
                        msg.metaState = bb.getInt()
                        msg.flags = bb.get()
                        if (msg.androidKeyCode < 0 || msg.action !in 0..1) {
                            throw IOException("Invalid key control message fields.")
                        }
                        msg
                    }
                    CompanionProtocol.CONTROL_TEXT -> {
                        val len = ByteBuffer.wrap(readExact(input, 4)).order(ByteOrder.BIG_ENDIAN).getInt()
                        if (len < 0 || len > CompanionProtocol.MAX_CONTROL_TEXT_BYTES) {
                            throw IOException("Control text length out of range: $len")
                        }
                        msg.text = String(readExact(input, len), Charsets.UTF_8)
                        msg
                    }
                    CompanionProtocol.CONTROL_SET_CLIPBOARD -> {
                        val bb = ByteBuffer.wrap(readExact(input, 5)).order(ByteOrder.BIG_ENDIAN)
                        val paste = bb.get()
                        if (paste < 0 || paste > 1) {
                            throw IOException("Invalid clipboard paste flag.")
                        }
                        val len = bb.getInt()
                        if (len < 0 || len > CompanionProtocol.MAX_CONTROL_TEXT_BYTES) {
                            throw IOException("Clipboard length out of range: $len")
                        }
                        msg.pasteAfterSet = paste == 1.toByte()
                        msg.text = String(readExact(input, len), Charsets.UTF_8)
                        msg
                    }
                    CompanionProtocol.CONTROL_SET_DISPLAY_POWER -> {
                        val flag = input.read()
                        if (flag !in 0..1) {
                            throw IOException("Invalid display power flag.")
                        }
                        msg.powerOn = flag == 1
                        msg
                    }
                    else -> throw IOException(String.format("Unknown control message type 0x%02X", type))
                }
            }

            @Throws(IOException::class)
            private fun readExact(input: InputStream, length: Int): ByteArray {
                val buf = ByteArray(length)
                var off = 0
                while (off < length) {
                    val n = input.read(buf, off, length - off)
                    if (n < 0) {
                        throw EOFException("Unexpected EOF reading mirror control message.")
                    }
                    off += n
                }
                return buf
            }
        }
    }

    private inner class DisplayController {
        private var downTimeMs: Long = 0L
        private val keyDownTimes: HashMap<Int, Long> = HashMap()
        @Volatile
        private var cachedLogicalSize: Size? = null
        private var lastLogicalQueryMs: Long = 0L
        @Volatile
        private var activeVirtualDisplayId: Int = 0

        inner class MirrorDisplayHandle(
            private val onRelease: () -> Unit,
        ) {
            fun release() {
                try {
                    onRelease()
                } catch (_: Throwable) {
                }
            }
        }

        private fun tryQueryDisplaySizeViaDisplayManagerGlobal(): Size? {
            try {
                val dmGlobal = Class.forName("android.hardware.display.DisplayManagerGlobal")
                val instance = dmGlobal.getMethod("getInstance").invoke(null)
                val displayInfo = dmGlobal.getMethod("getDisplayInfo", Int::class.javaPrimitiveType).invoke(instance, 0)
                if (displayInfo != null) {
                    val w = displayInfo.javaClass.getField("logicalWidth").getInt(displayInfo)
                    val h = displayInfo.javaClass.getField("logicalHeight").getInt(displayInfo)
                    if (w > 0 && h > 0) {
                        val size = Size(w, h)
                        cachedLogicalSize = size
                        lastLogicalQueryMs = SystemClock.uptimeMillis()
                        return size
                    }
                }
            } catch (ex: Exception) {
                logWarn("DisplayManagerGlobal.getDisplayInfo(0) unavailable (${ex.javaClass.simpleName}): ${ex.message}")
            }
            return null
        }

        private fun tryQueryDisplaySizeViaWindowManager(): Size? {
            try {
                val wmg = Class.forName("android.view.WindowManagerGlobal")
                val wm = wmg.getMethod("getWindowManagerService").invoke(null) ?: return null
                val point = android.graphics.Point()
                wm.javaClass.getMethod("getBaseDisplaySize", Int::class.javaPrimitiveType, android.graphics.Point::class.java)
                    .invoke(wm, 0, point)
                if (point.x > 0 && point.y > 0) {
                    val size = Size(point.x, point.y)
                    cachedLogicalSize = size
                    lastLogicalQueryMs = SystemClock.uptimeMillis()
                    return size
                }
            } catch (ex: Exception) {
                logWarn("WindowManagerGlobal.getBaseDisplaySize(0) unavailable (${ex.javaClass.simpleName}): ${ex.message}")
            }
            return null
        }

        fun tryQueryLogicalDisplaySize(): Size? {
            val vd = options.virtualDisplaySpec
            if (vd != null) {
                return Size(vd.width, vd.height)
            }
            return tryQueryDisplaySizeViaDisplayManagerGlobal()
                ?: tryQueryDisplaySizeViaWindowManager()
                ?: cachedLogicalSize
        }

        fun queryDisplaySize(): Size =
            tryQueryLogicalDisplaySize() ?: Size(1080, 2400)

        private fun resolveInputTargetSize(fallbackWidth: Int, fallbackHeight: Int): Size {
            val vd = options.virtualDisplaySpec
            if (vd != null) {
                return Size(vd.width, vd.height)
            }
            val now = SystemClock.uptimeMillis()
            val cached = cachedLogicalSize
            if (cached != null && now - lastLogicalQueryMs < 150L) {
                return cached
            }
            val queried = tryQueryLogicalDisplaySize()
            if (queried != null && queried.width > 0 && queried.height > 0) {
                return queried
            }
            return Size(maxOf(1, fallbackWidth), maxOf(1, fallbackHeight))
        }

        fun createMirrorDisplay(name: String, source: Size, target: Size, surface: Surface): MirrorDisplayHandle {
            val vdSpec = options.virtualDisplaySpec
            if (vdSpec != null) {
                return createIndependentVirtualDisplay("droidforge-virtual", vdSpec, surface)
            }

            var firstError: Throwable? = null
            for (strategy in resolveDisplayStrategyOrder(Build.VERSION.SDK_INT)) {
                try {
                    return when (strategy) {
                        MirrorDisplayStrategy.VIRTUAL_DISPLAY -> createVirtualDisplayViaDisplayManager(name, target, surface)
                        MirrorDisplayStrategy.SURFACE_CONTROL -> createSurfaceControlDisplay(name, source, target, surface)
                    }
                } catch (t: Throwable) {
                    logWarn("Display strategy $strategy failed (API ${Build.VERSION.SDK_INT}): ${t.javaClass.simpleName}: ${t.message}")
                    if (firstError == null) {
                        firstError = t
                    } else {
                        firstError.addSuppressed(t)
                    }
                }
            }
            throw IllegalStateException(
                "Unable to create mirror display (API ${Build.VERSION.SDK_INT}): ${firstError?.message}",
                firstError,
            )
        }

        private fun createSurfaceControlDisplay(
            name: String,
            source: Size,
            target: Size,
            surface: Surface,
        ): MirrorDisplayHandle {
            val surfaceControl = Class.forName("android.view.SurfaceControl")
            val createDisplay = surfaceControl.getMethod("createDisplay", String::class.java, Boolean::class.javaPrimitiveType)
            val token = createDisplay.invoke(null, name, false) as IBinder

            surfaceControl.getMethod("openTransaction").invoke(null)
            try {
                surfaceControl.getMethod("setDisplaySurface", IBinder::class.java, Surface::class.java)
                    .invoke(null, token, surface)

                val layerStackRect = Rect(0, 0, source.width, source.height)
                val displayRect = Rect(0, 0, target.width, target.height)
                surfaceControl.getMethod(
                    "setDisplayProjection",
                    IBinder::class.java,
                    Int::class.javaPrimitiveType,
                    Rect::class.java,
                    Rect::class.java,
                ).invoke(null, token, 0, layerStackRect, displayRect)

                surfaceControl.getMethod("setDisplayLayerStack", IBinder::class.java, Int::class.javaPrimitiveType)
                    .invoke(null, token, 0)
            } finally {
                surfaceControl.getMethod("closeTransaction").invoke(null)
            }
            return MirrorDisplayHandle { destroyDisplay(token) }
        }

        private fun createIndependentVirtualDisplay(
            name: String,
            spec: VirtualDisplaySpec,
            surface: Surface,
        ): MirrorDisplayHandle {
            val sysContext = resolveSystemContextBestEffort()
                ?: throw IllegalStateException("System Context is unavailable for VirtualDisplay creation.")
            val shellContext = try {
                sysContext.createPackageContext("com.android.shell", Context.CONTEXT_IGNORE_SECURITY)
            } catch (_: Throwable) {
                sysContext
            }
            val displayManager = shellContext.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
                ?: sysContext.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
                ?: throw IllegalStateException("DisplayManager service unavailable.")

            val destroyContentFlag = try {
                DisplayManager::class.java.getField("VIRTUAL_DISPLAY_FLAG_DESTROY_CONTENT_ON_REMOVAL").getInt(null)
            } catch (_: Throwable) {
                0
            }
            val flags = DisplayManager.VIRTUAL_DISPLAY_FLAG_PUBLIC or
                DisplayManager.VIRTUAL_DISPLAY_FLAG_OWN_CONTENT_ONLY or
                destroyContentFlag
            val virtualDisplay: VirtualDisplay = displayManager.createVirtualDisplay(
                name,
                spec.width,
                spec.height,
                spec.densityDpi,
                surface,
                flags,
            ) ?: throw IllegalStateException("DisplayManager.createVirtualDisplay returned null.")

            activeVirtualDisplayId = try {
                virtualDisplay.display?.displayId ?: 0
            } catch (_: Throwable) {
                0
            }
            logInfo("Created headless virtual display id=$activeVirtualDisplayId (${spec.width}x${spec.height}@${spec.densityDpi}dpi).")

            return MirrorDisplayHandle {
                activeVirtualDisplayId = 0
                virtualDisplay.release()
            }
        }

        private fun createVirtualDisplayViaDisplayManager(
            name: String,
            target: Size,
            surface: Surface,
        ): MirrorDisplayHandle {
            val sysContext = resolveSystemContextBestEffort()
                ?: throw IllegalStateException("System Context is unavailable for DisplayManager.createVirtualDisplay.")
            val shellContext = try {
                sysContext.createPackageContext("com.android.shell", Context.CONTEXT_IGNORE_SECURITY)
            } catch (_: Throwable) {
                sysContext
            }
            val displayManager = shellContext.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
                ?: sysContext.getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
                ?: throw IllegalStateException("DisplayManager service unavailable.")

            val flags = DisplayManager.VIRTUAL_DISPLAY_FLAG_PUBLIC or DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR
            val virtualDisplay: VirtualDisplay = displayManager.createVirtualDisplay(
                name,
                target.width,
                target.height,
                DisplayMetrics.DENSITY_HIGH,
                surface,
                flags,
            ) ?: throw IllegalStateException("DisplayManager.createVirtualDisplay returned null.")

            return MirrorDisplayHandle { virtualDisplay.release() }
        }

        fun destroyDisplay(token: IBinder) {
            try {
                val surfaceControl = Class.forName("android.view.SurfaceControl")
                surfaceControl.getMethod("destroyDisplay", IBinder::class.java).invoke(null, token)
            } catch (_: Exception) {
            }
        }

        fun setDisplayPower(powerOn: Boolean) {
            try {
                val surfaceControl = Class.forName("android.view.SurfaceControl")
                val displayToken = resolveInternalDisplayToken(surfaceControl)
                if (displayToken != null) {
                    val mode = if (powerOn) 2 else 0 // POWER_MODE_NORMAL vs POWER_MODE_OFF
                    surfaceControl.getMethod("setDisplayPowerMode", IBinder::class.java, Int::class.javaPrimitiveType)
                        .invoke(null, displayToken, mode)
                } else {
                    logWarn("Unable to resolve physical display token for power control (API ${Build.VERSION.SDK_INT}).")
                }
            } catch (ex: Exception) {
                logWarn("setDisplayPower failed (${ex.javaClass.simpleName}): ${ex.message}")
            }
        }

        private fun resolveInternalDisplayToken(surfaceControl: Class<*>): IBinder? {
            for (className in listOf("android.view.DisplayControl", "com.android.server.display.DisplayControl", surfaceControl.name)) {
                try {
                    val clazz = if (className == surfaceControl.name) surfaceControl else Class.forName(className)
                    val ids = clazz.getMethod("getPhysicalDisplayIds").invoke(null) as? LongArray
                    if (ids != null && ids.isNotEmpty()) {
                        val token = clazz.getMethod("getPhysicalDisplayToken", Long::class.javaPrimitiveType)
                            .invoke(null, ids[0]) as? IBinder
                        if (token != null) {
                            return token
                        }
                    }
                } catch (_: Throwable) {
                }
            }

            return try {
                surfaceControl.getMethod("getInternalDisplayToken").invoke(null) as? IBinder
            } catch (_: Throwable) {
                try {
                    surfaceControl.getMethod("getBuiltInDisplay", Int::class.javaPrimitiveType).invoke(null, 0) as? IBinder
                } catch (_: Throwable) {
                    null
                }
            }
        }

        fun injectTouch(msg: ControlMessage) {
            val now = SystemClock.uptimeMillis()
            val androidAction = when (msg.action.toInt()) {
                0 -> {
                    downTimeMs = now
                    MotionEvent.ACTION_DOWN
                }
                1 -> MotionEvent.ACTION_UP
                else -> MotionEvent.ACTION_MOVE
            }

            val targetSize = resolveInputTargetSize(msg.screenWidth, msg.screenHeight)
            val maxX = (targetSize.width - 1).coerceAtLeast(1).toFloat()
            val maxY = (targetSize.height - 1).coerceAtLeast(1).toFloat()
            val x = ((msg.normalizedX / 65535.0f) * targetSize.width).coerceIn(0.0f, maxX)
            val y = ((msg.normalizedY / 65535.0f) * targetSize.height).coerceIn(0.0f, maxY)
            val props = arrayOf(
                MotionEvent.PointerProperties().apply {
                    id = msg.pointerId.toInt()
                    toolType = MotionEvent.TOOL_TYPE_FINGER
                },
            )
            val coords = arrayOf(
                MotionEvent.PointerCoords().apply {
                    this.x = x
                    this.y = y
                    pressure = msg.pressure / 65535.0f
                    size = 1.0f
                },
            )

            val ev = MotionEvent.obtain(
                downTimeMs,
                now,
                androidAction,
                1,
                props,
                coords,
                0,
                0,
                1.0f,
                1.0f,
                0,
                0,
                InputDevice.SOURCE_TOUCHSCREEN,
                0,
            )
            injectInputEvent(ev)
        }

        fun injectKey(msg: ControlMessage) {
            val now = SystemClock.uptimeMillis()
            val action = if (msg.action.toInt() == 0) KeyEvent.ACTION_DOWN else KeyEvent.ACTION_UP
            val downTime = if (action == KeyEvent.ACTION_DOWN) {
                keyDownTimes[msg.androidKeyCode] = now
                now
            } else {
                keyDownTimes.remove(msg.androidKeyCode) ?: now
            }
            val ev = KeyEvent(
                downTime,
                now,
                action,
                msg.androidKeyCode,
                msg.repeatCount,
                msg.metaState,
                KeyCharacterMap.VIRTUAL_KEYBOARD,
                0,
                msg.flags.toInt() and 0xFF,
                InputDevice.SOURCE_KEYBOARD,
            )
            injectInputEvent(ev)
        }

        fun injectText(text: String) {
            if (text.isEmpty()) return
            val kcm = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD)
            val segments = partitionTextForInjection(text) { ch ->
                !Character.isSurrogate(ch) && kcm.getEvents(charArrayOf(ch)) != null
            }
            for (segment in segments) {
                if (segment.nativeKeyMappable) {
                    val events = kcm.getEvents(segment.text.toCharArray())
                    if (events != null) {
                        for (ev in events) {
                            injectInputEvent(ev)
                        }
                    } else {
                        setClipboard(segment.text, pasteAfterSet = true, waitForPasteFinish = true)
                    }
                } else {
                    setClipboard(segment.text, pasteAfterSet = true, waitForPasteFinish = true)
                }
            }
        }

        fun setClipboard(text: String, pasteAfterSet: Boolean, waitForPasteFinish: Boolean = false) {
            try {
                val smClass = Class.forName("android.os.ServiceManager")
                val binder = smClass.getMethod("getService", String::class.java).invoke(null, "clipboard") ?: return
                val stubClass = Class.forName("android.content.IClipboard\$Stub")
                val clipboard = stubClass.getMethod("asInterface", IBinder::class.java).invoke(null, binder) ?: return
                val clip = ClipData.newPlainText("DroidForge", text)
                val shellPkg = "com.android.shell"

                val setPrimaryClip = clipboard.javaClass.methods.firstOrNull { method ->
                    method.name == "setPrimaryClip" &&
                        method.parameterTypes.isNotEmpty() &&
                        method.parameterTypes[0] == ClipData::class.java
                }
                if (setPrimaryClip != null) {
                    val params = setPrimaryClip.parameterTypes
                    when {
                        params.size == 2 && params[1] == String::class.java ->
                            setPrimaryClip.invoke(clipboard, clip, shellPkg)
                        params.size == 3 && params[1] == String::class.java && params[2] == Int::class.javaPrimitiveType ->
                            setPrimaryClip.invoke(clipboard, clip, shellPkg, 0)
                        params.size == 4 && params[1] == String::class.java && params[2] == String::class.java && params[3] == Int::class.javaPrimitiveType ->
                            setPrimaryClip.invoke(clipboard, clip, shellPkg, null, 0)
                        params.size == 5 && params[1] == String::class.java && params[2] == String::class.java && params[3] == Int::class.javaPrimitiveType && params[4] == Int::class.javaPrimitiveType ->
                            setPrimaryClip.invoke(clipboard, clip, shellPkg, null, 0, 0)
                        params.size == 6 && params[1] == String::class.java && params[2] == String::class.java && params[3] == Int::class.javaPrimitiveType && params[4] == Int::class.javaPrimitiveType && params[5] == Boolean::class.javaPrimitiveType ->
                            setPrimaryClip.invoke(clipboard, clip, shellPkg, null, 0, 0, true)
                    }
                }

                if (pasteAfterSet) {
                    val now = SystemClock.uptimeMillis()
                    // Mode 2 (WAIT_FOR_FINISH) ensures target EditText finishes pasting before a rapid next Unicode char overwrites clipboard.
                    val injectMode = if (waitForPasteFinish) 2 else 0
                    injectInputEvent(
                        KeyEvent(now, now, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_PASTE, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD),
                        injectMode,
                    )
                    injectInputEvent(
                        KeyEvent(now, now, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_PASTE, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD),
                        injectMode,
                    )
                }
            } catch (ex: Exception) {
                logWarn("setClipboard failed (${ex.javaClass.simpleName}): ${ex.message}")
            }
        }

        private fun injectInputEvent(event: InputEvent, mode: Int = 0) {
            try {
                val targetDisplayId = activeVirtualDisplayId
                if (targetDisplayId > 0) {
                    try {
                        InputEvent::class.java
                            .getMethod("setDisplayId", Int::class.javaPrimitiveType)
                            .invoke(event, targetDisplayId)
                    } catch (_: Throwable) {
                    }
                }
                val imClass = Class.forName("android.hardware.input.InputManager")
                val im = imClass.getMethod("getInstance").invoke(null)
                val injectMethod = imClass.getMethod("injectInputEvent", InputEvent::class.java, Int::class.javaPrimitiveType)
                try {
                    injectMethod.invoke(im, event, mode)
                } catch (ex: Exception) {
                    if (mode != 0) {
                        injectMethod.invoke(im, event, 0)
                    } else {
                        throw ex
                    }
                }
            } catch (ex: Exception) {
                logWarn("injectInputEvent failed (${ex.javaClass.simpleName}): ${ex.message}")
            } finally {
                if (event is MotionEvent) {
                    event.recycle()
                }
            }
        }
    }

    data class TextInjectionSegment(val text: String, val nativeKeyMappable: Boolean)

    enum class MirrorDisplayStrategy {
        SURFACE_CONTROL,
        VIRTUAL_DISPLAY,
    }

    companion object {
        private const val LOG_TAG = "DroidForgeMirror"

        private fun logInfo(message: String) {
            try {
                Log.i(LOG_TAG, message)
            } catch (_: Throwable) {
            }
            System.err.println("[DFCP-Mirror] $message")
        }

        private fun logWarn(message: String) {
            try {
                Log.w(LOG_TAG, message)
            } catch (_: Throwable) {
            }
            System.err.println("[DFCP-Mirror WARN] $message")
        }

        private fun logError(message: String, error: Throwable? = null) {
            try {
                Log.e(LOG_TAG, message, error)
            } catch (_: Throwable) {
            }
            val detail = if (error != null) " (${error.javaClass.simpleName}: ${error.message})" else ""
            System.err.println("[DFCP-Mirror ERROR] $message$detail")
        }

        fun partitionTextForInjection(
            text: String,
            isNativeMappable: (Char) -> Boolean,
        ): List<TextInjectionSegment> {
            if (text.isEmpty()) return emptyList()
            val segments = ArrayList<TextInjectionSegment>()
            val current = StringBuilder()
            var currentNative = isNativeMappable(text[0])

            var i = 0
            while (i < text.length) {
                val ch = text[i]
                if (Character.isHighSurrogate(ch) && i + 1 < text.length && Character.isLowSurrogate(text[i + 1])) {
                    if (currentNative && current.isNotEmpty()) {
                        segments.add(TextInjectionSegment(current.toString(), true))
                        current.clear()
                    }
                    currentNative = false
                    current.append(ch).append(text[i + 1])
                    i += 2
                    continue
                }

                val mappable = isNativeMappable(ch)
                if (mappable != currentNative && current.isNotEmpty()) {
                    segments.add(TextInjectionSegment(current.toString(), currentNative))
                    current.clear()
                }
                currentNative = mappable
                current.append(ch)
                i++
            }

            if (current.isNotEmpty()) {
                segments.add(TextInjectionSegment(current.toString(), currentNative))
            }
            return segments
        }

        fun resolveDisplayStrategyOrder(sdkInt: Int): List<MirrorDisplayStrategy> =
            if (sdkInt >= 34) {
                listOf(MirrorDisplayStrategy.VIRTUAL_DISPLAY, MirrorDisplayStrategy.SURFACE_CONTROL)
            } else {
                listOf(MirrorDisplayStrategy.SURFACE_CONTROL, MirrorDisplayStrategy.VIRTUAL_DISPLAY)
            }

        @Suppress("DEPRECATION")
        @JvmStatic
        fun main(args: Array<String>) {
            if (Looper.getMainLooper() == null) {
                Looper.prepareMainLooper()
            }

            val token = try {
                val stdin = BufferedReader(InputStreamReader(System.`in`, Charsets.UTF_8))
                CompanionProtocol.parseHexToken(stdin.readLine())
            } catch (ex: Exception) {
                logError("DFCP mirror token error: ${ex.message}", ex)
                exitProcess(2)
            }

            val opts = try {
                MirrorOptions.parse(args)
            } catch (ex: IllegalArgumentException) {
                logError("DFCP mirror option error: ${ex.message}", ex)
                exitProcess(2)
            }
            val server = MirrorServerMain(token, opts)
            try {
                server.run()
            } catch (ex: Throwable) {
                logError("DFCP mirror server terminated: ${ex.message}", ex)
                exitProcess(1)
            }
        }

        fun computeScaledSize(width: Int, height: Int, maxDimension: Int): Size {
            if (width <= 0 || height <= 0) {
                return Size(720, 1280)
            }
            val alignedW = width and 7.inv()
            val alignedH = height and 7.inv()
            if (maxDimension <= 0 || maxOf(alignedW, alignedH) <= maxDimension) {
                return Size(maxOf(16, alignedW), maxOf(16, alignedH))
            }
            val landscape = alignedW >= alignedH
            val major = maxDimension and 7.inv()
            var minor = (if (landscape) alignedH * major / alignedW else alignedW * major / alignedH) and 7.inv()
            minor = maxOf(16, minor)
            return if (landscape) Size(major, minor) else Size(minor, major)
        }
    }
}
