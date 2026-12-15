package com.droidforge.companion.mirror

import android.content.ClipData
import android.graphics.Rect
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.net.LocalServerSocket
import android.os.Build
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Base64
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

    private fun run() {
        LocalServerSocket(CompanionProtocol.MIRROR_SOCKET_NAME).use { serverSocket ->
            serverSocket.accept().use { client ->
                client.inputStream.use { input ->
                    client.outputStream.use { out ->
                        if (!performHandshake(input, out)) {
                            return
                        }

                        val displayController = DisplayController()
                        val sourceSize = displayController.queryDisplaySize()
                        val encodeSize = computeScaledSize(sourceSize.width, sourceSize.height, options.maxSize)

                        val controlThread = thread(start = true, isDaemon = true, name = "df-mirror-ctrl") {
                            runControlLoop(input, displayController)
                        }

                        streamEncodedVideo(out, displayController, sourceSize, encodeSize)
                        running.set(false)
                        controlThread.join(500)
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
        if (proofFrame == null || proofFrame.type != CompanionProtocol.FRAME_AUTH_PROOF) {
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
        return ok
    }

    private fun streamEncodedVideo(
        out: OutputStream,
        displayController: DisplayController,
        sourceSize: Size,
        encodeSize: Size,
    ) {
        val mime = if (options.codec.equals("h265", ignoreCase = true)) {
            MediaFormat.MIMETYPE_VIDEO_HEVC
        } else {
            MediaFormat.MIMETYPE_VIDEO_AVC
        }
        val format = MediaFormat.createVideoFormat(mime, encodeSize.width, encodeSize.height).apply {
            setInteger(MediaFormat.KEY_BIT_RATE, options.bitrateBps)
            setInteger(MediaFormat.KEY_FRAME_RATE, options.maxFps)
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                setInteger(MediaFormat.KEY_MAX_FPS_TO_ENCODER, options.maxFps)
            }
        }

        val codec = MediaCodec.createEncoderByType(mime)
        var virtualDisplay: IBinder? = null
        var inputSurface: Surface? = null
        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            inputSurface = codec.createInputSurface()
            virtualDisplay = displayController.createMirrorDisplay("droidforge-mirror", sourceSize, encodeSize, inputSurface)
            codec.start()

            val info = MediaCodec.BufferInfo()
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
                            val header = CompanionProtocol.encodeMirrorMediaHeader(
                                CompanionProtocol.MEDIA_KIND_VIDEO,
                                flags.toByte(),
                                pts,
                                packetBytes.size,
                            )
                            out.write(header)
                            out.write(packetBytes)
                            out.flush()
                        }
                    } finally {
                        codec.releaseOutputBuffer(index, false)
                    }
                    if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                        break
                    }
                }
            }
        } finally {
            try {
                codec.stop()
            } catch (_: Exception) {
            }
            codec.release()
            inputSurface?.release()
            virtualDisplay?.let(displayController::destroyDisplay)
        }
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
        } catch (_: IOException) {
        } finally {
            running.set(false)
        }
    }

    data class Size(val width: Int, val height: Int)

    data class MirrorOptions(
        val maxSize: Int,
        val maxFps: Int,
        val bitrateBps: Int,
        val codec: String,
    ) {
        companion object {
            fun parse(args: Array<String>?): MirrorOptions {
                var maxSize = 1280
                var maxFps = 60
                var bitrate = 8_000_000
                var codec = "h264"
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
                    }
                }
                return MirrorOptions(maxSize, maxFps, bitrate, codec)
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

    private class DisplayController {
        private var downTimeMs: Long = 0L

        fun queryDisplaySize(): Size {
            try {
                val dmGlobal = Class.forName("android.hardware.display.DisplayManagerGlobal")
                val instance = dmGlobal.getMethod("getInstance").invoke(null)
                val displayInfo = dmGlobal.getMethod("getDisplayInfo", Int::class.javaPrimitiveType).invoke(instance, 0)
                if (displayInfo != null) {
                    val w = displayInfo.javaClass.getField("logicalWidth").getInt(displayInfo)
                    val h = displayInfo.javaClass.getField("logicalHeight").getInt(displayInfo)
                    if (w > 0 && h > 0) {
                        return Size(w, h)
                    }
                }
            } catch (_: Exception) {
            }
            return Size(1080, 2400)
        }

        fun createMirrorDisplay(name: String, source: Size, target: Size, surface: Surface): IBinder {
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
            return token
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
                val displayToken = try {
                    surfaceControl.getMethod("getInternalDisplayToken").invoke(null) as IBinder?
                } catch (_: NoSuchMethodException) {
                    surfaceControl.getMethod("getBuiltInDisplay", Int::class.javaPrimitiveType).invoke(null, 0) as IBinder?
                }
                if (displayToken != null) {
                    val mode = if (powerOn) 2 else 0 // POWER_MODE_NORMAL vs POWER_MODE_OFF
                    surfaceControl.getMethod("setDisplayPowerMode", IBinder::class.java, Int::class.javaPrimitiveType)
                        .invoke(null, displayToken, mode)
                }
            } catch (_: Exception) {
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

            val x = (msg.normalizedX / 65535.0f) * msg.screenWidth
            val y = (msg.normalizedY / 65535.0f) * msg.screenHeight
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
                msg.buttons,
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
            val ev = KeyEvent(
                now,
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
            val events = kcm.getEvents(text.toCharArray()) ?: return
            for (ev in events) {
                injectInputEvent(ev)
            }
        }

        fun setClipboard(text: String, pasteAfterSet: Boolean) {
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
                    injectInputEvent(KeyEvent(now, now, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_PASTE, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD))
                    injectInputEvent(KeyEvent(now, now, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_PASTE, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD))
                }
            } catch (_: Exception) {
            }
        }

        private fun injectInputEvent(event: InputEvent) {
            try {
                val imClass = Class.forName("android.hardware.input.InputManager")
                val im = imClass.getMethod("getInstance").invoke(null)
                imClass.getMethod("injectInputEvent", InputEvent::class.java, Int::class.javaPrimitiveType)
                    .invoke(im, event, 0)
            } catch (_: Exception) {
            } finally {
                if (event is MotionEvent) {
                    event.recycle()
                }
            }
        }
    }

    companion object {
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
                System.err.println("DFCP mirror token error: ${ex.message}")
                exitProcess(2)
            }

            val opts = MirrorOptions.parse(args)
            val server = MirrorServerMain(token, opts)
            try {
                server.run()
            } catch (ex: Exception) {
                System.err.println("DFCP mirror server terminated: ${ex.message}")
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
