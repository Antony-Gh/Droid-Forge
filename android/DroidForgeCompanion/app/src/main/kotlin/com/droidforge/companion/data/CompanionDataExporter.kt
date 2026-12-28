package com.droidforge.companion.data

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.media.MediaCodecList
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.StatFs
import android.provider.CallLog
import android.provider.ContactsContract
import android.provider.DocumentsContract
import android.provider.Telephony
import androidx.core.content.ContextCompat
import androidx.core.content.pm.PackageInfoCompat
import com.droidforge.companion.protocol.CompanionProtocol
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.File
import java.io.FileInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest
import java.security.NoSuchAlgorithmException

/**
 * Permission-aware clean-room Android data exporter for Contacts, Call Logs, SMS,
 * storage backup roots, and SHA-256 verified file streaming.
 */
class CompanionDataExporter(context: Context) {

    private val appContext: Context = context.applicationContext

    fun hasPermission(permission: String): Boolean =
        ContextCompat.checkSelfPermission(appContext, permission) == PackageManager.PERMISSION_GRANTED

    fun hasStoragePermission(): Boolean =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            hasPermission(Manifest.permission.READ_MEDIA_IMAGES) ||
                hasPermission(Manifest.permission.READ_MEDIA_VIDEO) ||
                hasPermission(Manifest.permission.READ_MEDIA_AUDIO)
        } else {
            hasPermission(Manifest.permission.READ_EXTERNAL_STORAGE)
        }

    fun hasPersistedSafTree(): Boolean =
        appContext.contentResolver.persistedUriPermissions.any { it.isReadPermission }

    @Throws(JSONException::class)
    fun buildCapabilities(): JSONObject {
        var versionName = "7.0.0"
        var versionCode = 70000L
        try {
            val pkg = appContext.packageManager.getPackageInfo(appContext.packageName, 0)
            pkg.versionName?.let { versionName = it }
            versionCode = PackageInfoCompat.getLongVersionCode(pkg)
        } catch (_: PackageManager.NameNotFoundException) {
        }

        return JSONObject().apply {
            put("sdkInt", Build.VERSION.SDK_INT)
            put("versionName", versionName)
            put("versionCode", versionCode)
            put("contactsGranted", hasPermission(Manifest.permission.READ_CONTACTS))
            put("callLogGranted", hasPermission(Manifest.permission.READ_CALL_LOG))
            put("smsGranted", hasPermission(Manifest.permission.READ_SMS))
            put("storageGranted", hasStoragePermission())
            put("safTreeCount", appContext.contentResolver.persistedUriPermissions.count { it.isReadPermission })
            put("supportedVideoCodecs", detectSupportedEncoders(video = true))
            put("supportedAudioCodecs", detectSupportedEncoders(video = false))
        }
    }

    @Throws(JSONException::class)
    fun exportContacts(): JSONObject {
        ensurePermission(Manifest.permission.READ_CONTACTS, "READ_CONTACTS permission not granted on device.")
        val items = JSONArray()
        val projection = arrayOf(
            ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME,
            ContactsContract.CommonDataKinds.Phone.NUMBER,
            ContactsContract.RawContacts.ACCOUNT_NAME,
        )

        appContext.contentResolver.query(
            ContactsContract.CommonDataKinds.Phone.CONTENT_URI,
            projection,
            null,
            null,
            "${ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME} ASC",
        )?.use { cursor ->
            val idxName = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME)
            val idxNum = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.NUMBER)
            val idxAcc = cursor.getColumnIndex(ContactsContract.RawContacts.ACCOUNT_NAME)
            while (cursor.moveToNext()) {
                val row = JSONObject().apply {
                    put("displayName", if (idxName >= 0) cursor.getString(idxName).orEmpty() else "")
                    put("phoneNumber", if (idxNum >= 0) cursor.getString(idxNum) ?: JSONObject.NULL else JSONObject.NULL)
                    put("accountName", if (idxAcc >= 0) cursor.getString(idxAcc) ?: JSONObject.NULL else JSONObject.NULL)
                }
                items.put(row)
            }
        }

        return JSONObject().put("items", items)
    }

    @Throws(JSONException::class)
    fun exportCallLogs(): JSONObject {
        ensurePermission(Manifest.permission.READ_CALL_LOG, "READ_CALL_LOG permission not granted on device.")
        val items = JSONArray()
        val projection = arrayOf(
            CallLog.Calls.NUMBER,
            CallLog.Calls.CACHED_NAME,
            CallLog.Calls.DATE,
            CallLog.Calls.DURATION,
            CallLog.Calls.TYPE,
        )

        appContext.contentResolver.query(
            CallLog.Calls.CONTENT_URI,
            projection,
            null,
            null,
            "${CallLog.Calls.DATE} DESC",
        )?.use { cursor ->
            val idxNum = cursor.getColumnIndex(CallLog.Calls.NUMBER)
            val idxName = cursor.getColumnIndex(CallLog.Calls.CACHED_NAME)
            val idxDate = cursor.getColumnIndex(CallLog.Calls.DATE)
            val idxDur = cursor.getColumnIndex(CallLog.Calls.DURATION)
            val idxType = cursor.getColumnIndex(CallLog.Calls.TYPE)
            while (cursor.moveToNext()) {
                val row = JSONObject().apply {
                    put("number", if (idxNum >= 0) cursor.getString(idxNum).orEmpty() else "")
                    put("cachedName", if (idxName >= 0) cursor.getString(idxName) ?: JSONObject.NULL else JSONObject.NULL)
                    put("dateUnixMs", if (idxDate >= 0 && !cursor.isNull(idxDate)) cursor.getLong(idxDate) else JSONObject.NULL)
                    put("durationSeconds", if (idxDur >= 0 && !cursor.isNull(idxDur)) cursor.getLong(idxDur) else JSONObject.NULL)
                    put("callType", if (idxType >= 0) mapCallType(cursor.getInt(idxType)) else "Unknown")
                }
                items.put(row)
            }
        }

        return JSONObject().put("items", items)
    }

    @Throws(JSONException::class)
    fun exportSms(): JSONObject {
        ensurePermission(Manifest.permission.READ_SMS, "READ_SMS permission not granted on device.")
        val items = JSONArray()
        val projection = arrayOf(
            Telephony.Sms.ADDRESS,
            Telephony.Sms.BODY,
            Telephony.Sms.DATE,
            Telephony.Sms.TYPE,
        )

        appContext.contentResolver.query(
            Telephony.Sms.CONTENT_URI,
            projection,
            null,
            null,
            "${Telephony.Sms.DATE} DESC",
        )?.use { cursor ->
            val idxAddr = cursor.getColumnIndex(Telephony.Sms.ADDRESS)
            val idxBody = cursor.getColumnIndex(Telephony.Sms.BODY)
            val idxDate = cursor.getColumnIndex(Telephony.Sms.DATE)
            val idxType = cursor.getColumnIndex(Telephony.Sms.TYPE)
            while (cursor.moveToNext()) {
                val row = JSONObject().apply {
                    put("address", if (idxAddr >= 0) cursor.getString(idxAddr).orEmpty() else "")
                    put("body", if (idxBody >= 0) cursor.getString(idxBody).orEmpty() else "")
                    put("dateUnixMs", if (idxDate >= 0 && !cursor.isNull(idxDate)) cursor.getLong(idxDate) else JSONObject.NULL)
                    put("messageType", if (idxType >= 0) mapSmsType(cursor.getInt(idxType)) else "Unknown")
                }
                items.put(row)
            }
        }

        return JSONObject().put("items", items)
    }

    @Throws(JSONException::class)
    fun getBackupRoots(): JSONObject {
        val items = JSONArray()
        val safGranted = hasPersistedSafTree()
        val primary = Environment.getExternalStorageDirectory()
        if (primary != null && primary.exists()) {
            val stats = StatFs(primary.absolutePath)
            val root = JSONObject().apply {
                put("id", "primary")
                put("label", "Shared Internal Storage")
                put("rootPath", primary.absolutePath)
                put("freeBytes", stats.availableBytes)
                put("totalBytes", stats.totalBytes)
                put("requiresSafConsent", !(hasStoragePermission() || safGranted))
                put("isSafTree", false)
            }
            items.put(root)
        }

        for (perm in appContext.contentResolver.persistedUriPermissions) {
            if (!perm.isReadPermission) continue
            val uriStr = perm.uri.toString()
            val treeId = runCatching { DocumentsContract.getTreeDocumentId(perm.uri) }.getOrNull()
            val label = formatSafTreeLabel(treeId ?: uriStr)
            val safRoot = JSONObject().apply {
                put("id", "saf:${Integer.toHexString(uriStr.hashCode())}")
                put("label", label)
                put("rootPath", uriStr)
                put("freeBytes", 0L)
                put("totalBytes", 0L)
                put("requiresSafConsent", false)
                put("isSafTree", true)
            }
            items.put(safRoot)
        }
        return JSONObject().put("items", items)
    }

    @Throws(IOException::class, JSONException::class)
    fun streamBackupFile(requestedPath: String?, out: OutputStream): JSONObject {
        if (requestedPath.isNullOrBlank()) {
            throw IllegalArgumentException("Backup file path cannot be empty.")
        }

        if (isContentUri(requestedPath)) {
            return streamSafDocument(requestedPath, out)
        }

        val storageRoot = Environment.getExternalStorageDirectory()
            ?: throw IOException("Shared storage is unavailable.")

        val canonicalRoot = storageRoot.canonicalPath
        val target = File(requestedPath)
        val canonicalTarget = target.canonicalPath

        // Restrict companion backup reads strictly to shared external storage (never /data/ or private paths).
        if (canonicalTarget != canonicalRoot && !canonicalTarget.startsWith(canonicalRoot + File.separator)) {
            throw SecurityException("Requested path escapes shared storage root.")
        }

        if (!target.exists() || !target.isFile || !target.canRead()) {
            throw IOException("Requested file is unreadable or missing: $requestedPath")
        }

        return FileInputStream(target).use { fis -> streamInputStream(fis, out) }
    }

    @Throws(IOException::class, JSONException::class)
    private fun streamSafDocument(uriString: String, out: OutputStream): JSONObject {
        val uri = Uri.parse(uriString)
        val grantedTrees = appContext.contentResolver.persistedUriPermissions
            .filter { it.isReadPermission }
            .map { it.uri }

        val uriAuthority = uri.authority
        val uriTreeId = runCatching { DocumentsContract.getTreeDocumentId(uri) }.getOrNull()
        val isPermitted = grantedTrees.any { treeUri ->
            treeUri == uri || (
                uriAuthority != null &&
                    uriAuthority == treeUri.authority &&
                    uriTreeId != null &&
                    uriTreeId == runCatching { DocumentsContract.getTreeDocumentId(treeUri) }.getOrNull()
                )
        }
        if (!isPermitted) {
            throw SecurityException("Requested document URI is outside persisted SAF folder grants.")
        }

        if (!DocumentsContract.isDocumentUri(appContext, uri)) {
            throw IllegalArgumentException("Requested SAF URI does not identify a document: $uriString")
        }

        val input = appContext.contentResolver.openInputStream(uri)
            ?: throw IOException("Unable to open SAF document stream: $uriString")

        return input.use { stream -> streamInputStream(stream, out) }
    }

    @Throws(IOException::class, JSONException::class)
    private fun streamInputStream(input: InputStream, out: OutputStream): JSONObject {
        val sha = try {
            MessageDigest.getInstance("SHA-256")
        } catch (ex: NoSuchAlgorithmException) {
            throw IllegalStateException("SHA-256 unavailable.", ex)
        }

        val buffer = ByteArray(CompanionProtocol.BACKUP_STREAM_CHUNK_SIZE)
        var totalBytes = 0L
        while (true) {
            val n = input.read(buffer)
            if (n < 0) break
            if (n == 0) continue
            val chunk = buffer.copyOf(n)
            CompanionProtocol.writeFrame(out, CompanionProtocol.FRAME_BINARY_CHUNK, chunk)
            sha.update(chunk)
            totalBytes += n
        }

        return JSONObject().apply {
            put("byteCount", totalBytes)
            put("sha256", CompanionProtocol.toLowerHex(sha.digest()))
        }
    }

    private fun ensurePermission(permission: String, message: String) {
        if (!hasPermission(permission)) {
            throw SecurityException(message)
        }
    }

    companion object {
        internal fun isContentUri(path: String): Boolean =
            path.trimStart().startsWith("content://", ignoreCase = true)

        internal fun formatSafTreeLabel(rawTreeId: String): String {
            val cleaned = rawTreeId.trim()
            if (cleaned.isEmpty()) return "SAF Backup Folder"
            val afterColon = cleaned.substringAfterLast(':', cleaned).trim('/')
            return if (afterColon.isEmpty()) "SAF Backup Folder (Root)" else "SAF Folder ($afterColon)"
        }

        internal fun mapEncoderMimeToCodec(mime: String, video: Boolean): String? =
            if (video) {
                when {
                    mime.equals("video/avc", ignoreCase = true) -> "h264"
                    mime.equals("video/hevc", ignoreCase = true) -> "h265"
                    mime.equals("video/av01", ignoreCase = true) -> "av1"
                    else -> null
                }
            } else {
                // MirrorServerMain currently streams ADTS-framed AAC audio; do not advertise unsupported encoders.
                when {
                    mime.equals("audio/mp4a-latm", ignoreCase = true) -> CompanionProtocol.AUDIO_CODEC_AAC
                    else -> null
                }
            }

        private fun detectSupportedEncoders(video: Boolean): JSONArray {
            val codecs = LinkedHashSet<String>()
            val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
            for (info in list.codecInfos) {
                if (!info.isEncoder) continue
                for (mime in info.supportedTypes) {
                    mapEncoderMimeToCodec(mime, video)?.let(codecs::add)
                }
            }
            return JSONArray(codecs)
        }

        private fun mapCallType(type: Int): String = when (type) {
            CallLog.Calls.INCOMING_TYPE -> "Incoming"
            CallLog.Calls.OUTGOING_TYPE -> "Outgoing"
            CallLog.Calls.MISSED_TYPE -> "Missed"
            CallLog.Calls.REJECTED_TYPE -> "Rejected"
            else -> "Other"
        }

        private fun mapSmsType(type: Int): String = when (type) {
            Telephony.Sms.MESSAGE_TYPE_INBOX -> "Inbox"
            Telephony.Sms.MESSAGE_TYPE_SENT -> "Sent"
            Telephony.Sms.MESSAGE_TYPE_DRAFT -> "Draft"
            else -> "Other"
        }
    }
}
