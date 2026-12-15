package com.droidforge.companion.mirror;

import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Build;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.Surface;
import com.droidforge.companion.protocol.CompanionProtocol;
import java.io.BufferedReader;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.concurrent.atomic.AtomicBoolean;
import org.json.JSONObject;

/**
 * Clean-room {@code app_process} mirroring server hosted inside the unified DroidForge Companion APK.
 *
 * <p>Reads the ephemeral 256-bit {@code DFCP/1} session token from {@code stdin} line 1 (never via CLI arguments),
 * listens exclusively on {@code localabstract:droidforge_mirror}, authenticates via mutual HMAC-SHA256
 * challenge-response, streams H.264/H.265 elementary packets framed with 16-byte {@code MirrorMediaHeader},
 * and injects touch/key/text/power control events via Android InputManager/SurfaceControl APIs.
 */
public final class MirrorServerMain {

    private final byte[] tokenBytes;
    private final MirrorOptions options;
    private final AtomicBoolean running = new AtomicBoolean(true);

    private MirrorServerMain(byte[] tokenBytes, MirrorOptions options) {
        this.tokenBytes = tokenBytes;
        this.options = options;
    }

    public static void main(String[] args) {
        if (Looper.getMainLooper() == null) {
            Looper.prepareMainLooper();
        }

        byte[] token;
        try {
            BufferedReader stdin = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
            String tokenLine = stdin.readLine();
            token = CompanionProtocol.parseHexToken(tokenLine);
        } catch (Exception ex) {
            System.err.println("DFCP mirror token error: " + ex.getMessage());
            System.exit(2);
            return;
        }

        MirrorOptions opts = MirrorOptions.parse(args);
        MirrorServerMain server = new MirrorServerMain(token, opts);
        try {
            server.run();
        } catch (Exception ex) {
            System.err.println("DFCP mirror server terminated: " + ex.getMessage());
            System.exit(1);
        }
    }

    private void run() throws Exception {
        try (LocalServerSocket serverSocket = new LocalServerSocket(CompanionProtocol.MIRROR_SOCKET_NAME);
             LocalSocket client = serverSocket.accept();
             InputStream in = client.getInputStream();
             OutputStream out = client.getOutputStream()) {

            if (!performHandshake(in, out)) {
                return;
            }

            DisplayController displayController = new DisplayController();
            Size sourceSize = displayController.queryDisplaySize();
            Size encodeSize = computeScaledSize(sourceSize.width, sourceSize.height, options.maxSize);

            Thread controlThread = new Thread(() -> runControlLoop(in, displayController), "df-mirror-ctrl");
            controlThread.setDaemon(true);
            controlThread.start();

            streamEncodedVideo(out, displayController, sourceSize, encodeSize);
            running.set(false);
            controlThread.join(500);
        }
    }

    private boolean performHandshake(InputStream in, OutputStream out) throws Exception {
        SecureRandom rng = new SecureRandom();
        byte[] serverNonce = new byte[32];
        rng.nextBytes(serverNonce);

        JSONObject challenge = new JSONObject();
        challenge.put("version", CompanionProtocol.PROTOCOL_VERSION);
        challenge.put("serverNonce", Base64.encodeToString(serverNonce, Base64.NO_WRAP));
        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_HELLO_CHALLENGE,
            challenge.toString().getBytes(StandardCharsets.UTF_8)
        );

        CompanionProtocol.Frame proofFrame = CompanionProtocol.readFrame(in);
        if (proofFrame == null || proofFrame.type != CompanionProtocol.FRAME_AUTH_PROOF) {
            return false;
        }

        JSONObject proofObj = new JSONObject(new String(proofFrame.payload, StandardCharsets.UTF_8));
        byte[] clientNonce = Base64.decode(proofObj.optString("clientNonce", ""), Base64.DEFAULT);
        byte[] clientProof = Base64.decode(proofObj.optString("proof", ""), Base64.DEFAULT);
        boolean ok = CompanionProtocol.verifyAuthProof(tokenBytes, serverNonce, clientNonce, "mirror", clientProof);

        JSONObject ack = new JSONObject();
        ack.put("authenticated", ok);
        if (ok) {
            byte[] serverProof = CompanionProtocol.computeAuthProof(tokenBytes, serverNonce, clientNonce, "mirror-ack");
            ack.put("serverProof", Base64.encodeToString(serverProof, Base64.NO_WRAP));
        } else {
            ack.put("message", "Invalid DFCP/1 mirror session proof.");
        }

        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_AUTH_ACK,
            ack.toString().getBytes(StandardCharsets.UTF_8)
        );
        return ok;
    }

    private void streamEncodedVideo(
        OutputStream out,
        DisplayController displayController,
        Size sourceSize,
        Size encodeSize
    ) throws Exception {
        String mime = "h265".equalsIgnoreCase(options.codec) ? MediaFormat.MIMETYPE_VIDEO_HEVC : MediaFormat.MIMETYPE_VIDEO_AVC;
        MediaFormat format = MediaFormat.createVideoFormat(mime, encodeSize.width, encodeSize.height);
        format.setInteger(MediaFormat.KEY_BIT_RATE, options.bitrateBps);
        format.setInteger(MediaFormat.KEY_FRAME_RATE, options.maxFps);
        format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
        format.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2);
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            format.setInteger(MediaFormat.KEY_MAX_FPS_TO_ENCODER, options.maxFps);
        }

        MediaCodec codec = MediaCodec.createEncoderByType(mime);
        IBinder virtualDisplay = null;
        Surface inputSurface = null;
        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            inputSurface = codec.createInputSurface();
            virtualDisplay = displayController.createMirrorDisplay("droidforge-mirror", sourceSize, encodeSize, inputSurface);
            codec.start();

            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            while (running.get()) {
                int index = codec.dequeueOutputBuffer(info, 20_000L);
                if (index >= 0) {
                    try {
                        ByteBuffer encoded = codec.getOutputBuffer(index);
                        if (encoded != null && info.size > 0) {
                            encoded.position(info.offset);
                            encoded.limit(info.offset + info.size);
                            byte[] packetBytes = new byte[info.size];
                            encoded.get(packetBytes);

                            byte flags = 0;
                            if ((info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) {
                                flags |= CompanionProtocol.MEDIA_FLAG_CONFIG;
                            }
                            if ((info.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0) {
                                flags |= CompanionProtocol.MEDIA_FLAG_KEYFRAME;
                            }

                            long pts = Math.max(0L, info.presentationTimeUs);
                            byte[] header = CompanionProtocol.encodeMirrorMediaHeader(
                                CompanionProtocol.MEDIA_KIND_VIDEO,
                                flags,
                                pts,
                                packetBytes.length
                            );
                            out.write(header);
                            out.write(packetBytes);
                            out.flush();
                        }
                    } finally {
                        codec.releaseOutputBuffer(index, false);
                    }
                    if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                        break;
                    }
                } else if (index == MediaCodec.INFO_TRY_AGAIN_LATER) {
                    continue;
                }
            }
        } finally {
            try {
                codec.stop();
            } catch (Exception ignored) {
            }
            codec.release();
            if (inputSurface != null) {
                inputSurface.release();
            }
            if (virtualDisplay != null) {
                displayController.destroyDisplay(virtualDisplay);
            }
        }
    }

    private void runControlLoop(InputStream in, DisplayController displayController) {
        try {
            while (running.get()) {
                ControlMessage msg = ControlMessage.readNext(in);
                if (msg == null) {
                    break;
                }
                switch (msg.type) {
                    case CompanionProtocol.CONTROL_TOUCH:
                        displayController.injectTouch(msg);
                        break;
                    case CompanionProtocol.CONTROL_KEY:
                        displayController.injectKey(msg);
                        break;
                    case CompanionProtocol.CONTROL_TEXT:
                        displayController.injectText(msg.text);
                        break;
                    case CompanionProtocol.CONTROL_SET_DISPLAY_POWER:
                        displayController.setDisplayPower(msg.powerOn);
                        break;
                    case CompanionProtocol.CONTROL_SET_CLIPBOARD:
                        // Handled gracefully (clipboard binder integration requires ActivityThread context)
                        break;
                    default:
                        break;
                }
            }
        } catch (IOException ignored) {
        } finally {
            running.set(false);
        }
    }

    public static Size computeScaledSize(int width, int height, int maxDimension) {
        if (width <= 0 || height <= 0) {
            return new Size(720, 1280);
        }
        int alignedW = width & ~7;
        int alignedH = height & ~7;
        if (maxDimension <= 0 || Math.max(alignedW, alignedH) <= maxDimension) {
            return new Size(Math.max(16, alignedW), Math.max(16, alignedH));
        }
        boolean landscape = alignedW >= alignedH;
        int major = maxDimension & ~7;
        int minor = ((landscape ? alignedH * major / alignedW : alignedW * major / alignedH)) & ~7;
        minor = Math.max(16, minor);
        return landscape ? new Size(major, minor) : new Size(minor, major);
    }

    public static final class Size {
        public final int width;
        public final int height;

        public Size(int width, int height) {
            this.width = width;
            this.height = height;
        }
    }

    public static final class MirrorOptions {
        public final int maxSize;
        public final int maxFps;
        public final int bitrateBps;
        public final String codec;

        public MirrorOptions(int maxSize, int maxFps, int bitrateBps, String codec) {
            this.maxSize = maxSize;
            this.maxFps = maxFps;
            this.bitrateBps = bitrateBps;
            this.codec = codec;
        }

        public static MirrorOptions parse(String[] args) {
            int maxSize = 1280;
            int maxFps = 60;
            int bitrate = 8_000_000;
            String codec = "h264";
            if (args != null) {
                for (String arg : args) {
                    if (arg == null) continue;
                    if (arg.startsWith("--max-size=")) {
                        maxSize = clampInt(arg.substring(11), 320, 4096, 1280);
                    } else if (arg.startsWith("--fps=")) {
                        maxFps = clampInt(arg.substring(6), 15, 120, 60);
                    } else if (arg.startsWith("--bitrate=")) {
                        bitrate = clampInt(arg.substring(10), 500_000, 50_000_000, 8_000_000);
                    } else if (arg.startsWith("--codec=")) {
                        String val = arg.substring(8).trim();
                        if ("h264".equalsIgnoreCase(val) || "h265".equalsIgnoreCase(val)) {
                            codec = val.toLowerCase();
                        }
                    }
                }
            }
            return new MirrorOptions(maxSize, maxFps, bitrate, codec);
        }

        private static int clampInt(String text, int min, int max, int fallback) {
            try {
                int parsed = Integer.parseInt(text.trim());
                return Math.max(min, Math.min(max, parsed));
            } catch (NumberFormatException ex) {
                return fallback;
            }
        }
    }

    /** Clean-room decoder for host-to-device compact binary {@code MirrorControlMessage} frames. */
    public static final class ControlMessage {
        public final byte type;
        public byte action;
        public long pointerId;
        public int normalizedX;
        public int normalizedY;
        public int screenWidth;
        public int screenHeight;
        public int pressure;
        public int buttons;
        public int androidKeyCode;
        public int repeatCount;
        public int metaState;
        public byte flags;
        public String text = "";
        public boolean pasteAfterSet;
        public boolean powerOn;

        private ControlMessage(byte type) {
            this.type = type;
        }

        public static ControlMessage readNext(InputStream in) throws IOException {
            int first = in.read();
            if (first < 0) {
                return null;
            }
            byte type = (byte) first;
            ControlMessage msg = new ControlMessage(type);

            switch (type) {
                case CompanionProtocol.CONTROL_TOUCH: {
                    byte[] body = readExact(in, 21);
                    ByteBuffer bb = ByteBuffer.wrap(body).order(ByteOrder.BIG_ENDIAN);
                    msg.action = bb.get();
                    msg.pointerId = bb.getLong();
                    msg.normalizedX = bb.getShort() & 0xFFFF;
                    msg.normalizedY = bb.getShort() & 0xFFFF;
                    msg.screenWidth = bb.getShort() & 0xFFFF;
                    msg.screenHeight = bb.getShort() & 0xFFFF;
                    msg.pressure = bb.getShort() & 0xFFFF;
                    msg.buttons = bb.getShort() & 0xFFFF;
                    if (msg.screenWidth <= 0 || msg.screenHeight <= 0 || msg.action < 0 || msg.action > 2) {
                        throw new IOException("Invalid touch control message fields.");
                    }
                    return msg;
                }
                case CompanionProtocol.CONTROL_KEY: {
                    byte[] body = readExact(in, 12);
                    ByteBuffer bb = ByteBuffer.wrap(body).order(ByteOrder.BIG_ENDIAN);
                    msg.action = bb.get();
                    msg.androidKeyCode = bb.getInt();
                    msg.repeatCount = bb.getShort() & 0xFFFF;
                    msg.metaState = bb.getInt();
                    msg.flags = bb.get();
                    if (msg.androidKeyCode < 0 || msg.action < 0 || msg.action > 1) {
                        throw new IOException("Invalid key control message fields.");
                    }
                    return msg;
                }
                case CompanionProtocol.CONTROL_TEXT: {
                    byte[] lenBytes = readExact(in, 4);
                    int len = ByteBuffer.wrap(lenBytes).order(ByteOrder.BIG_ENDIAN).getInt();
                    if (len < 0 || len > CompanionProtocol.MAX_CONTROL_TEXT_BYTES) {
                        throw new IOException("Control text length out of range: " + len);
                    }
                    byte[] utf8 = readExact(in, len);
                    msg.text = new String(utf8, StandardCharsets.UTF_8);
                    return msg;
                }
                case CompanionProtocol.CONTROL_SET_CLIPBOARD: {
                    byte[] hdr = readExact(in, 5);
                    ByteBuffer bb = ByteBuffer.wrap(hdr).order(ByteOrder.BIG_ENDIAN);
                    byte paste = bb.get();
                    if (paste > 1) {
                        throw new IOException("Invalid clipboard paste flag.");
                    }
                    int len = bb.getInt();
                    if (len < 0 || len > CompanionProtocol.MAX_CONTROL_TEXT_BYTES) {
                        throw new IOException("Clipboard length out of range: " + len);
                    }
                    byte[] utf8 = readExact(in, len);
                    msg.pasteAfterSet = paste == 1;
                    msg.text = new String(utf8, StandardCharsets.UTF_8);
                    return msg;
                }
                case CompanionProtocol.CONTROL_SET_DISPLAY_POWER: {
                    int flag = in.read();
                    if (flag < 0 || flag > 1) {
                        throw new IOException("Invalid display power flag.");
                    }
                    msg.powerOn = flag == 1;
                    return msg;
                }
                default:
                    throw new IOException(String.format("Unknown control message type 0x%02X", type));
            }
        }

        private static byte[] readExact(InputStream in, int length) throws IOException {
            byte[] buf = new byte[length];
            int off = 0;
            while (off < length) {
                int n = in.read(buf, off, length - off);
                if (n < 0) {
                    throw new EOFException("Unexpected EOF reading mirror control message.");
                }
                off += n;
            }
            return buf;
        }
    }

    private static final class DisplayController {
        private long downTimeMs;

        Size queryDisplaySize() {
            try {
                Class<?> dmGlobal = Class.forName("android.hardware.display.DisplayManagerGlobal");
                Object instance = dmGlobal.getMethod("getInstance").invoke(null);
                Object displayInfo = dmGlobal.getMethod("getDisplayInfo", int.class).invoke(instance, 0);
                if (displayInfo != null) {
                    int w = displayInfo.getClass().getField("logicalWidth").getInt(displayInfo);
                    int h = displayInfo.getClass().getField("logicalHeight").getInt(displayInfo);
                    if (w > 0 && h > 0) {
                        return new Size(w, h);
                    }
                }
            } catch (Exception ignored) {
            }
            return new Size(1080, 2400);
        }

        IBinder createMirrorDisplay(String name, Size source, Size target, Surface surface) throws Exception {
            Class<?> surfaceControl = Class.forName("android.view.SurfaceControl");
            Method createDisplay = findSurfaceControlCreateDisplay(surfaceControl);
            IBinder token = (IBinder) createDisplay.invoke(null, name, false);

            surfaceControl.getMethod("openTransaction").invoke(null);
            try {
                Method setSurface = surfaceControl.getMethod("setDisplaySurface", IBinder.class, Surface.class);
                setSurface.invoke(null, token, surface);

                android.graphics.Rect layerStackRect = new android.graphics.Rect(0, 0, source.width, source.height);
                android.graphics.Rect displayRect = new android.graphics.Rect(0, 0, target.width, target.height);
                Method setProjection = surfaceControl.getMethod(
                    "setDisplayProjection",
                    IBinder.class,
                    int.class,
                    android.graphics.Rect.class,
                    android.graphics.Rect.class
                );
                setProjection.invoke(null, token, 0, layerStackRect, displayRect);

                Method setLayerStack = surfaceControl.getMethod("setDisplayLayerStack", IBinder.class, int.class);
                setLayerStack.invoke(null, token, 0);
            } finally {
                surfaceControl.getMethod("closeTransaction").invoke(null);
            }
            return token;
        }

        void destroyDisplay(IBinder token) {
            try {
                Class<?> surfaceControl = Class.forName("android.view.SurfaceControl");
                surfaceControl.getMethod("destroyDisplay", IBinder.class).invoke(null, token);
            } catch (Exception ignored) {
            }
        }

        void setDisplayPower(boolean powerOn) {
            try {
                Class<?> surfaceControl = Class.forName("android.view.SurfaceControl");
                IBinder displayToken = null;
                try {
                    displayToken = (IBinder) surfaceControl.getMethod("getInternalDisplayToken").invoke(null);
                } catch (NoSuchMethodException ignored) {
                    displayToken = (IBinder) surfaceControl.getMethod("getBuiltInDisplay", int.class).invoke(null, 0);
                }
                if (displayToken != null) {
                    int mode = powerOn ? 2 : 0; // POWER_MODE_NORMAL vs POWER_MODE_OFF
                    surfaceControl.getMethod("setDisplayPowerMode", IBinder.class, int.class).invoke(null, displayToken, mode);
                }
            } catch (Exception ignored) {
            }
        }

        void injectTouch(ControlMessage msg) {
            long now = SystemClock.uptimeMillis();
            int androidAction;
            if (msg.action == 0) {
                downTimeMs = now;
                androidAction = MotionEvent.ACTION_DOWN;
            } else if (msg.action == 1) {
                androidAction = MotionEvent.ACTION_UP;
            } else {
                androidAction = MotionEvent.ACTION_MOVE;
            }

            float x = (msg.normalizedX / 65535.0f) * msg.screenWidth;
            float y = (msg.normalizedY / 65535.0f) * msg.screenHeight;
            MotionEvent.PointerProperties[] props = { new MotionEvent.PointerProperties() };
            props[0].id = (int) msg.pointerId;
            props[0].toolType = MotionEvent.TOOL_TYPE_FINGER;

            MotionEvent.PointerCoords[] coords = { new MotionEvent.PointerCoords() };
            coords[0].x = x;
            coords[0].y = y;
            coords[0].pressure = msg.pressure / 65535.0f;
            coords[0].size = 1.0f;

            MotionEvent ev = MotionEvent.obtain(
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
                0
            );
            injectInputEvent(ev);
        }

        void injectKey(ControlMessage msg) {
            long now = SystemClock.uptimeMillis();
            int action = msg.action == 0 ? KeyEvent.ACTION_DOWN : KeyEvent.ACTION_UP;
            KeyEvent ev = new KeyEvent(
                now,
                now,
                action,
                msg.androidKeyCode,
                msg.repeatCount,
                msg.metaState,
                KeyCharacterMap.VIRTUAL_KEYBOARD,
                0,
                msg.flags & 0xFF,
                InputDevice.SOURCE_KEYBOARD
            );
            injectInputEvent(ev);
        }

        void injectText(String text) {
            if (text == null || text.isEmpty()) {
                return;
            }
            KeyCharacterMap kcm = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD);
            KeyEvent[] events = kcm.getEvents(text.toCharArray());
            if (events != null) {
                for (KeyEvent ev : events) {
                    injectInputEvent(ev);
                }
            }
        }

        private static Method findSurfaceControlCreateDisplay(Class<?> surfaceControl) throws NoSuchMethodException {
            return surfaceControl.getMethod("createDisplay", String.class, boolean.class);
        }

        private static void injectInputEvent(InputEvent event) {
            try {
                Class<?> imClass = Class.forName("android.hardware.input.InputManager");
                Object im = imClass.getMethod("getInstance").invoke(null);
                imClass.getMethod("injectInputEvent", InputEvent.class, int.class).invoke(im, event, 0);
            } catch (Exception ignored) {
            } finally {
                if (event instanceof MotionEvent) {
                    ((MotionEvent) event).recycle();
                }
            }
        }
    }
}
