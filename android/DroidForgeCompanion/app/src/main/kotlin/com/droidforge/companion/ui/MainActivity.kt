package com.droidforge.companion.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.Signature
import android.os.Build
import android.os.Bundle
import android.view.Gravity
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import com.droidforge.companion.protocol.CompanionProtocol
import com.droidforge.companion.service.CompanionForegroundService
import java.security.MessageDigest

/**
 * Permission management, signing-certificate fingerprint display (for host DF-REQ-08 pinning),
 * and companion session status UI built with AndroidX.
 */
class MainActivity : AppCompatActivity() {

    private lateinit var statusView: TextView

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions(),
    ) {
        refreshStatus()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        val pad = (20 * resources.displayMetrics.density).toInt()
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad, pad, pad)
        }

        val title = TextView(this).apply {
            text = "DroidForge Companion"
            textSize = 22f
        }
        root.addView(title)

        statusView = TextView(this).apply {
            setPadding(0, pad / 2, 0, pad)
        }
        root.addView(statusView)

        val grantButton = Button(this).apply {
            text = "Grant Contacts, Call Log, SMS & Media Permissions"
            setOnClickListener { requestMissingPermissions() }
        }
        root.addView(grantButton)

        val stopButton = Button(this).apply {
            text = "Stop Active Workstation Bridge"
            gravity = Gravity.CENTER
            setOnClickListener {
                val stop = Intent(this@MainActivity, CompanionForegroundService::class.java).apply {
                    action = CompanionForegroundService.ACTION_STOP
                }
                startService(stop)
                refreshStatus()
            }
        }
        root.addView(stopButton)

        val scroll = ScrollView(this).apply {
            addView(root)
        }
        setContentView(scroll)
        refreshStatus()
    }

    override fun onResume() {
        super.onResume()
        refreshStatus()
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

        val missing = candidates.filter {
            ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED
        }

        if (missing.isNotEmpty()) {
            permissionLauncher.launch(missing.toTypedArray())
        } else {
            refreshStatus()
        }
    }

    private fun refreshStatus() {
        statusView.text = buildString {
            append("Package: ").append(packageName).append('\n')
            append("Protocol: ").append(CompanionProtocol.PROTOCOL_VERSION).append('\n')
            append("Bridge Status: ").append(CompanionForegroundService.getLastStatus()).append('\n')
            append("Signer SHA-256 (for host DF-REQ-08 pinning):\n")
            append(readSigningFingerprint()).append("\n\n")
            append("Permissions:\n")
            append("• Contacts: ").append(grantLabel(Manifest.permission.READ_CONTACTS)).append('\n')
            append("• Call Logs: ").append(grantLabel(Manifest.permission.READ_CALL_LOG)).append('\n')
            append("• SMS: ").append(grantLabel(Manifest.permission.READ_SMS)).append('\n')
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                append("• Media: ").append(grantLabel(Manifest.permission.READ_MEDIA_IMAGES)).append('\n')
            } else {
                append("• Storage: ").append(grantLabel(Manifest.permission.READ_EXTERNAL_STORAGE)).append('\n')
            }
        }
    }

    private fun grantLabel(permission: String): String =
        if (ContextCompat.checkSelfPermission(this, permission) == PackageManager.PERMISSION_GRANTED) {
            "Granted"
        } else {
            "Not Granted"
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
