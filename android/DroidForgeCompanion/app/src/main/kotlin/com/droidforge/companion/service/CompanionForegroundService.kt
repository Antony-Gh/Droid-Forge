package com.droidforge.companion.service

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.LocalServerSocket
import android.net.LocalSocket
import android.os.Build
import android.os.IBinder
import android.util.Base64
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.droidforge.companion.R
import com.droidforge.companion.data.CompanionDataExporter
import com.droidforge.companion.protocol.CompanionProtocol
import com.droidforge.companion.ui.MainActivity
import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.SecureRandom
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/**
 * Foreground service hosting the loopback `localabstract:droidforge_companion` DFCP/1 listener.
 * Never opens network sockets on LAN interfaces and rejects unauthenticated or non-allowlisted RPC calls.
 */
class CompanionForegroundService : Service() {

    private val running = AtomicBoolean(false)
    private val authenticatedClientActive = AtomicBoolean(false)
    private val secureRandom = SecureRandom()
    private var executor: ExecutorService? = null

    @Volatile
    private var serverSocket: LocalServerSocket? = null

    @Volatile
    private var activeTokenBytes: ByteArray? = null

    private lateinit var exporter: CompanionDataExporter

    override fun onCreate() {
        super.onCreate()
        exporter = CompanionDataExporter(this)
        executor = Executors.newSingleThreadExecutor()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Call startForeground immediately whenever started via startForegroundService on Android 8+.
        startForegroundCompat()

        if (intent?.action == ACTION_STOP) {
            running.set(false)
            clearActiveToken()
            closeServerSocket()
            updateStatus("Stopped", active = false)
            ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
            stopSelf()
            return START_NOT_STICKY
        }

        val rawToken = intent?.getStringExtra(EXTRA_TOKEN)
        val parsedToken = try {
            CompanionProtocol.parseHexToken(rawToken)
        } catch (_: IllegalArgumentException) {
            if (!running.get()) {
                updateStatus("Rejected invalid session token", active = false)
                ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
            return START_NOT_STICKY
        }

        // Prevent hijacking an actively authenticated DFCP session with a new token intent.
        if (authenticatedClientActive.get()) {
            parsedToken.fill(0)
            return START_NOT_STICKY
        }

        val previousToken = activeTokenBytes
        activeTokenBytes = parsedToken
        previousToken?.fill(0)

        if (running.compareAndSet(false, true)) {
            executor?.execute(::runAcceptLoop)
        }

        updateStatus("Listening on localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}", active = true)
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        running.set(false)
        authenticatedClientActive.set(false)
        clearActiveToken()
        closeServerSocket()
        executor?.shutdownNow()
        updateStatus("Idle", active = false)
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun clearActiveToken() {
        val prev = activeTokenBytes
        activeTokenBytes = null
        prev?.fill(0)
    }

    private fun closeServerSocket() {
        val sock = serverSocket
        serverSocket = null
        if (sock != null) {
            try {
                sock.close()
            } catch (_: IOException) {
            }
        }
    }

    private fun runAcceptLoop() {
        try {
            LocalServerSocket(CompanionProtocol.COMPANION_SOCKET_NAME).use { server ->
                serverSocket = server
                while (running.get()) {
                    val client = server.accept() ?: continue
                    handleClient(client)
                }
            }
        } catch (ex: IOException) {
            if (running.get()) {
                updateStatus("Socket closed: ${ex.message}", active = false)
            }
        }
    }

    private fun handleClient(client: LocalSocket) {
        val token = activeTokenBytes
        if (token == null) {
            closeQuietly(client)
            return
        }

        try {
            client.use { socket ->
                // Enforce bounded timeout during unauthenticated handshake to stop stalled clients.
                try {
                    socket.soTimeout = HANDSHAKE_TIMEOUT_MS
                } catch (_: IOException) {
                }

                socket.inputStream.use { input ->
                    socket.outputStream.use { out ->
                        if (!performHandshake(input, out, token)) {
                            return
                        }

                        try {
                            socket.soTimeout = 0
                        } catch (_: IOException) {
                        }

                        authenticatedClientActive.set(true)
                        updateStatus("Authenticated session active", active = true)
                        try {
                            while (running.get()) {
                                val frame = CompanionProtocol.readFrame(input) ?: break
                                if (frame.type == CompanionProtocol.FRAME_CLOSE) break
                                if (frame.type != CompanionProtocol.FRAME_RPC_REQUEST) {
                                    sendErrorResponse(out, "", "Unexpected DFCP frame type.")
                                    continue
                                }
                                dispatchRpcRequest(frame.payload, out)
                            }
                        } finally {
                            authenticatedClientActive.set(false)
                            if (running.get()) {
                                updateStatus("Listening on localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}", active = true)
                            }
                        }
                    }
                }
            }
        } catch (_: IOException) {
        } catch (_: JSONException) {
        }
    }

    @Throws(IOException::class, JSONException::class)
    private fun performHandshake(input: InputStream, out: OutputStream, token: ByteArray): Boolean {
        val serverNonce = ByteArray(32).also(secureRandom::nextBytes)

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
        val proofBytes = Base64.decode(proofObj.optString("proof", ""), Base64.DEFAULT)

        val verified = CompanionProtocol.verifyAuthProof(token, serverNonce, clientNonce, "companion", proofBytes)
        val ack = JSONObject().apply {
            put("authenticated", verified)
            if (verified) {
                val ackProof = CompanionProtocol.computeAuthProof(token, serverNonce, clientNonce, "companion-ack")
                put("serverProof", Base64.encodeToString(ackProof, Base64.NO_WRAP))
            } else {
                put("message", "Invalid DFCP/1 session authentication proof.")
            }
        }

        CompanionProtocol.writeFrame(
            out,
            CompanionProtocol.FRAME_AUTH_ACK,
            ack.toString().toByteArray(Charsets.UTF_8),
        )
        return verified
    }

    @Throws(IOException::class, JSONException::class)
    private fun dispatchRpcRequest(payload: ByteArray, out: OutputStream) {
        val req = JSONObject(String(payload, Charsets.UTF_8))
        val id = req.optString("id", "")
        val method = req.optString("method", "")

        if (!CompanionProtocol.isAllowlistedMethod(method)) {
            sendErrorResponse(out, id, "Method is not allowlisted: $method")
            return
        }

        try {
            val result: JSONObject = when (method) {
                "companion.ping" -> JSONObject().put("pong", true)
                "companion.capabilities" -> exporter.buildCapabilities()
                "pim.contacts.export" -> exporter.exportContacts()
                "pim.calllog.export" -> exporter.exportCallLogs()
                "pim.sms.export" -> exporter.exportSms()
                "backup.roots" -> exporter.getBackupRoots()
                "backup.stream" -> {
                    val path = req.optJSONObject("params")?.optString("path", "").orEmpty()
                    exporter.streamBackupFile(path, out)
                }
                else -> {
                    sendErrorResponse(out, id, "Method must run on dedicated mirror endpoint: $method")
                    return
                }
            }

            val resp = JSONObject().apply {
                put("id", id)
                put("ok", true)
                put("result", result)
            }
            CompanionProtocol.writeFrame(
                out,
                CompanionProtocol.FRAME_RPC_RESPONSE,
                resp.toString().toByteArray(Charsets.UTF_8),
            )
        } catch (ex: SecurityException) {
            sendErrorResponse(out, id, ex.message ?: "Companion RPC permission error.")
        } catch (ex: IOException) {
            sendErrorResponse(out, id, ex.message ?: "Companion RPC I/O error.")
        } catch (ex: IllegalArgumentException) {
            sendErrorResponse(out, id, ex.message ?: "Companion RPC argument error.")
        }
    }

    private fun startForegroundCompat() {
        val launchIntent = Intent(this, MainActivity::class.java)
        val pendingFlags = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        val contentIntent = PendingIntent.getActivity(this, 0, launchIntent, pendingFlags)

        val stopIntent = Intent(this, CompanionForegroundService::class.java).apply {
            action = ACTION_STOP
        }
        val stopPendingIntent = PendingIntent.getService(this, 1, stopIntent, pendingFlags)

        val notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle(getString(R.string.app_name))
            .setContentText("Authenticated USB workstation bridge active")
            .setSmallIcon(R.drawable.ic_stat_droidforge)
            .setContentIntent(contentIntent)
            .addAction(0, getString(R.string.action_stop_bridge), stopPendingIntent)
            .setOngoing(true)
            .build()

        val serviceType = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC
        } else {
            0
        }
        ServiceCompat.startForeground(this, NOTIFICATION_ID, notification, serviceType)
    }

    private fun createNotificationChannel() {
        val channel = NotificationChannel(
            CHANNEL_ID,
            "DroidForge Companion Session",
            NotificationManager.IMPORTANCE_LOW,
        )
        ContextCompat.getSystemService(this, NotificationManager::class.java)
            ?.createNotificationChannel(channel)
    }

    companion object {
        const val EXTRA_TOKEN = "df_token"
        const val ACTION_STOP = "com.droidforge.companion.ACTION_STOP"
        private const val CHANNEL_ID = "droidforge_companion_session"
        private const val NOTIFICATION_ID = 2001
        private const val HANDSHAKE_TIMEOUT_MS = 10_000

        private val lastStatus = AtomicReference("Idle")
        private val bridgeActive = AtomicBoolean(false)
        private val statusListeners = CopyOnWriteArraySet<(String, Boolean) -> Unit>()

        fun getLastStatus(): String = lastStatus.get()

        fun isBridgeActive(): Boolean = bridgeActive.get()

        fun addStatusListener(listener: (String, Boolean) -> Unit) {
            statusListeners.add(listener)
        }

        fun removeStatusListener(listener: (String, Boolean) -> Unit) {
            statusListeners.remove(listener)
        }

        private fun updateStatus(status: String, active: Boolean) {
            lastStatus.set(status)
            bridgeActive.set(active)
            for (listener in statusListeners) {
                try {
                    listener(status, active)
                } catch (_: Throwable) {
                }
            }
        }

        @Throws(IOException::class, JSONException::class)
        private fun sendErrorResponse(out: OutputStream, id: String, error: String) {
            val resp = JSONObject().apply {
                put("id", id)
                put("ok", false)
                put("error", error)
            }
            CompanionProtocol.writeFrame(
                out,
                CompanionProtocol.FRAME_RPC_RESPONSE,
                resp.toString().toByteArray(Charsets.UTF_8),
            )
        }

        private fun closeQuietly(socket: LocalSocket) {
            try {
                socket.close()
            } catch (_: IOException) {
            }
        }
    }
}
