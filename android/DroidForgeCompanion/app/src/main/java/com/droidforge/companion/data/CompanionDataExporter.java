package com.droidforge.companion.data;

import android.Manifest;
import android.content.ContentResolver;
import android.content.Context;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.os.Build;
import android.os.Environment;
import android.os.StatFs;
import android.provider.CallLog;
import android.provider.ContactsContract;
import android.provider.Telephony;
import com.droidforge.companion.protocol.CompanionProtocol;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.LinkedHashSet;
import java.util.Set;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Permission-aware clean-room Android data exporter for Contacts, Call Logs, SMS,
 * storage backup roots, and SHA-256 verified file streaming.
 */
public final class CompanionDataExporter {

    private final Context context;

    public CompanionDataExporter(Context context) {
        this.context = context.getApplicationContext();
    }

    public boolean hasPermission(String permission) {
        return context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED;
    }

    public boolean hasStoragePermission() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            return hasPermission(Manifest.permission.READ_MEDIA_IMAGES)
                || hasPermission(Manifest.permission.READ_MEDIA_VIDEO)
                || hasPermission(Manifest.permission.READ_MEDIA_AUDIO);
        }
        return hasPermission(Manifest.permission.READ_EXTERNAL_STORAGE);
    }

    public JSONObject buildCapabilities() throws JSONException {
        String versionName = "2.0.0-alpha.1";
        long versionCode = 1L;
        try {
            PackageInfo pkg = context.getPackageManager().getPackageInfo(context.getPackageName(), 0);
            if (pkg.versionName != null) {
                versionName = pkg.versionName;
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                versionCode = pkg.getLongVersionCode();
            } else {
                versionCode = pkg.versionCode;
            }
        } catch (PackageManager.NameNotFoundException ignored) {
        }

        JSONObject obj = new JSONObject();
        obj.put("sdkInt", Build.VERSION.SDK_INT);
        obj.put("versionName", versionName);
        obj.put("versionCode", versionCode);
        obj.put("contactsGranted", hasPermission(Manifest.permission.READ_CONTACTS));
        obj.put("callLogGranted", hasPermission(Manifest.permission.READ_CALL_LOG));
        obj.put("smsGranted", hasPermission(Manifest.permission.READ_SMS));
        obj.put("storageGranted", hasStoragePermission());
        obj.put("supportedVideoCodecs", detectSupportedEncoders(true));
        obj.put("supportedAudioCodecs", detectSupportedEncoders(false));
        return obj;
    }

    public JSONObject exportContacts() throws JSONException {
        ensurePermission(Manifest.permission.READ_CONTACTS, "READ_CONTACTS permission not granted on device.");
        JSONArray items = new JSONArray();
        ContentResolver resolver = context.getContentResolver();
        String[] projection = {
            ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME,
            ContactsContract.CommonDataKinds.Phone.NUMBER,
            ContactsContract.RawContacts.ACCOUNT_NAME
        };

        try (Cursor cursor = resolver.query(
            ContactsContract.CommonDataKinds.Phone.CONTENT_URI,
            projection,
            null,
            null,
            ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME + " ASC"
        )) {
            if (cursor != null) {
                int idxName = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME);
                int idxNum = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.NUMBER);
                int idxAcc = cursor.getColumnIndex(ContactsContract.RawContacts.ACCOUNT_NAME);
                while (cursor.moveToNext()) {
                    JSONObject row = new JSONObject();
                    row.put("displayName", idxName >= 0 ? nonNullOrEmpty(cursor.getString(idxName)) : "");
                    row.put("phoneNumber", idxNum >= 0 ? nonNullOrNull(cursor.getString(idxNum)) : JSONObject.NULL);
                    row.put("accountName", idxAcc >= 0 ? nonNullOrNull(cursor.getString(idxAcc)) : JSONObject.NULL);
                    items.put(row);
                }
            }
        }

        JSONObject result = new JSONObject();
        result.put("items", items);
        return result;
    }

    public JSONObject exportCallLogs() throws JSONException {
        ensurePermission(Manifest.permission.READ_CALL_LOG, "READ_CALL_LOG permission not granted on device.");
        JSONArray items = new JSONArray();
        ContentResolver resolver = context.getContentResolver();
        String[] projection = {
            CallLog.Calls.NUMBER,
            CallLog.Calls.CACHED_NAME,
            CallLog.Calls.DATE,
            CallLog.Calls.DURATION,
            CallLog.Calls.TYPE
        };

        try (Cursor cursor = resolver.query(
            CallLog.Calls.CONTENT_URI,
            projection,
            null,
            null,
            CallLog.Calls.DATE + " DESC"
        )) {
            if (cursor != null) {
                int idxNum = cursor.getColumnIndex(CallLog.Calls.NUMBER);
                int idxName = cursor.getColumnIndex(CallLog.Calls.CACHED_NAME);
                int idxDate = cursor.getColumnIndex(CallLog.Calls.DATE);
                int idxDur = cursor.getColumnIndex(CallLog.Calls.DURATION);
                int idxType = cursor.getColumnIndex(CallLog.Calls.TYPE);
                while (cursor.moveToNext()) {
                    JSONObject row = new JSONObject();
                    row.put("number", idxNum >= 0 ? nonNullOrEmpty(cursor.getString(idxNum)) : "");
                    row.put("cachedName", idxName >= 0 ? nonNullOrNull(cursor.getString(idxName)) : JSONObject.NULL);
                    row.put("dateUnixMs", idxDate >= 0 && !cursor.isNull(idxDate) ? cursor.getLong(idxDate) : JSONObject.NULL);
                    row.put("durationSeconds", idxDur >= 0 && !cursor.isNull(idxDur) ? cursor.getLong(idxDur) : JSONObject.NULL);
                    row.put("callType", idxType >= 0 ? mapCallType(cursor.getInt(idxType)) : "Unknown");
                    items.put(row);
                }
            }
        }

        JSONObject result = new JSONObject();
        result.put("items", items);
        return result;
    }

    public JSONObject exportSms() throws JSONException {
        ensurePermission(Manifest.permission.READ_SMS, "READ_SMS permission not granted on device.");
        JSONArray items = new JSONArray();
        ContentResolver resolver = context.getContentResolver();
        String[] projection = {
            Telephony.Sms.ADDRESS,
            Telephony.Sms.BODY,
            Telephony.Sms.DATE,
            Telephony.Sms.TYPE
        };

        try (Cursor cursor = resolver.query(
            Telephony.Sms.CONTENT_URI,
            projection,
            null,
            null,
            Telephony.Sms.DATE + " DESC"
        )) {
            if (cursor != null) {
                int idxAddr = cursor.getColumnIndex(Telephony.Sms.ADDRESS);
                int idxBody = cursor.getColumnIndex(Telephony.Sms.BODY);
                int idxDate = cursor.getColumnIndex(Telephony.Sms.DATE);
                int idxType = cursor.getColumnIndex(Telephony.Sms.TYPE);
                while (cursor.moveToNext()) {
                    JSONObject row = new JSONObject();
                    row.put("address", idxAddr >= 0 ? nonNullOrEmpty(cursor.getString(idxAddr)) : "");
                    row.put("body", idxBody >= 0 ? nonNullOrEmpty(cursor.getString(idxBody)) : "");
                    row.put("dateUnixMs", idxDate >= 0 && !cursor.isNull(idxDate) ? cursor.getLong(idxDate) : JSONObject.NULL);
                    row.put("messageType", idxType >= 0 ? mapSmsType(cursor.getInt(idxType)) : "Unknown");
                    items.put(row);
                }
            }
        }

        JSONObject result = new JSONObject();
        result.put("items", items);
        return result;
    }

    public JSONObject getBackupRoots() throws JSONException {
        JSONArray items = new JSONArray();
        File primary = Environment.getExternalStorageDirectory();
        if (primary != null && primary.exists()) {
            StatFs stats = new StatFs(primary.getAbsolutePath());
            JSONObject root = new JSONObject();
            root.put("id", "primary");
            root.put("label", "Shared Internal Storage");
            root.put("rootPath", primary.getAbsolutePath());
            root.put("freeBytes", stats.getAvailableBytes());
            root.put("totalBytes", stats.getTotalBytes());
            root.put("requiresSafConsent", !hasStoragePermission());
            items.put(root);
        }
        JSONObject result = new JSONObject();
        result.put("items", items);
        return result;
    }

    public JSONObject streamBackupFile(String requestedPath, OutputStream out) throws IOException, JSONException {
        if (requestedPath == null || requestedPath.trim().isEmpty()) {
            throw new IllegalArgumentException("Backup file path cannot be empty.");
        }

        File storageRoot = Environment.getExternalStorageDirectory();
        if (storageRoot == null) {
            throw new IOException("Shared storage is unavailable.");
        }

        String canonicalRoot = storageRoot.getCanonicalPath();
        File target = new File(requestedPath);
        String canonicalTarget = target.getCanonicalPath();

        // Restrict companion backup reads strictly to shared external storage (never /data/ or private paths).
        if (!canonicalTarget.equals(canonicalRoot)
            && !canonicalTarget.startsWith(canonicalRoot + File.separator)) {
            throw new SecurityException("Requested path escapes shared storage root.");
        }

        if (!target.exists() || !target.isFile() || !target.canRead()) {
            throw new IOException("Requested file is unreadable or missing: " + requestedPath);
        }

        MessageDigest sha;
        try {
            sha = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException ex) {
            throw new IllegalStateException("SHA-256 unavailable.", ex);
        }

        byte[] buffer = new byte[CompanionProtocol.BACKUP_STREAM_CHUNK_SIZE];
        long totalBytes = 0L;
        try (FileInputStream fis = new FileInputStream(target)) {
            int n;
            while ((n = fis.read(buffer)) >= 0) {
                if (n == 0) {
                    continue;
                }
                byte[] chunk = new byte[n];
                System.arraycopy(buffer, 0, chunk, 0, n);
                CompanionProtocol.writeFrame(out, CompanionProtocol.FRAME_BINARY_CHUNK, chunk);
                sha.update(chunk);
                totalBytes += n;
            }
        }

        JSONObject result = new JSONObject();
        result.put("byteCount", totalBytes);
        result.put("sha256", CompanionProtocol.toLowerHex(sha.digest()));
        return result;
    }

    private void ensurePermission(String permission, String message) {
        if (!hasPermission(permission)) {
            throw new SecurityException(message);
        }
    }

    private static JSONArray detectSupportedEncoders(boolean video) {
        Set<String> codecs = new LinkedHashSet<>();
        MediaCodecList list = new MediaCodecList(MediaCodecList.REGULAR_CODECS);
        for (MediaCodecInfo info : list.getCodecInfos()) {
            if (!info.isEncoder()) {
                continue;
            }
            for (String mime : info.getSupportedTypes()) {
                if (video) {
                    if ("video/avc".equalsIgnoreCase(mime)) codecs.add("h264");
                    else if ("video/hevc".equalsIgnoreCase(mime)) codecs.add("h265");
                    else if ("video/av01".equalsIgnoreCase(mime)) codecs.add("av1");
                } else {
                    if ("audio/opus".equalsIgnoreCase(mime)) codecs.add("opus");
                    else if ("audio/mp4a-latm".equalsIgnoreCase(mime)) codecs.add("aac");
                    else if ("audio/flac".equalsIgnoreCase(mime)) codecs.add("flac");
                }
            }
        }
        return new JSONArray(codecs);
    }

    private static String mapCallType(int type) {
        switch (type) {
            case CallLog.Calls.INCOMING_TYPE:
                return "Incoming";
            case CallLog.Calls.OUTGOING_TYPE:
                return "Outgoing";
            case CallLog.Calls.MISSED_TYPE:
                return "Missed";
            case CallLog.Calls.REJECTED_TYPE:
                return "Rejected";
            default:
                return "Other";
        }
    }

    private static String mapSmsType(int type) {
        switch (type) {
            case Telephony.Sms.MESSAGE_TYPE_INBOX:
                return "Inbox";
            case Telephony.Sms.MESSAGE_TYPE_SENT:
                return "Sent";
            case Telephony.Sms.MESSAGE_TYPE_DRAFT:
                return "Draft";
            default:
                return "Other";
        }
    }

    private static String nonNullOrEmpty(String s) {
        return s == null ? "" : s;
    }

    private static Object nonNullOrNull(String s) {
        return s == null ? JSONObject.NULL : s;
    }
}
