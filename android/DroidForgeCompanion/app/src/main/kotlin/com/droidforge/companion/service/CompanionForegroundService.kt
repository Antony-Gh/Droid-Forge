package com.droidforge.companion.service

import android.app.NotificationChannel
import android.app.NotificationManager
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
import com.droidforge.companion.data.CompanionDataExporter
import com.droidforge.companion.protocol.CompanionProtocol
import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.SecureRandom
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
        if (intent?.action == ACTION_STOP) {
            lastStatus.set("Stopped")
            stopSelf()
            return START_NOT_STICKY
        }

        val rawToken = intent?.getStringExtra(EXTRA_TOKEN)
        val parsedToken = try {
            CompanionProtocol.parseHexToken(rawToken)
        } catch (_: IllegalArgumentException) {
            lastStatus.set("Rejected invalid session token")
            stopSelf()
            return START_NOT_STICKY
        }

        activeTokenBytes = parsedToken
        startForegroundCompat()

        if (running.compareAndSet(false, true)) {
            executor?.execute(::runAcceptLoop)
        }

        lastStatus.set("Listening on localabstract:${CompanionProtocol.COMPANION_SOCKET_NAME}")
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        running.set(false)
        val sock = serverSocket
        serverSocket = null
        if (sock != null) {
            try {
                sock.close()
            } catch (_: IOException) {
            }
        }
        executor?.shutdownNow()
        lastStatus.set("Idle")
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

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
                lastStatus.set("Socket closed: ${ex.message}")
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
                socket.inputStream.use { input ->
                    socket.outputStream.use { out ->
                        if (!performHandshake(input, out, token)) {
                            return
                        }

                        lastStatus.set("Authenticated session active")
                        while (running.get()) {
                            val frame = CompanionProtocol.readFrame(input) ?: break
                            if (frame.type == CompanionProtocol.FRAME_CLOSE) break
                            if (frame.type != CompanionProtocol.FRAME_RPC_REQUEST) {
                                sendErrorResponse(out, "", "Unexpected DFCP frame type.")
                                continue
                            }
                            dispatchRpcRequest(frame.payload, out)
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
        val notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("DroidForge Companion")
            .setContentText("Authenticated USB workstation bridge active")
            .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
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

        private val lastStatus = AtomicReference("Idle")

        fun getLastStatus(): String = lastStatus.get()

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
