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
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.droidforge.companion.R
import com.droidforge.companion.data.CompanionDataExporter
import com.droidforge.companion.protocol.CompanionProtocol
import com.droidforge.companion.ui.MainActivity
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.SocketTimeoutException
import java.security.MessageDigest
import java.security.SecureRandom
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.UUID
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

/**
 * Foreground service hosting the loopback `localabstract:droidforge_companion` DFCP/1 listener.
 * Never opens network sockets on LAN interfaces and rejects unauthenticated or non-allowlisted RPC calls.
 */
class CompanionForegroundService : Service() {

    private val running = AtomicBoolean(false)
    private val activeClientCount = AtomicInteger(0)
    private val secureRandom = SecureRandom()
    private var acceptExecutor: ExecutorService? = null
    private var clientExecutor: ExecutorService? = null

    @Volatile
    private var serverSocket: LocalServerSocket? = null

    @Volatile
    private var activeTokenBytes: ByteArray? = null

    private lateinit var exporter: CompanionDataExporter

    override fun onCreate() {
        super.onCreate()
        exporter = CompanionDataExporter(this)
        acceptExecutor = Executors.newSingleThreadExecutor()
        clientExecutor = Executors.newCachedThreadPool()
        createNotificationChannel()
        appendLog("I", "CompanionForegroundService created")
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Call startForeground immediately whenever started via startForegroundService on Android 8+.
        startForegroundCompat()

        if (intent?.action == ACTION_STOP) {
            if (!isAuthorizedStopIntent(intent)) {
                appendLog("W", "Rejected unauthorized ACTION_STOP intent")
                if (!running.get()) {
                    ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
                    stopSelf()
                }
                return START_NOT_STICKY
            }

            appendLog("I", "Received authorized ACTION_STOP; shutting down DFCP bridge")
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
        } catch (ex: IllegalArgumentException) {
            appendLog("W", "Rejected companion start intent due to invalid DFCP token: ${ex.message}")
            if (!running.get()) {
                updateStatus("Rejected invalid session token", active = false)
                ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
            return START_NOT_STICKY
        }

        // Prevent hijacking an actively authenticated DFCP session with a new token while clients are active.
        if (activeClientCount.get() > 0) {
            parsedToken.fill(0)
            appendLog("W", "Ignored start intent with new DFCP token while ${activeClientCount.get()} authenticated session(s) are active")
            return START_NOT_STICKY
        }

        val previousToken = activeTokenBytes
        activeTokenBytes = parsedToken
        previousToken?.fill(0)

        if (running.compareAndSet(false, true)) {
            appendLog("I", "Starting DFCP accept loop on localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}")
            acceptExecutor?.execute(::runAcceptLoop)
        } else {
            appendLog("I", "Rotated DFCP session token while accept loop is listening")
        }

        updateStatus("Listening on localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}", active = true)
        return START_NOT_STICKY
    }

    override fun onTimeout(startId: Int, fgsType: Int) {
        appendLog("W", "Foreground service timeout reached (fgsType=$fgsType); shutting down DFCP bridge cleanly")
        running.set(false)
        clearActiveToken()
        closeServerSocket()
        updateStatus("Stopped (foreground timeout)", active = false)
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        stopSelf(startId)
    }

    override fun onDestroy() {
        appendLog("I", "CompanionForegroundService destroying (running=${running.get()})")
        running.set(false)
        activeClientCount.set(0)
        clearActiveToken()
        closeServerSocket()
        acceptExecutor?.shutdownNow()
        clientExecutor?.shutdownNow()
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
            } catch (ex: IOException) {
                appendLog("W", "Error closing LocalServerSocket: ${ex.message}")
            }
        }
    }

    private fun isAuthorizedStopIntent(intent: Intent): Boolean =
        isStopRequestAuthorized(
            providedSecret = intent.getStringExtra(EXTRA_INTERNAL_STOP_SECRET),
            providedTokenHex = intent.getStringExtra(EXTRA_TOKEN),
            expectedSecret = processStopSecret,
            activeTokenBytes = activeTokenBytes,
        )

    private fun runAcceptLoop() {
        try {
            LocalServerSocket(CompanionProtocol.COMPANION_SOCKET_NAME).use { server ->
                serverSocket = server
                appendLog("I", "Bound localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}; waiting for DFCP client")
                while (running.get()) {
                    val client = server.accept() ?: continue
                    if (activeClientCount.get() >= MAX_CONCURRENT_CLIENTS) {
                        appendLog("W", "Rejected DFCP client because max concurrent limit ($MAX_CONCURRENT_CLIENTS) is active")
                        closeQuietly(client)
                        continue
                    }

                    appendLog("I", "Accepted incoming DFCP connection")
                    val workerPool = clientExecutor
                    if (workerPool != null && !workerPool.isShutdown) {
                        workerPool.execute { handleClient(client) }
                    } else {
                        handleClient(client)
                    }
                }
            }
        } catch (ex: IOException) {
            if (running.get()) {
                appendLog("E", "DFCP server socket accept loop failed: ${ex.javaClass.simpleName}: ${ex.message}")
                updateStatus("Socket closed: ${ex.message}", active = false)
            } else {
                appendLog("I", "DFCP server socket closed normally")
            }
        } catch (t: Throwable) {
            appendLog("E", "Unexpected throwable in DFCP accept loop: ${t.javaClass.simpleName}: ${t.message}")
            if (running.get()) {
                updateStatus("Bridge error: ${t.message}", active = false)
            }
        } finally {
            running.set(false)
            closeServerSocket()
        }
    }

    private fun handleClient(client: LocalSocket) {
        val sharedToken = activeTokenBytes
        if (sharedToken == null) {
            appendLog("W", "Closed incoming DFCP client because no active session token is loaded")
            closeQuietly(client)
            return
        }

        // Copy token locally so rotating/clearing activeTokenBytes never zeros an in-progress handshake.
        val tokenCopy = sharedToken.copyOf()
        try {
            client.use { socket ->
                // Enforce bounded timeout during unauthenticated handshake to stop stalled clients.
                try {
                    socket.soTimeout = HANDSHAKE_TIMEOUT_MS
                } catch (ex: IOException) {
                    appendLog("W", "Failed setting handshake timeout: ${ex.message}")
                }

                socket.inputStream.use { input ->
                    socket.outputStream.use { out ->
                        if (!performHandshake(input, out, tokenCopy)) {
                            appendLog("W", "DFCP client rejected during handshake")
                            return
                        }

                        try {
                            socket.soTimeout = IDLE_TIMEOUT_MS
                        } catch (ex: IOException) {
                            appendLog("W", "Failed setting post-auth idle timeout: ${ex.message}")
                        }

                        if (activeClientCount.incrementAndGet() > MAX_CONCURRENT_CLIENTS) {
                            activeClientCount.decrementAndGet()
                            appendLog("W", "Rejected DFCP client after reaching max concurrent limit ($MAX_CONCURRENT_CLIENTS)")
                            return
                        }
                        appendLog("I", "DFCP mutual authentication succeeded; active sessions=${activeClientCount.get()}")
                        updateStatus("Authenticated session active (${activeClientCount.get()})", active = true)
                        try {
                            while (running.get()) {
                                val frame = CompanionProtocol.readFrame(input)
                                if (frame == null) {
                                    appendLog("I", "DFCP client closed stream (EOF)")
                                    break
                                }
                                if (frame.type == CompanionProtocol.FRAME_CLOSE) {
                                    appendLog("I", "DFCP client sent Close frame")
                                    break
                                }
                                if (frame.type != CompanionProtocol.FRAME_RPC_REQUEST) {
                                    appendLog("W", "Unexpected DFCP frame type 0x${String.format(Locale.US, "%02X", frame.type)} in session")
                                    sendErrorResponse(out, "", "Unexpected DFCP frame type.")
                                    continue
                                }
                                dispatchRpcRequest(frame.payload, out)
                            }
                        } catch (_: SocketTimeoutException) {
                            appendLog("W", "DFCP session timed out after ${IDLE_TIMEOUT_MS / 1000}s idle; closing stale socket")
                        } finally {
                            val remaining = activeClientCount.decrementAndGet().coerceAtLeast(0)
                            if (running.get()) {
                                updateStatus(
                                    if (remaining > 0) "Authenticated session active ($remaining)" else "Listening on localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}",
                                    active = true,
                                )
                            }
                        }
                    }
                }
            }
        } catch (_: SocketTimeoutException) {
            appendLog("W", "DFCP handshake timed out waiting for client frame")
        } catch (ex: EOFException) {
            appendLog("W", "DFCP session ended with unexpected EOF: ${ex.message}")
        } catch (ex: IOException) {
            appendLog("W", "DFCP session I/O closed: ${ex.javaClass.simpleName}: ${ex.message}")
        } catch (ex: JSONException) {
            appendLog("W", "DFCP session received malformed JSON: ${ex.message}")
        } catch (t: Throwable) {
            appendLog("E", "DFCP client handler crashed: ${t.javaClass.simpleName}: ${t.message}")
        } finally {
            tokenCopy.fill(0)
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
        if (proofFrame == null) {
            appendLog("W", "DFCP handshake failed: peer closed stream before sending AuthProof (EOF)")
            return false
        }
        if (proofFrame.type != CompanionProtocol.FRAME_AUTH_PROOF) {
            appendLog("W", "DFCP handshake failed: expected AuthProof frame, received 0x${String.format(Locale.US, "%02X", proofFrame.type)}")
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
        if (!verified) {
            appendLog("W", "DFCP handshake rejected: HMAC-SHA256 client proof verification failed")
        }
        return verified
    }

    @Throws(IOException::class, JSONException::class)
    private fun dispatchRpcRequest(payload: ByteArray, out: OutputStream) {
        val req = JSONObject(String(payload, Charsets.UTF_8))
        val id = req.optString("id", "")
        val method = req.optString("method", "")

        if (!CompanionProtocol.isAllowlistedMethod(method)) {
            appendLog("W", "Blocked non-allowlisted DFCP RPC method: $method")
            sendErrorResponse(out, id, "Method is not allowlisted: $method")
            return
        }

        try {
            val result: JSONObject = when (method) {
                "companion.ping" -> JSONObject().put("pong", true)
                "companion.capabilities" -> exporter.buildCapabilities()
                "companion.logs" -> JSONObject().put("items", JSONArray(getRecentLogs()))
                "companion.telemetry" -> exporter.buildTelemetry()
                "clipboard.get" -> exporter.readClipboard()
                "clipboard.set" -> {
                    val text = req.optJSONObject("params")?.optString("text", "")
                        ?: throw IllegalArgumentException("Missing clipboard text parameter.")
                    exporter.writeClipboard(text)
                }
                "pim.contacts.export" -> exporter.exportContacts()
                "pim.calllog.export" -> exporter.exportCallLogs()
                "pim.sms.export" -> exporter.exportSms()
                "backup.roots" -> exporter.getBackupRoots()
                "backup.stream" -> {
                    val path = req.optJSONObject("params")?.optString("path", "").orEmpty()
                    exporter.streamBackupFile(path, out)
                }
                else -> {
                    appendLog("W", "Rejected mirror-only DFCP RPC on companion socket: $method")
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
            appendLog("I", "Completed DFCP RPC: $method")
        } catch (ex: SecurityException) {
            appendLog("W", "DFCP RPC '$method' denied permission: ${ex.message}")
            sendErrorResponse(out, id, ex.message ?: "Companion RPC permission error.")
        } catch (ex: IOException) {
            appendLog("W", "DFCP RPC '$method' I/O failure: ${ex.message}")
            sendErrorResponse(out, id, ex.message ?: "Companion RPC I/O error.")
        } catch (ex: IllegalArgumentException) {
            appendLog("W", "DFCP RPC '$method' invalid arguments: ${ex.message}")
            sendErrorResponse(out, id, ex.message ?: "Companion RPC argument error.")
        } catch (ex: Exception) {
            appendLog("E", "DFCP RPC '$method' threw unexpected ${ex.javaClass.simpleName}: ${ex.message}")
            sendErrorResponse(out, id, ex.message ?: "Companion RPC internal error.")
        }
    }

    private fun startForegroundCompat() {
        val launchIntent = Intent(this, MainActivity::class.java)
        val pendingFlags = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        val contentIntent = PendingIntent.getActivity(this, 0, launchIntent, pendingFlags)

        val stopIntent = createStopIntent(this)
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
        const val EXTRA_INTERNAL_STOP_SECRET = "df_stop_secret"
        const val ACTION_STOP = "com.droidforge.companion.ACTION_STOP"
        private const val TAG = "DroidForgeDFCP"
        private const val CHANNEL_ID = "droidforge_companion_session"
        private const val NOTIFICATION_ID = 2001
        private const val HANDSHAKE_TIMEOUT_MS = 10_000
        private const val IDLE_TIMEOUT_MS = 120_000
        private const val MAX_CONCURRENT_CLIENTS = 6
        private const val MAX_LOG_ENTRIES = 120

        private val processStopSecret: String = UUID.randomUUID().toString()

        internal fun createStopIntent(context: android.content.Context): Intent =
            Intent(context, CompanionForegroundService::class.java).apply {
                action = ACTION_STOP
                putExtra(EXTRA_INTERNAL_STOP_SECRET, processStopSecret)
            }

        internal fun isStopRequestAuthorized(
            providedSecret: String?,
            providedTokenHex: String?,
            expectedSecret: String,
            activeTokenBytes: ByteArray?,
        ): Boolean {
            if (!providedSecret.isNullOrEmpty() && MessageDigest.isEqual(
                    providedSecret.toByteArray(Charsets.UTF_8),
                    expectedSecret.toByteArray(Charsets.UTF_8),
                )
            ) {
                return true
            }

            if (!providedTokenHex.isNullOrBlank() && activeTokenBytes != null) {
                val candidate = try {
                    CompanionProtocol.parseHexToken(providedTokenHex)
                } catch (_: IllegalArgumentException) {
                    null
                }
                if (candidate != null) {
                    val ok = MessageDigest.isEqual(candidate, activeTokenBytes)
                    candidate.fill(0)
                    if (ok) {
                        return true
                    }
                }
            }

            return false
        }

        private val lastStatus = AtomicReference("Idle")
        private val bridgeActive = AtomicBoolean(false)
        private val statusListeners = CopyOnWriteArraySet<(String, Boolean) -> Unit>()
        private val logEntries = ArrayDeque<String>(MAX_LOG_ENTRIES)
        private val logListeners = CopyOnWriteArraySet<() -> Unit>()
        private val timeFormatter = ThreadLocal.withInitial {
            SimpleDateFormat("HH:mm:ss.SSS", Locale.US)
        }

        fun getLastStatus(): String = lastStatus.get()

        fun isBridgeActive(): Boolean = bridgeActive.get()

        fun getRecentLogs(): List<String> = synchronized(logEntries) { logEntries.toList() }

        internal fun filterLogs(entries: List<String>, warningsAndErrorsOnly: Boolean): List<String> =
            if (!warningsAndErrorsOnly) {
                entries
            } else {
                entries.filter { it.contains("[W]") || it.contains("[E]") }
            }

        internal fun recordAppLog(level: String, message: String) = appendLog(level, message)

        fun clearLogs() {
            synchronized(logEntries) {
                logEntries.clear()
            }
            for (listener in logListeners) {
                try {
                    listener()
                } catch (_: Throwable) {
                }
            }
        }

        fun addStatusListener(listener: (String, Boolean) -> Unit) {
            statusListeners.add(listener)
        }

        fun removeStatusListener(listener: (String, Boolean) -> Unit) {
            statusListeners.remove(listener)
        }

        fun addLogListener(listener: () -> Unit) {
            logListeners.add(listener)
        }

        fun removeLogListener(listener: () -> Unit) {
            logListeners.remove(listener)
        }

        private fun appendLog(level: String, message: String) {
            try {
                when (level) {
                    "E" -> Log.e(TAG, message)
                    "W" -> Log.w(TAG, message)
                    else -> Log.i(TAG, message)
                }
            } catch (_: Throwable) {
            }

            val ts = timeFormatter.get()?.format(Date()) ?: ""
            val line = "$ts [$level] $message"
            synchronized(logEntries) {
                while (logEntries.size >= MAX_LOG_ENTRIES) {
                    logEntries.removeFirst()
                }
                logEntries.addLast(line)
            }
            for (listener in logListeners) {
                try {
                    listener()
                } catch (_: Throwable) {
                }
            }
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
