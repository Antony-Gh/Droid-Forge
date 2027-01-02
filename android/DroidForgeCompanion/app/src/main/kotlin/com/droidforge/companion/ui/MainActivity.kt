package com.droidforge.companion.ui

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.Signature
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.DocumentsContract
import android.provider.Settings
import android.text.method.ScrollingMovementMethod
import android.view.MotionEvent
import android.view.View
import android.widget.Button
import android.widget.TextView
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.content.pm.PackageInfoCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import com.droidforge.companion.R
import com.droidforge.companion.data.CompanionDataExporter
import com.droidforge.companion.protocol.CompanionProtocol
import com.droidforge.companion.service.CompanionForegroundService
import java.security.MessageDigest

/**
 * Permission readiness, signing-certificate fingerprint display & one-tap copy (for host DF-REQ-08 pinning),
 * and live companion USB bridge management UI built with AndroidX.
 */
class MainActivity : AppCompatActivity() {

    private lateinit var heroMetaText: TextView
    private lateinit var bridgeStatusBadge: TextView
    private lateinit var bridgeDetailText: TextView
    private lateinit var feedbackBanner: TextView

    private lateinit var permContactsBadge: TextView
    private lateinit var permCallLogBadge: TextView
    private lateinit var permSmsBadge: TextView
    private lateinit var permMediaBadge: TextView
    private lateinit var permNotificationsRow: View
    private lateinit var permNotificationsBadge: TextView
    private lateinit var batteryOptimizationRow: View
    private lateinit var batteryOptimizeButton: Button
    private lateinit var permBatteryBadge: TextView
    private lateinit var safStatusBadge: TextView
    private lateinit var safFoldersDetailText: TextView
    private lateinit var grantSafFolderButton: Button
    private lateinit var revokeSafFoldersButton: Button
    private lateinit var allPermissionsBanner: TextView

    private lateinit var grantPermissionsButton: Button
    private lateinit var openSettingsButton: Button
    private lateinit var packageProtocolText: TextView
    private lateinit var sha256FingerprintText: TextView
    private lateinit var copySha256Button: Button
    private lateinit var stopBridgeButton: Button
    private lateinit var logFilterAllButton: Button
    private lateinit var logFilterWarnErrButton: Button
    private lateinit var expandLogsButton: Button
    private lateinit var dfcpLogText: TextView
    private lateinit var copyLogsButton: Button
    private lateinit var clearLogsButton: Button

    private var warnAndErrorLogsOnly = false
    private var logsExpanded = false

    private val bridgeStatusListener: (String, Boolean) -> Unit = { _, _ ->
        runOnUiThread { refreshBridgeStatus() }
    }

    private val bridgeLogListener: () -> Unit = {
        runOnUiThread { refreshLogs() }
    }

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions(),
    ) { results ->
        refreshAll()
        val deniedCount = results.values.count { !it }
        if (deniedCount == 0 && results.isNotEmpty()) {
            showFeedback(getString(R.string.all_permissions_ready), isWarning = false)
        } else if (deniedCount > 0) {
            showFeedback(
                "Some permissions were declined ($deniedCount). You can retry or open App Settings.",
                isWarning = true,
            )
        }
    }

    private val safTreeLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocumentTree(),
    ) { treeUri ->
        if (treeUri != null) {
            try {
                contentResolver.takePersistableUriPermission(
                    treeUri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION,
                )
                val treeId = runCatching { DocumentsContract.getTreeDocumentId(treeUri) }.getOrNull() ?: treeUri.toString()
                CompanionForegroundService.recordAppLog("I", "Granted persistent SAF folder access: $treeId")
                showFeedback(getString(R.string.saf_granted_feedback), isWarning = false)
            } catch (ex: SecurityException) {
                CompanionForegroundService.recordAppLog("W", "Provider declined persistable SAF permission: ${ex.message}")
                showFeedback("Could not persist SAF folder access: ${ex.message}", isWarning = true)
            }
            refreshAll()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_main)

        bindViews()
        applyWindowInsets()
        populateStaticMetadata()

        grantPermissionsButton.setOnClickListener { requestMissingPermissions() }
        openSettingsButton.setOnClickListener { openAppSettings() }
        batteryOptimizeButton.setOnClickListener { openBatteryOptimizationSettings() }
        grantSafFolderButton.setOnClickListener { safTreeLauncher.launch(null) }
        revokeSafFoldersButton.setOnClickListener { revokeAllSafFolders() }
        copySha256Button.setOnClickListener { copySha256ToClipboard() }
        stopBridgeButton.setOnClickListener { stopActiveBridge() }
        logFilterAllButton.setOnClickListener {
            warnAndErrorLogsOnly = false
            refreshLogs()
        }
        logFilterWarnErrButton.setOnClickListener {
            warnAndErrorLogsOnly = true
            refreshLogs()
        }
        expandLogsButton.setOnClickListener {
            logsExpanded = !logsExpanded
            refreshLogs()
        }
        copyLogsButton.setOnClickListener { copyLogsToClipboard() }
        clearLogsButton.setOnClickListener {
            CompanionForegroundService.clearLogs()
            refreshLogs()
        }

        refreshAll()
    }

    override fun onStart() {
        super.onStart()
        CompanionForegroundService.addStatusListener(bridgeStatusListener)
        CompanionForegroundService.addLogListener(bridgeLogListener)
        refreshBridgeStatus()
        refreshLogs()
    }

    override fun onResume() {
        super.onResume()
        refreshAll()
    }

    override fun onStop() {
        CompanionForegroundService.removeStatusListener(bridgeStatusListener)
        CompanionForegroundService.removeLogListener(bridgeLogListener)
        super.onStop()
    }

    private fun bindViews() {
        heroMetaText = findViewById(R.id.heroMetaText)
        bridgeStatusBadge = findViewById(R.id.bridgeStatusBadge)
        bridgeDetailText = findViewById(R.id.bridgeDetailText)
        feedbackBanner = findViewById(R.id.feedbackBanner)

        permContactsBadge = findViewById(R.id.permContactsBadge)
        permCallLogBadge = findViewById(R.id.permCallLogBadge)
        permSmsBadge = findViewById(R.id.permSmsBadge)
        permMediaBadge = findViewById(R.id.permMediaBadge)
        permNotificationsRow = findViewById(R.id.permNotificationsRow)
        permNotificationsBadge = findViewById(R.id.permNotificationsBadge)
        batteryOptimizationRow = findViewById(R.id.batteryOptimizationRow)
        batteryOptimizeButton = findViewById(R.id.batteryOptimizeButton)
        permBatteryBadge = findViewById(R.id.permBatteryBadge)
        safStatusBadge = findViewById(R.id.safStatusBadge)
        safFoldersDetailText = findViewById(R.id.safFoldersDetailText)
        grantSafFolderButton = findViewById(R.id.grantSafFolderButton)
        revokeSafFoldersButton = findViewById(R.id.revokeSafFoldersButton)
        allPermissionsBanner = findViewById(R.id.allPermissionsBanner)

        grantPermissionsButton = findViewById(R.id.grantPermissionsButton)
        openSettingsButton = findViewById(R.id.openSettingsButton)
        packageProtocolText = findViewById(R.id.packageProtocolText)
        sha256FingerprintText = findViewById(R.id.sha256FingerprintText)
        copySha256Button = findViewById(R.id.copySha256Button)
        stopBridgeButton = findViewById(R.id.stopBridgeButton)
        logFilterAllButton = findViewById(R.id.logFilterAllButton)
        logFilterWarnErrButton = findViewById(R.id.logFilterWarnErrButton)
        expandLogsButton = findViewById(R.id.expandLogsButton)
        dfcpLogText = findViewById(R.id.dfcpLogText)
        dfcpLogText.movementMethod = ScrollingMovementMethod.getInstance()
        dfcpLogText.setOnTouchListener { view, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN, MotionEvent.ACTION_MOVE ->
                    view.parent?.requestDisallowInterceptTouchEvent(view.canScrollVertically(-1) || view.canScrollVertically(1))
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL ->
                    view.parent?.requestDisallowInterceptTouchEvent(false)
            }
            false
        }
        copyLogsButton = findViewById(R.id.copyLogsButton)
        clearLogsButton = findViewById(R.id.clearLogsButton)
    }

    private fun applyWindowInsets() {
        val container = findViewById<View>(R.id.contentContainer)
        val baseStart = container.paddingStart
        val baseTop = container.paddingTop
        val baseEnd = container.paddingEnd
        val baseBottom = container.paddingBottom

        ViewCompat.setOnApplyWindowInsetsListener(findViewById(R.id.rootScroll)) { _, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            container.setPaddingRelative(
                baseStart + bars.left,
                baseTop + bars.top,
                baseEnd + bars.right,
                baseBottom + bars.bottom,
            )
            insets
        }
    }

    private fun populateStaticMetadata() {
        val versionLabel = try {
            val info = packageManager.getPackageInfo(packageName, 0)
            "v${info.versionName ?: "8.5.0"} (${PackageInfoCompat.getLongVersionCode(info)}) • ${CompanionProtocol.PROTOCOL_VERSION}"
        } catch (_: Exception) {
            CompanionProtocol.PROTOCOL_VERSION
        }
        heroMetaText.text = "${getString(R.string.hero_subtitle)}\n$versionLabel"
        packageProtocolText.text =
            "${getString(R.string.label_package)}: $packageName   •   ${getString(R.string.label_protocol)}: ${CompanionProtocol.PROTOCOL_VERSION}"
        sha256FingerprintText.text = readSigningFingerprint()
    }

    private fun refreshAll() {
        refreshBridgeStatus()
        refreshPermissions()
        refreshLogs()
    }

    private fun refreshLogs() {
        updateLogFilterControls()
        val rawEntries = CompanionForegroundService.getRecentLogs()
        val filtered = CompanionForegroundService.filterLogs(rawEntries, warnAndErrorLogsOnly)
        dfcpLogText.maxLines = if (logsExpanded) Int.MAX_VALUE else 14

        if (filtered.isEmpty()) {
            dfcpLogText.text = if (rawEntries.isEmpty()) {
                getString(R.string.dfcp_logs_empty)
            } else {
                getString(R.string.dfcp_logs_filtered_empty)
            }
            copyLogsButton.isEnabled = rawEntries.isNotEmpty()
            copyLogsButton.alpha = if (rawEntries.isNotEmpty()) 1.0f else 0.50f
        } else {
            val slice = if (logsExpanded) filtered else filtered.takeLast(16)
            dfcpLogText.text = slice.joinToString("\n")
            copyLogsButton.isEnabled = true
            copyLogsButton.alpha = 1.0f
        }
    }

    private fun updateLogFilterControls() {
        styleTogglePill(logFilterAllButton, active = !warnAndErrorLogsOnly)
        styleTogglePill(logFilterWarnErrButton, active = warnAndErrorLogsOnly)
        expandLogsButton.text = getString(
            if (logsExpanded) R.string.action_collapse_logs else R.string.action_expand_logs,
        )
    }

    private fun styleTogglePill(button: Button, active: Boolean) {
        if (active) {
            button.setBackgroundResource(R.drawable.bg_button_primary)
            button.setTextColor(Color.WHITE)
        } else {
            button.setBackgroundResource(R.drawable.bg_button_secondary)
            button.setTextColor(ContextCompat.getColor(this, R.color.df_text_primary))
        }
    }

    private fun refreshBridgeStatus() {
        val statusText = CompanionForegroundService.getLastStatus()
        val isActive = CompanionForegroundService.isBridgeActive()

        bridgeDetailText.text = statusText
        if (isActive) {
            bridgeStatusBadge.text = if (statusText.contains("Authenticated", ignoreCase = true)) "Connected" else "Listening"
            bridgeStatusBadge.setBackgroundResource(R.drawable.bg_badge_success)
            bridgeStatusBadge.setTextColor(ContextCompat.getColor(this, R.color.df_success_fg))
        } else {
            bridgeStatusBadge.text = if (statusText == "Idle") getString(R.string.status_idle) else "Stopped"
            bridgeStatusBadge.setBackgroundResource(R.drawable.bg_badge_info)
            bridgeStatusBadge.setTextColor(ContextCompat.getColor(this, R.color.df_info_fg))
        }

        stopBridgeButton.isEnabled = isActive
        stopBridgeButton.alpha = if (isActive) 1.0f else 0.45f
    }

    private fun refreshPermissions() {
        val contactsOk = isGranted(Manifest.permission.READ_CONTACTS)
        val callLogOk = isGranted(Manifest.permission.READ_CALL_LOG)
        val smsOk = isGranted(Manifest.permission.READ_SMS)
        val mediaOk = hasMediaOrStoragePermission()
        val notifRequired = Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU
        val notifOk = !notifRequired || isGranted(Manifest.permission.POST_NOTIFICATIONS)

        applyPermissionBadge(permContactsBadge, contactsOk)
        applyPermissionBadge(permCallLogBadge, callLogOk)
        applyPermissionBadge(permSmsBadge, smsOk)
        applyPermissionBadge(permMediaBadge, mediaOk)

        if (notifRequired) {
            permNotificationsRow.visibility = View.VISIBLE
            applyPermissionBadge(permNotificationsBadge, notifOk)
        } else {
            permNotificationsRow.visibility = View.GONE
        }

        val batteryExempted = isIgnoringBatteryOptimizations()
        if (batteryExempted) {
            permBatteryBadge.text = getString(R.string.badge_exempted)
            permBatteryBadge.setBackgroundResource(R.drawable.bg_badge_success)
            permBatteryBadge.setTextColor(ContextCompat.getColor(this, R.color.df_success_fg))
            batteryOptimizeButton.visibility = View.GONE
        } else {
            permBatteryBadge.text = getString(R.string.badge_restricted)
            permBatteryBadge.setBackgroundResource(R.drawable.bg_badge_warning)
            permBatteryBadge.setTextColor(ContextCompat.getColor(this, R.color.df_warning_fg))
            batteryOptimizeButton.visibility = View.VISIBLE
        }

        refreshSafFolderSummary()

        val allGranted = contactsOk && callLogOk && smsOk && mediaOk && notifOk
        allPermissionsBanner.visibility = if (allGranted) View.VISIBLE else View.GONE
        grantPermissionsButton.isEnabled = !allGranted
        grantPermissionsButton.alpha = if (allGranted) 0.50f else 1.0f
    }

    private fun refreshSafFolderSummary() {
        val persisted = contentResolver.persistedUriPermissions.filter { it.isReadPermission }
        if (persisted.isEmpty()) {
            safStatusBadge.text = getString(R.string.saf_badge_none)
            safStatusBadge.setBackgroundResource(R.drawable.bg_badge_info)
            safStatusBadge.setTextColor(ContextCompat.getColor(this, R.color.df_info_fg))
            safFoldersDetailText.text = getString(R.string.saf_none_detail)
            revokeSafFoldersButton.visibility = View.GONE
        } else {
            safStatusBadge.text = getString(R.string.saf_badge_count_format, persisted.size)
            safStatusBadge.setBackgroundResource(R.drawable.bg_badge_success)
            safStatusBadge.setTextColor(ContextCompat.getColor(this, R.color.df_success_fg))
            safFoldersDetailText.text = persisted.joinToString("\n") { perm ->
                val treeId = runCatching { DocumentsContract.getTreeDocumentId(perm.uri) }.getOrNull() ?: perm.uri.toString()
                CompanionDataExporter.formatSafTreeLabel(treeId)
            }
            revokeSafFoldersButton.visibility = View.VISIBLE
        }
    }

    private fun isIgnoringBatteryOptimizations(): Boolean {
        val pm = getSystemService(PowerManager::class.java) ?: return false
        return pm.isIgnoringBatteryOptimizations(packageName)
    }

    private fun openBatteryOptimizationSettings() {
        val intent = Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)
        try {
            startActivity(intent)
        } catch (_: Exception) {
            openAppSettings()
        }
    }

    private fun revokeAllSafFolders() {
        val persisted = contentResolver.persistedUriPermissions.toList()
        var revokedCount = 0
        for (perm in persisted) {
            try {
                contentResolver.releasePersistableUriPermission(perm.uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                revokedCount++
            } catch (_: SecurityException) {
            }
        }
        CompanionForegroundService.recordAppLog("I", "Revoked $revokedCount persisted SAF backup folder permission(s)")
        showFeedback(getString(R.string.saf_revoked_feedback), isWarning = false)
        refreshAll()
    }

    private fun applyPermissionBadge(badge: TextView, granted: Boolean) {
        if (granted) {
            badge.text = getString(R.string.badge_granted)
            badge.setBackgroundResource(R.drawable.bg_badge_success)
            badge.setTextColor(ContextCompat.getColor(this, R.color.df_success_fg))
        } else {
            badge.text = getString(R.string.badge_missing)
            badge.setBackgroundResource(R.drawable.bg_badge_warning)
            badge.setTextColor(ContextCompat.getColor(this, R.color.df_warning_fg))
        }
    }

    private fun isGranted(permission: String): Boolean =
        ContextCompat.checkSelfPermission(this, permission) == PackageManager.PERMISSION_GRANTED

    private fun hasMediaOrStoragePermission(): Boolean =
        when {
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE ->
                (isGranted(Manifest.permission.READ_MEDIA_IMAGES) &&
                    isGranted(Manifest.permission.READ_MEDIA_VIDEO) &&
                    isGranted(Manifest.permission.READ_MEDIA_AUDIO)) ||
                    (isGranted(Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED) &&
                        isGranted(Manifest.permission.READ_MEDIA_AUDIO))
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU ->
                isGranted(Manifest.permission.READ_MEDIA_IMAGES) &&
                    isGranted(Manifest.permission.READ_MEDIA_VIDEO) &&
                    isGranted(Manifest.permission.READ_MEDIA_AUDIO)
            else ->
                isGranted(Manifest.permission.READ_EXTERNAL_STORAGE)
        }

    private fun requestMissingPermissions() {
        val candidates = buildList {
            add(Manifest.permission.READ_CONTACTS)
            add(Manifest.permission.READ_CALL_LOG)
            add(Manifest.permission.READ_SMS)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                add(Manifest.permission.POST_NOTIFICATIONS)
                add(Manifest.permission.READ_MEDIA_IMAGES)
                add(Manifest.permission.READ_MEDIA_VIDEO)
                add(Manifest.permission.READ_MEDIA_AUDIO)
            } else {
                add(Manifest.permission.READ_EXTERNAL_STORAGE)
            }
        }

        val missing = candidates.filterNot(::isGranted)
        if (missing.isNotEmpty()) {
            permissionLauncher.launch(missing.toTypedArray())
        } else {
            refreshAll()
            showFeedback(getString(R.string.all_permissions_ready), isWarning = false)
        }
    }

    private fun openAppSettings() {
        val intent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
            data = Uri.fromParts("package", packageName, null)
        }
        startActivity(intent)
    }

    private fun copySha256ToClipboard() {
        val fingerprint = sha256FingerprintText.text?.toString().orEmpty()
        if (fingerprint.isBlank() || fingerprint.startsWith("Unavailable")) {
            showFeedback("Signing fingerprint is unavailable on this build.", isWarning = true)
            return
        }

        val clipboard = getSystemService(ClipboardManager::class.java) ?: return
        clipboard.setPrimaryClip(ClipData.newPlainText("DroidForge Signer SHA-256", fingerprint))
        showFeedback(getString(R.string.copied_sha256_feedback), isWarning = false)
    }

    private fun copyLogsToClipboard() {
        val entries = CompanionForegroundService.getRecentLogs()
        if (entries.isEmpty()) {
            return
        }

        val clipboard = getSystemService(ClipboardManager::class.java) ?: return
        clipboard.setPrimaryClip(ClipData.newPlainText("DroidForge DFCP Logs", entries.joinToString("\n")))
        showFeedback(getString(R.string.copied_logs_feedback), isWarning = false)
    }

    private fun stopActiveBridge() {
        startService(CompanionForegroundService.createStopIntent(this))
        refreshBridgeStatus()
        showFeedback(getString(R.string.bridge_stop_requested), isWarning = false)
    }

    private fun showFeedback(message: String, isWarning: Boolean) {
        feedbackBanner.text = message
        feedbackBanner.setBackgroundResource(if (isWarning) R.drawable.bg_badge_warning else R.drawable.bg_badge_success)
        feedbackBanner.setTextColor(
            ContextCompat.getColor(this, if (isWarning) R.color.df_warning_fg else R.color.df_success_fg),
        )
        feedbackBanner.visibility = View.VISIBLE
    }

    @Suppress("DEPRECATION")
    private fun readSigningFingerprint(): String = try {
        val flags = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            PackageManager.GET_SIGNING_CERTIFICATES
        } else {
            PackageManager.GET_SIGNATURES
        }
        val info = packageManager.getPackageInfo(packageName, flags)
        val sigs: Array<Signature>? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            info.signingInfo?.apkContentsSigners
        } else {
            info.signatures
        }
        val primarySig = sigs?.firstOrNull() ?: return "Unavailable"
        val digest = MessageDigest.getInstance("SHA-256").digest(primarySig.toByteArray())
        CompanionProtocol.toLowerHex(digest).uppercase()
    } catch (ex: Exception) {
        "Unavailable (${ex.message})"
    }
}
