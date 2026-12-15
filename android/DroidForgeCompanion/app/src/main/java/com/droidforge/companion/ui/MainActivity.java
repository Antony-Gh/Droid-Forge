package com.droidforge.companion.ui;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.os.Build;
import android.os.Bundle;
import android.view.Gravity;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import com.droidforge.companion.protocol.CompanionProtocol;
import com.droidforge.companion.service.CompanionForegroundService;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;

/**
 * Permission management, signing-certificate fingerprint display (for host DF-REQ-08 pinning),
 * and companion session status UI.
 */
public final class MainActivity extends Activity {

    private static final int REQUEST_CODE_PERMISSIONS = 1001;
    private TextView statusView;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (20 * getResources().getDisplayMetrics().density);
        root.setPadding(pad, pad, pad, pad);

        TextView title = new TextView(this);
        title.setText("DroidForge Companion");
        title.setTextSize(22f);
        root.addView(title);

        statusView = new TextView(this);
        statusView.setPadding(0, pad / 2, 0, pad);
        root.addView(statusView);

        Button grantButton = new Button(this);
        grantButton.setText("Grant Contacts, Call Log, SMS & Media Permissions");
        grantButton.setOnClickListener(v -> requestMissingPermissions());
        root.addView(grantButton);

        Button stopButton = new Button(this);
        stopButton.setText("Stop Active Workstation Bridge");
        stopButton.setGravity(Gravity.CENTER);
        stopButton.setOnClickListener(v -> {
            Intent stop = new Intent(this, CompanionForegroundService.class);
            stop.setAction(CompanionForegroundService.ACTION_STOP);
            startService(stop);
            refreshStatus();
        });
        root.addView(stopButton);

        ScrollView scroll = new ScrollView(this);
        scroll.addView(root);
        setContentView(scroll);
        refreshStatus();
    }

    @Override
    protected void onResume() {
        super.onResume();
        refreshStatus();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        refreshStatus();
    }

    private void requestMissingPermissions() {
        List<String> needed = new ArrayList<>();
        addIfMissing(needed, Manifest.permission.READ_CONTACTS);
        addIfMissing(needed, Manifest.permission.READ_CALL_LOG);
        addIfMissing(needed, Manifest.permission.READ_SMS);

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            addIfMissing(needed, Manifest.permission.POST_NOTIFICATIONS);
            addIfMissing(needed, Manifest.permission.READ_MEDIA_IMAGES);
            addIfMissing(needed, Manifest.permission.READ_MEDIA_VIDEO);
            addIfMissing(needed, Manifest.permission.READ_MEDIA_AUDIO);
        } else {
            addIfMissing(needed, Manifest.permission.READ_EXTERNAL_STORAGE);
        }

        if (!needed.isEmpty()) {
            requestPermissions(needed.toArray(new String[0]), REQUEST_CODE_PERMISSIONS);
        } else {
            refreshStatus();
        }
    }

    private void addIfMissing(List<String> target, String permission) {
        if (checkSelfPermission(permission) != PackageManager.PERMISSION_GRANTED) {
            target.add(permission);
        }
    }

    private void refreshStatus() {
        StringBuilder sb = new StringBuilder();
        sb.append("Package: ").append(getPackageName()).append('\n');
        sb.append("Protocol: ").append(CompanionProtocol.PROTOCOL_VERSION).append('\n');
        sb.append("Bridge Status: ").append(CompanionForegroundService.getLastStatus()).append('\n');
        sb.append("Signer SHA-256 (for host DF-REQ-08 pinning):\n")
            .append(readSigningFingerprint()).append("\n\n");
        sb.append("Permissions:\n");
        sb.append("• Contacts: ").append(grantLabel(Manifest.permission.READ_CONTACTS)).append('\n');
        sb.append("• Call Logs: ").append(grantLabel(Manifest.permission.READ_CALL_LOG)).append('\n');
        sb.append("• SMS: ").append(grantLabel(Manifest.permission.READ_SMS)).append('\n');
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            sb.append("• Media: ").append(grantLabel(Manifest.permission.READ_MEDIA_IMAGES)).append('\n');
        } else {
            sb.append("• Storage: ").append(grantLabel(Manifest.permission.READ_EXTERNAL_STORAGE)).append('\n');
        }
        statusView.setText(sb.toString());
    }

    private String grantLabel(String permission) {
        return checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED ? "Granted" : "Not Granted";
    }

    private String readSigningFingerprint() {
        try {
            int flags = Build.VERSION.SDK_INT >= Build.VERSION_CODES.P
                ? PackageManager.GET_SIGNING_CERTIFICATES
                : PackageManager.GET_SIGNATURES;
            PackageInfo info = getPackageManager().getPackageInfo(getPackageName(), flags);
            Signature[] sigs = null;
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && info.signingInfo != null) {
                sigs = info.signingInfo.getApkContentsSigners();
            } else {
                sigs = info.signatures;
            }
            if (sigs == null || sigs.length == 0) {
                return "Unavailable";
            }
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(sigs[0].toByteArray());
            return CompanionProtocol.toLowerHex(digest).toUpperCase();
        } catch (Exception ex) {
            return "Unavailable (" + ex.getMessage() + ")";
        }
    }
}
