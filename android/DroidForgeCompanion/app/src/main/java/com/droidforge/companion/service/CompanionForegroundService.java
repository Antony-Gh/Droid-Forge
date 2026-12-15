package com.droidforge.companion.service;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Build;
import android.os.IBinder;
import android.util.Base64;
import com.droidforge.companion.data.CompanionDataExporter;
import com.droidforge.companion.protocol.CompanionProtocol;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Foreground service hosting the loopback {@code localabstract:droidforge_companion} DFCP/1 listener.
 * Never opens network sockets on LAN interfaces and rejects unauthenticated or non-allowlisted RPC calls.
 */
public final class CompanionForegroundService extends Service {

    public static final String EXTRA_TOKEN = "df_token";
    public static final String ACTION_STOP = "com.droidforge.companion.ACTION_STOP";
    private static final String CHANNEL_ID = "droidforge_companion_session";
    private static final int NOTIFICATION_ID = 2001;

    private static final AtomicReference<String> LAST_STATUS = new AtomicReference<>("Idle");

    private final AtomicBoolean running = new AtomicBoolean(false);
    private final SecureRandom secureRandom = new SecureRandom();
    private ExecutorService executor;
    private volatile LocalServerSocket serverSocket;
    private volatile byte[] activeTokenBytes;
    private CompanionDataExporter exporter;

    public static String getLastStatus() {
        return LAST_STATUS.get();
    }

    @Override
    public void onCreate() {
        super.onCreate();
        exporter = new CompanionDataExporter(this);
        executor = Executors.newSingleThreadExecutor();
        createNotificationChannel();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && ACTION_STOP.equals(intent.getAction())) {
            LAST_STATUS.set("Stopped");
            stopSelf();
            return START_NOT_STICKY;
        }

        String rawToken = intent != null ? intent.getStringExtra(EXTRA_TOKEN) : null;
        byte[] parsedToken;
        try {
            parsedToken = CompanionProtocol.parseHexToken(rawToken);
        } catch (IllegalArgumentException ex) {
            LAST_STATUS.set("Rejected invalid session token");
            stopSelf();
            return START_NOT_STICKY;
        }

        activeTokenBytes = parsedToken;
        startForegroundCompat();

        if (running.compareAndSet(false, true)) {
            executor.execute(this::runAcceptLoop);
        }

        LAST_STATUS.set("Listening on localabstract:" + CompanionProtocol.COMPANION_SOCKET_NAME);
        return START_NOT_STICKY;
    }

    @Override
    public void onDestroy() {
        running.set(false);
        LocalServerSocket sock = serverSocket;
        serverSocket = null;
        if (sock != null) {
            try {
                sock.close();
            } catch (IOException ignored) {
            }
        }
        if (executor != null) {
            executor.shutdownNow();
        }
        LAST_STATUS.set("Idle");
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    private void runAcceptLoop() {
        try (LocalServerSocket server = new LocalServerSocket(CompanionProtocol.COMPANION_SOCKET_NAME)) {
            serverSocket = server;
            while (running.get()) {
                LocalSocket client = server.accept();
                if (client != null) {
                    handleClient(client);
                }
            }
        } catch (IOException ex) {
            if (running.get()) {
                LAST_STATUS.set("Socket closed: " + ex.getMessage());
            }
        }
    }

    private void handleClient(LocalSocket client) {
        byte[] token = activeTokenBytes;
        if (token == null) {
            closeQuietly(client);
            return;
        }

        try (LocalSocket socket = client;
             InputStream in = socket.getInputStream();
             OutputStream out = socket.getOutputStream()) {

            if (!performHandshake(in, out, token)) {
                return;
            }

            LAST_STATUS.set("Authenticated session active");
            while (running.get()) {
                CompanionProtocol.Frame frame = CompanionProtocol.readFrame(in);
                if (frame == null || frame.type == CompanionProtocol.FRAME_CLOSE) {
                    break;
                }
                if (frame.type != CompanionProtocol.FRAME_RPC_REQUEST) {
                    sendErrorResponse(out, "", "Unexpected DFCP frame type.");
                    continue;
                }
                dispatchRpcRequest(frame.payload, out);
            }
        } catch (IOException | JSONException ignored) {
        }
    }

    private boolean performHandshake(InputStream in, OutputStream out, byte[] token) throws IOException, JSONException {
        byte[] serverNonce = new byte[32];
        secureRandom.nextBytes(serverNonce);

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
        byte[] proofBytes = Base64.decode(proofObj.optString("proof", ""), Base64.DEFAULT);

        boolean verified = CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "companion", proofBytes);
        JSONObject ack = new JSONObject();
        ack.put("authenticated", verified);
        if (verified) {
            byte[] ackProof = CompanionProtocol.computeAuthProof(token, serverNonce, clientNonce, "companion-ack");
            ack.put("serverProof", Base64.encodeToString(ackProof, Base64.NO_WRAP));
        } else {
            ack.put("message", "Invalid DFCP/1 session authentication proof.");
        }

        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_AUTH_ACK,
            ack.toString().getBytes(StandardCharsets.UTF_8)
        );
        return verified;
    }

    private void dispatchRpcRequest(byte[] payload, OutputStream out) throws IOException, JSONException {
        JSONObject req = new JSONObject(new String(payload, StandardCharsets.UTF_8));
        String id = req.optString("id", "");
        String method = req.optString("method", "");

        if (!CompanionProtocol.isAllowlistedMethod(method)) {
            sendErrorResponse(out, id, "Method is not allowlisted: " + method);
            return;
        }

        try {
            JSONObject result;
            switch (method) {
                case "companion.ping":
                    result = new JSONObject().put("pong", true);
                    break;
                case "companion.capabilities":
                    result = exporter.buildCapabilities();
                    break;
                case "pim.contacts.export":
                    result = exporter.exportContacts();
                    break;
                case "pim.calllog.export":
                    result = exporter.exportCallLogs();
                    break;
                case "pim.sms.export":
                    result = exporter.exportSms();
                    break;
                case "backup.roots":
                    result = exporter.getBackupRoots();
                    break;
                case "backup.stream": {
                    JSONObject params = req.optJSONObject("params");
                    String path = params != null ? params.optString("path", "") : "";
                    result = exporter.streamBackupFile(path, out);
                    break;
                }
                default:
                    sendErrorResponse(out, id, "Method must run on dedicated mirror endpoint: " + method);
                    return;
            }

            JSONObject resp = new JSONObject();
            resp.put("id", id);
            resp.put("ok", true);
            resp.put("result", result);
            CompanionProtocol.writeFrame(
                out,
                CompanionProtocol.FRAME_RPC_RESPONSE,
                resp.toString().getBytes(StandardCharsets.UTF_8)
            );
        } catch (SecurityException | IOException | IllegalArgumentException ex) {
            sendErrorResponse(out, id, ex.getMessage() != null ? ex.getMessage() : "Companion RPC error.");
        }
    }

    private static void sendErrorResponse(OutputStream out, String id, String error) throws IOException, JSONException {
        JSONObject resp = new JSONObject();
        resp.put("id", id);
        resp.put("ok", false);
        resp.put("error", error);
        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_RPC_RESPONSE,
            resp.toString().getBytes(StandardCharsets.UTF_8)
        );
    }

    private void startForegroundCompat() {
        Notification notification = new Notification.Builder(this, CHANNEL_ID)
            .setContentTitle("DroidForge Companion")
            .setContentText("Authenticated USB workstation bridge active")
            .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
            .setOngoing(true)
            .build();

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
        } else {
            startForeground(NOTIFICATION_ID, notification);
        }
    }

    private void createNotificationChannel() {
        NotificationChannel channel = new NotificationChannel(
            CHANNEL_ID,
            "DroidForge Companion Session",
            NotificationManager.IMPORTANCE_LOW
        );
        NotificationManager mgr = getSystemService(NotificationManager.class);
        if (mgr != null) {
            mgr.createNotificationChannel(channel);
        }
    }

    private static void closeQuietly(LocalSocket socket) {
        try {
            socket.close();
        } catch (IOException ignored) {
        }
    }
}
