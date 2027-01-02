using System.Globalization;
using System.Resources;
using DroidForge.Modules;

namespace DroidForge.Desktop.Localization;

/// <summary>
/// Cross-platform strongly-typed wrapper over <c>Resources/Strings.resx</c> and satellite
/// <c>Strings.&lt;culture&gt;.resx</c> assemblies for UI localization.
/// </summary>
public static class Strings
{
    private static CultureInfo? _culture;

    public static ResourceManager ResourceManager { get; } =
        new("DroidForge.Desktop.Resources.Strings", typeof(Strings).Assembly);

    /// <summary>Optional explicit UI culture override; null uses <see cref="CultureInfo.CurrentUICulture"/>.</summary>
    public static CultureInfo? Culture
    {
        get => _culture;
        set
        {
            if (!Equals(_culture, value))
            {
                _culture = value;
                LocalizationService.Instance.NotifyCultureChanged();
            }
        }
    }

    public static string AppTitle => Get(nameof(AppTitle));

    public static string AppTagline => Get(nameof(AppTagline));

    public static string ModeNormal => Get(nameof(ModeNormal));

    public static string ModeAdvanced => Get(nameof(ModeAdvanced));

    public static string ActionSave => Get(nameof(ActionSave));

    public static string ActionCancel => Get(nameof(ActionCancel));

    public static string ActionClear => Get(nameof(ActionClear));

    public static string ActionResetDefaults => Get(nameof(ActionResetDefaults));

    public static string SettingsPlatformToolsTitle => Get(nameof(SettingsPlatformToolsTitle));

    public static string SettingsPreferencesTitle => Get(nameof(SettingsPreferencesTitle));

    public static string SettingsAppearanceTheme => Get(nameof(SettingsAppearanceTheme));

    public static string SettingsAppearanceThemeHint => Get(nameof(SettingsAppearanceThemeHint));

    public static string SettingsDataRetentionTitle => Get(nameof(SettingsDataRetentionTitle));

    public static string SettingsCompanionTitle => Get(nameof(SettingsCompanionTitle));

    public static string SettingsStorageTitle => Get(nameof(SettingsStorageTitle));

    public static string SettingsAboutTitle => Get(nameof(SettingsAboutTitle));

    public static string NavGroupOverview => GetOrDefault(nameof(NavGroupOverview), "WORKSPACE");

    public static string NavGroupManagement => GetOrDefault(nameof(NavGroupManagement), "DEVICE MANAGEMENT");

    public static string NavGroupServicing => GetOrDefault(nameof(NavGroupServicing), "SERVICING & FIRMWARE");

    public static string NavGroupSystem => GetOrDefault(nameof(NavGroupSystem), "SYSTEM");

    public static string NavGroupModules => GetOrDefault(nameof(NavGroupModules), "MODULES");

    public static string BadgePlanned => GetOrDefault(nameof(BadgePlanned), "Planned");

    public static string BadgeCore => GetOrDefault(nameof(BadgeCore), "Core");

    public static string SidebarExpandToolTip => GetOrDefault(nameof(SidebarExpandToolTip), "Expand navigation sidebar");

    public static string SidebarCollapseToolTip => GetOrDefault(nameof(SidebarCollapseToolTip), "Minimize navigation sidebar");

    public static string ActiveDeviceNone => GetOrDefault(nameof(ActiveDeviceNone), "No active device");

    public static string StatusAdbChecking => GetOrDefault(nameof(StatusAdbChecking), "ADB: Checking...");

    public static string StatusAdbVersionFormat => GetOrDefault(nameof(StatusAdbVersionFormat), "ADB {0}");

    public static string StatusAdbStatusFormat => GetOrDefault(nameof(StatusAdbStatusFormat), "ADB: {0}");

    public static string StatusDevicesConnectedFormat => GetOrDefault(nameof(StatusDevicesConnectedFormat), "{0} connected ({1} authorized)");

    public static string StatusOpIdle => GetOrDefault(nameof(StatusOpIdle), "Idle");

    public static string StatusOpRunningFormat => GetOrDefault(nameof(StatusOpRunningFormat), "Running: {0} ({1})");

    public static string StatusOpLastFormat => GetOrDefault(nameof(StatusOpLastFormat), "Last op: {0} ({1})");

    public static string PaletteCategoryNavigate => GetOrDefault(nameof(PaletteCategoryNavigate), "Navigate");

    public static string PaletteCategoryActions => GetOrDefault(nameof(PaletteCategoryActions), "Actions");

    public static string PaletteCategoryWireless => GetOrDefault(nameof(PaletteCategoryWireless), "Wireless");

    public static string PaletteCategoryDevice => GetOrDefault(nameof(PaletteCategoryDevice), "Device");

    public static string PaletteCategoryDiagnostics => GetOrDefault(nameof(PaletteCategoryDiagnostics), "Diagnostics");

    public static string PaletteCategoryApplications => GetOrDefault(nameof(PaletteCategoryApplications), "Applications");

    public static string PaletteCategorySwitchDevice => GetOrDefault(nameof(PaletteCategorySwitchDevice), "Switch Device");

    public static string PaletteGoToFormat => GetOrDefault(nameof(PaletteGoToFormat), "Go to {0}");

    public static string PaletteSelectDeviceFormat => GetOrDefault(nameof(PaletteSelectDeviceFormat), "Select Device: {0}");

    public static string PaletteActionScanTitle => GetOrDefault(nameof(PaletteActionScanTitle), "Scan Connected Devices");

    public static string PaletteActionScanSubtitle => GetOrDefault(nameof(PaletteActionScanSubtitle), "Refresh ADB & Fastboot device inventory");

    public static string PaletteActionModeNormalTitle => GetOrDefault(nameof(PaletteActionModeNormalTitle), "Switch to Normal Mode");

    public static string PaletteActionModeAdvancedTitle => GetOrDefault(nameof(PaletteActionModeAdvancedTitle), "Switch to Advanced Mode");

    public static string PaletteActionModeSubtitle => GetOrDefault(nameof(PaletteActionModeSubtitle), "Toggle guarded system/bootloader engineering controls");

    public static string PaletteActionSidebarExpandTitle => GetOrDefault(nameof(PaletteActionSidebarExpandTitle), "Expand Navigation Sidebar");

    public static string PaletteActionSidebarCollapseTitle => GetOrDefault(nameof(PaletteActionSidebarCollapseTitle), "Collapse Navigation Sidebar");

    public static string PaletteActionSidebarSubtitle => GetOrDefault(nameof(PaletteActionSidebarSubtitle), "Toggle compact navigation rail");

    public static string PaletteActionQrTitle => GetOrDefault(nameof(PaletteActionQrTitle), "Pair Wireless Device via QR Code");

    public static string PaletteActionQrSubtitle => GetOrDefault(nameof(PaletteActionQrSubtitle), "Generate ephemeral Android 11+ ADB Wi-Fi pairing QR code");

    public static string PaletteActionScreenshotTitle => GetOrDefault(nameof(PaletteActionScreenshotTitle), "Capture Device Screenshot (.png)");

    public static string PaletteActionScreenshotSubtitle => GetOrDefault(nameof(PaletteActionScreenshotSubtitle), "Save lossless display PNG via adb exec-out screencap -p");

    public static string PaletteActionScrcpyTitle => GetOrDefault(nameof(PaletteActionScrcpyTitle), "Mirror Device Screen (scrcpy)");

    public static string PaletteActionScrcpySubtitle => GetOrDefault(nameof(PaletteActionScrcpySubtitle), "Launch external scrcpy screen mirroring window");

    public static string PaletteActionLogcatTitle => GetOrDefault(nameof(PaletteActionLogcatTitle), "Toggle Live Streaming Logcat");

    public static string PaletteActionLogcatSubtitle => GetOrDefault(nameof(PaletteActionLogcatSubtitle), "Open Repair Center and stream real-time device logs");

    public static string PaletteActionHealthTitle => GetOrDefault(nameof(PaletteActionHealthTitle), "Run Device Health Check");

    public static string PaletteActionHealthSubtitle => GetOrDefault(nameof(PaletteActionHealthSubtitle), "Execute multi-point Android storage, battery, PM, and security diagnostics");

    public static string PaletteActionInstallApkTitle => GetOrDefault(nameof(PaletteActionInstallApkTitle), "Inspect & Install APK or App Bundle (.apk/.apks/.xapk)");

    public static string PaletteActionInstallApkSubtitle => GetOrDefault(nameof(PaletteActionInstallApkSubtitle), "Open Application Manager package installer & analyzer");

    public static string PaletteHintGlobal => GetOrDefault(nameof(PaletteHintGlobal), "Global");

    public static string PaletteHintMode => GetOrDefault(nameof(PaletteHintMode), "Mode");

    public static string PaletteHintView => GetOrDefault(nameof(PaletteHintView), "View");

    public static string PaletteHintConnection => GetOrDefault(nameof(PaletteHintConnection), "Connection");

    public static string PaletteHintDevice => GetOrDefault(nameof(PaletteHintDevice), "Device");

    public static string PaletteHintRepair => GetOrDefault(nameof(PaletteHintRepair), "Repair");

    public static string PaletteHintApps => GetOrDefault(nameof(PaletteHintApps), "Apps");

    public static string SettingsLanguageSystemDefault => GetOrDefault(nameof(SettingsLanguageSystemDefault), "System Default");

    public static string SettingsSavedNotification => GetOrDefault(nameof(SettingsSavedNotification), "Settings saved and applied.");

    public static string SettingsFfmpegNotChecked => GetOrDefault(nameof(SettingsFfmpegNotChecked), "Not checked (optional on-demand LGPL-2.1 binary)");

    public static string SettingsFfmpegUnavailable => GetOrDefault(nameof(SettingsFfmpegUnavailable), "FFmpeg manager unavailable.");

    public static string SettingsVerboseLoggingCheck => GetOrDefault(nameof(SettingsVerboseLoggingCheck), "Verbose diagnostic logging (Debug level for DFCP, ADB & FFmpeg)");

    public static string LogsVerboseToggle => GetOrDefault(nameof(LogsVerboseToggle), "Verbose (Debug)");

    public static string LogsSearchWatermark => GetOrDefault(nameof(LogsSearchWatermark), "Filter live logs by source, message, or severity...");

    public static string LogsFilterAll => GetOrDefault(nameof(LogsFilterAll), "All");

    public static string LogsFilterDebug => GetOrDefault(nameof(LogsFilterDebug), "Debug");

    public static string LogsFilterInfo => GetOrDefault(nameof(LogsFilterInfo), "Info");

    public static string LogsFilterWarning => GetOrDefault(nameof(LogsFilterWarning), "Warn+");

    public static string LogsFilterError => GetOrDefault(nameof(LogsFilterError), "Errors");

    public static string LogsNoMatchingEntries => GetOrDefault(nameof(LogsNoMatchingEntries), "No log entries match the active severity filter or search query.");

    public static string DevMgrPopoutMirror => GetOrDefault(nameof(DevMgrPopoutMirror), "Pop Out Window");

    public static string DevMgrPopinMirror => GetOrDefault(nameof(DevMgrPopinMirror), "Dock Inline");

    public static string DevMgrViewLogs => GetOrDefault(nameof(DevMgrViewLogs), "View Logs");

    public static string DevMgrMirrorPopoutTitle => GetOrDefault(nameof(DevMgrMirrorPopoutTitle), "DroidForge Clean-Room Mirror");

    public static string DevMgrMirrorPoppedOutNote => GetOrDefault(nameof(DevMgrMirrorPoppedOutNote), "Mirror viewport is open in a separate pop-out window. Close that window or click Dock Inline to resume inline display.");

    public static string ThemeModeDark => GetOrDefault(nameof(ThemeModeDark), "Dark");

    public static string ThemeModeLight => GetOrDefault(nameof(ThemeModeLight), "Light");

    public static string ThemeModeSystem => GetOrDefault(nameof(ThemeModeSystem), "System");

    public static string FileMgrConflictSkipTitle => GetOrDefault(nameof(FileMgrConflictSkipTitle), "Skip existing");

    public static string FileMgrConflictSkipDesc => GetOrDefault(nameof(FileMgrConflictSkipDesc), "Leave existing destination files untouched.");

    public static string FileMgrConflictRenameTitle => GetOrDefault(nameof(FileMgrConflictRenameTitle), "Keep both (rename)");

    public static string FileMgrConflictRenameDesc => GetOrDefault(nameof(FileMgrConflictRenameDesc), "Automatically append ' (1)', ' (2)', etc. to avoid overwriting.");

    public static string FileMgrConflictOverwriteTitle => GetOrDefault(nameof(FileMgrConflictOverwriteTitle), "Overwrite (confirm)");

    public static string FileMgrConflictOverwriteDesc => GetOrDefault(nameof(FileMgrConflictOverwriteDesc), "Prompt for explicit confirmation before replacing an existing file.");

    public static string ConfirmationRiskFormat => GetOrDefault(nameof(ConfirmationRiskFormat), "Risk: {0}");

    public static string BusyStartingMirrorTitle => GetOrDefault(nameof(BusyStartingMirrorTitle), "Starting Embedded Mirroring");

    public static string BusyCheckingCompanionDetailFormat => GetOrDefault(nameof(BusyCheckingCompanionDetailFormat), "Checking DroidForge Companion & FFmpeg on {0}...");

    public static string BusyUpdatingCompanionDetailFormat => GetOrDefault(nameof(BusyUpdatingCompanionDetailFormat), "Installing DroidForge Companion v{0} on {1}...");

    public static string BusyConnectingMirrorDetailFormat => GetOrDefault(nameof(BusyConnectingMirrorDetailFormat), "Connecting clean-room mirror stream on {0}...");

    public static string BusyCheckingMirrorPrereqTitle => GetOrDefault(nameof(BusyCheckingMirrorPrereqTitle), "Checking Mirror Prerequisites");

    public static string BusyInstallingCompanionTitle => GetOrDefault(nameof(BusyInstallingCompanionTitle), "Installing DroidForge Companion");

    public static string BusyInstallingCompanionDetailFormat => GetOrDefault(nameof(BusyInstallingCompanionDetailFormat), "Installing & pinning '{0}' on {1}...");

    public static string BusyPinningCompanionTitle => GetOrDefault(nameof(BusyPinningCompanionTitle), "Pinning DroidForge Companion");

    public static string BusyPinningCompanionDetailFormat => GetOrDefault(nameof(BusyPinningCompanionDetailFormat), "Pinning installed signer fingerprint on {0}...");

    public static string BusyPinningCompanionGenericDetail => GetOrDefault(nameof(BusyPinningCompanionGenericDetail), "Inspecting Companion APK or connected device signer...");

    public static string BusySwitchingAudioTitle => GetOrDefault(nameof(BusySwitchingAudioTitle), "Switching Audio Output");

    public static string BusyAudioPcDetail => GetOrDefault(nameof(BusyAudioPcDetail), "Routing device audio to PC speakers...");

    public static string BusyAudioPhoneDetail => GetOrDefault(nameof(BusyAudioPhoneDetail), "Restoring audio to phone speaker...");

    public static string BusyCollectingBugreportTitle => GetOrDefault(nameof(BusyCollectingBugreportTitle), "Collecting ADB Bugreport");

    public static string BusyCollectingBugreportDeviceDetailFormat => GetOrDefault(nameof(BusyCollectingBugreportDeviceDetailFormat), "Capturing diagnostic archive from {0}...");

    public static string BusyCollectingBugreportGenericDetail => GetOrDefault(nameof(BusyCollectingBugreportGenericDetail), "Capturing device bugreport archive (this may take a few minutes)...");

    public static string BusyDownloadingPlatformToolsTitle => GetOrDefault(nameof(BusyDownloadingPlatformToolsTitle), "Downloading Android Platform-Tools");

    public static string BusyDownloadingPlatformToolsDetailFormat => GetOrDefault(nameof(BusyDownloadingPlatformToolsDetailFormat), "Downloading Google SDK Platform-Tools r{0}...");

    public static string BusyInspectingApkDetailFormat => GetOrDefault(nameof(BusyInspectingApkDetailFormat), "Inspecting '{0}'...");

    public static string BusyInstallingCompanionOntoDeviceFormat => GetOrDefault(nameof(BusyInstallingCompanionOntoDeviceFormat), "Installing '{0}' onto {1}...");

    public static string BusyDownloadingFfmpegTitle => GetOrDefault(nameof(BusyDownloadingFfmpegTitle), "Installing LGPL-2.1 FFmpeg");

    public static string BusyDownloadingFfmpegDetail => GetOrDefault(nameof(BusyDownloadingFfmpegDetail), "Starting verified LGPL-2.1 FFmpeg download...");

    public static string BusyInstallingAppTitle => GetOrDefault(nameof(BusyInstallingAppTitle), "Installing Application");

    public static string BusyRunningHealthTitle => GetOrDefault(nameof(BusyRunningHealthTitle), "Running Device Health Check");

    public static string BusyRunningHealthDetail => GetOrDefault(nameof(BusyRunningHealthDetail), "Gathering battery, storage, thermal, and system diagnostics...");

    public static string BusyExportingDiagnosticsTitle => GetOrDefault(nameof(BusyExportingDiagnosticsTitle), "Exporting Diagnostics Bundle");

    public static string BusyExportingDiagnosticsDetail => GetOrDefault(nameof(BusyExportingDiagnosticsDetail), "Collecting sanitized report, logcat, and DFCP Companion logs...");

    public static string BusyFlashingFirmwareTitle => GetOrDefault(nameof(BusyFlashingFirmwareTitle), "Flashing Firmware Package");

    public static string BusyFlashingFirmwareDetailFormat => GetOrDefault(nameof(BusyFlashingFirmwareDetailFormat), "Executing audited Fastboot flash for '{0}'...");

    public static string BusySideloadingOtaTitle => GetOrDefault(nameof(BusySideloadingOtaTitle), "Sideloading OTA Package");

    public static string BusySideloadingOtaDetailFormat => GetOrDefault(nameof(BusySideloadingOtaDetailFormat), "Streaming '{0}' over ADB sideload...");

    public static string BusyUnlockingBootloaderTitle => GetOrDefault(nameof(BusyUnlockingBootloaderTitle), "Unlocking Bootloader");

    public static string BusyUnlockingBootloaderDetail => GetOrDefault(nameof(BusyUnlockingBootloaderDetail), "Executing audited Fastboot bootloader unlock workflow...");

    public static string BusyInstallingDroppedApkTitle => GetOrDefault(nameof(BusyInstallingDroppedApkTitle), "Installing Dropped APK");

    public static string BusyInstallingDroppedApkDetailFormat => GetOrDefault(nameof(BusyInstallingDroppedApkDetailFormat), "Installing '{0}' onto {1}...");

    public static string BusyUploadingMirrorDropTitle => GetOrDefault(nameof(BusyUploadingMirrorDropTitle), "Uploading Files to Device");

    public static string BusyUploadingMirrorDropDetailFormat => GetOrDefault(nameof(BusyUploadingMirrorDropDetailFormat), "Queuing {0} file(s) to /sdcard/Download on {1}...");

    public static string BusyUploadingSingleFileFormat => GetOrDefault(nameof(BusyUploadingSingleFileFormat), "Queuing '{0}' ({1}/{2})...");

    public static string BusyVerifyingRootTitle => GetOrDefault(nameof(BusyVerifyingRootTitle), "Verifying Root Access");

    public static string BusyVerifyingRootDetailFormat => GetOrDefault(nameof(BusyVerifyingRootDetailFormat), "Running explicit su -c id verification on {0}...");

    public static string BusyInstallingRootModuleTitle => GetOrDefault(nameof(BusyInstallingRootModuleTitle), "Installing Root Module");

    public static string BusyInstallingRootModuleDetailFormat => GetOrDefault(nameof(BusyInstallingRootModuleDetailFormat), "Installing Magisk/KernelSU module '{0}'...");

    public static string BusyExtractingPartitionTitle => GetOrDefault(nameof(BusyExtractingPartitionTitle), "Extracting Partition Image");

    public static string FirmwareInspectAvbBtn => GetOrDefault(nameof(FirmwareInspectAvbBtn), "Inspect AVB0 (.img)");

    public static string FirmwareBaseImagesWatermark => GetOrDefault(nameof(FirmwareBaseImagesWatermark), "Optional base .img dir (incremental OTA)...");

    public static string FirmwareBaseImagesTip => GetOrDefault(nameof(FirmwareBaseImagesTip), "Optional folder of extracted base partition .img files used to satisfy SOURCE_COPY incremental OTA operations.");

    public static string RepairUiTapBtn => GetOrDefault(nameof(RepairUiTapBtn), "Tap");

    public static string DevMgrEmbeddedVirtualDisplay => GetOrDefault(nameof(DevMgrEmbeddedVirtualDisplay), "Virtual Display");

    public static string DevMgrEmbeddedVirtualDisplayWatermark => GetOrDefault(nameof(DevMgrEmbeddedVirtualDisplayWatermark), "1280x720");

    public static string DevMgrEmbeddedVirtualDisplayTip => GetOrDefault(nameof(DevMgrEmbeddedVirtualDisplayTip), "Create a headless Android VirtualDisplay (WxH or WxH/dpi) inside Companion Mirror without altering the physical phone display.");

    public static string BusyExtractingPartitionDetailFormat => GetOrDefault(nameof(BusyExtractingPartitionDetailFormat), "Pulling {0} image from {1} & verifying SHA-256...");

    public static string BusyRootAppBackupTitle => GetOrDefault(nameof(BusyRootAppBackupTitle), "Root App + Private Data Backup");

    public static string BusyRootAppBackupDetailFormat => GetOrDefault(nameof(BusyRootAppBackupDetailFormat), "Archiving APK + /data/user/0/{0} with SHA-256 manifest...");

    public static string BusyRootAppRestoreTitle => GetOrDefault(nameof(BusyRootAppRestoreTitle), "Restoring Private App Data");

    public static string BusyRootAppRestoreDetailFormat => GetOrDefault(nameof(BusyRootAppRestoreDetailFormat), "Restoring '{0}' with UID ownership & SELinux labels...");

    public static string BusyCapturingDmesgTitle => GetOrDefault(nameof(BusyCapturingDmesgTitle), "Capturing Kernel Ring Buffer");

    public static string BusyCapturingDmesgDetail => GetOrDefault(nameof(BusyCapturingDmesgDetail), "Reading sanitized kernel dmesg diagnostics via root...");

    public static string BusyInspectingOdinTitle => GetOrDefault(nameof(BusyInspectingOdinTitle), "Inspecting Samsung Odin Package");

    public static string BusyInspectingOdinDetailFormat => GetOrDefault(nameof(BusyInspectingOdinDetailFormat), "Verifying .tar.md5 checksum & headers for '{0}'...");

    public static string BusyFlashingOdinTitle => GetOrDefault(nameof(BusyFlashingOdinTitle), "Flashing Samsung Odin Firmware");

    public static string BusyFlashingOdinDetailFormat => GetOrDefault(nameof(BusyFlashingOdinDetailFormat), "Extracting and flashing {0} Odin slot(s) via Heimdall...");

    public static string OdinReadinessTitle => GetOrDefault(nameof(OdinReadinessTitle), "Heimdall & Download Mode USB Advisor");

    public static string AppMgrRootSectionTitle => GetOrDefault(nameof(AppMgrRootSectionTitle), "Root Private Data (/data/user/0) — Read-Only Inspector & Backup");

    public static string AppMgrRootVerifyBtn => GetOrDefault(nameof(AppMgrRootVerifyBtn), "Verify Root");

    public static string AppMgrRootListFiles => GetOrDefault(nameof(AppMgrRootListFiles), "Inspect /data/user/0");

    public static string AppMgrRootBackupAppData => GetOrDefault(nameof(AppMgrRootBackupAppData), "Backup APK + /data");

    public static string AppMgrRootRestoreAppData => GetOrDefault(nameof(AppMgrRootRestoreAppData), "Restore /data Backup");

    public static string AppMgrRootSharedPrefsLabel => GetOrDefault(nameof(AppMgrRootSharedPrefsLabel), "SharedPreferences (.xml)");

    public static string AppMgrRootDatabasesLabel => GetOrDefault(nameof(AppMgrRootDatabasesLabel), "Databases (SQLite Schema)");

    public static string BusyStagingBootTitle => GetOrDefault(nameof(BusyStagingBootTitle), "Staging Stock Boot Image");

    public static string BusyStagingBootDetailFormat => GetOrDefault(nameof(BusyStagingBootDetailFormat), "Inspecting and verifying '{0}'...");

    public static string BusyPushingBootTitle => GetOrDefault(nameof(BusyPushingBootTitle), "Pushing Stock Boot Image");

    public static string BusyPushingBootDetailFormat => GetOrDefault(nameof(BusyPushingBootDetailFormat), "Uploading '{0}' to /sdcard/Download...");

    public static string BusyPullingPatchedBootTitle => GetOrDefault(nameof(BusyPullingPatchedBootTitle), "Pulling Patched Boot Image");

    public static string BusyPullingPatchedBootDetailFormat => GetOrDefault(nameof(BusyPullingPatchedBootDetailFormat), "Searching /sdcard/Download on {0} for *patched*.img...");

    public static string DevMgrBootPatchTitle => GetOrDefault(nameof(DevMgrBootPatchTitle), "Guided init_boot / boot.img Patching Helper (Magisk / KernelSU)");

    public static string DevMgrBootStageStockBtn => GetOrDefault(nameof(DevMgrBootStageStockBtn), "Stage Stock .img / AP .tar.md5");

    public static string DevMgrBootPushPhoneBtn => GetOrDefault(nameof(DevMgrBootPushPhoneBtn), "Push to /sdcard/Download");

    public static string DevMgrBootPullPatchedBtn => GetOrDefault(nameof(DevMgrBootPullPatchedBtn), "Pull Latest Patched .img");

    public static string DevMgrBootWrapOdinBtn => GetOrDefault(nameof(DevMgrBootWrapOdinBtn), "Wrap as Odin .tar.md5");

    public static string DevMgrBootStageFirmwareBtn => GetOrDefault(nameof(DevMgrBootStageFirmwareBtn), "Stage in Firmware Center");

    public static string OdinTransportLabel => GetOrDefault(nameof(OdinTransportLabel), "USB Protocol Transport");

    public static string FirmwareExtractPayloadBoot => GetOrDefault(nameof(FirmwareExtractPayloadBoot), "Extract Boot/Recovery (.img)");

    public static string FirmwareExtractPayloadBootTip => GetOrDefault(nameof(FirmwareExtractPayloadBootTip), "Extract allowlisted boot/init_boot/vendor_boot/dtbo/vbmeta/recovery images from payload.bin with SHA-256 verification");

    public static string BusyExtractingPayloadTitle => GetOrDefault(nameof(BusyExtractingPayloadTitle), "Extracting payload.bin Partitions");

    public static string BusyExtractingPayloadDetailFormat => GetOrDefault(nameof(BusyExtractingPayloadDetailFormat), "Unpacking SHA-256 verified images from '{0}'...");

    public static string DevMgrMirrorSnapshot => GetOrDefault(nameof(DevMgrMirrorSnapshot), "Snapshot PNG");

    public static string DevMgrMirrorSnapshotTip => GetOrDefault(nameof(DevMgrMirrorSnapshotTip), "Save an instant lossless PNG snapshot of the current mirrored frame");

    public static string DevMgrEmbeddedRecord => GetOrDefault(nameof(DevMgrEmbeddedRecord), "Record Stream");

    public static string DevMgrEmbeddedRecordTip => GetOrDefault(nameof(DevMgrEmbeddedRecordTip), "Mux live embedded mirror packets cleanly to .mp4 or .mkv via FFmpeg without re-encoding");

    public static string DevMgrEmbeddedStopRecord => GetOrDefault(nameof(DevMgrEmbeddedStopRecord), "Stop Recording");

    public static string DevMgrEmbeddedStopRecordTip => GetOrDefault(nameof(DevMgrEmbeddedStopRecordTip), "Finalize and close the active .mp4/.mkv mirror recording");

    public static string DevMgrCompanionBridgeTitle => GetOrDefault(nameof(DevMgrCompanionBridgeTitle), "DFCP/1 Companion Bridge — Clipboard Sync & Live Telemetry");

    public static string DevMgrCompanionTelemetryAuto => GetOrDefault(nameof(DevMgrCompanionTelemetryAuto), "Live Telemetry (5s)");

    public static string DevMgrCompanionTelemetryRefresh => GetOrDefault(nameof(DevMgrCompanionTelemetryRefresh), "Refresh Telemetry");

    public static string DevMgrCompanionClipboardPull => GetOrDefault(nameof(DevMgrCompanionClipboardPull), "Pull Phone Clipboard -> PC");

    public static string DevMgrCompanionClipboardPush => GetOrDefault(nameof(DevMgrCompanionClipboardPush), "Push PC Clipboard -> Phone");

    public static string DevMgrCompanionBatteryLabel => GetOrDefault(nameof(DevMgrCompanionBatteryLabel), "Battery:");

    public static string DevMgrCompanionThermalLabel => GetOrDefault(nameof(DevMgrCompanionThermalLabel), "Thermal:");

    public static string DevMgrCompanionStorageLabel => GetOrDefault(nameof(DevMgrCompanionStorageLabel), "Storage:");

    public static string DevMgrCompanionClipboardLabel => GetOrDefault(nameof(DevMgrCompanionClipboardLabel), "Synced Clipboard:");

    public static string DevMgrRootSecurityInspectButton => GetOrDefault(nameof(DevMgrRootSecurityInspectButton), "Inspect Zygisk / AVB / Slot");

    public static string DevMgrRootSecuritySectionTitle => GetOrDefault(nameof(DevMgrRootSecuritySectionTitle), "Zygisk / DenyList & AVB / Boot-Slot Diagnostics");

    public static string DevMgrRootDenyListTitle => GetOrDefault(nameof(DevMgrRootDenyListTitle), "Active DenyList Entries (Read-Only)");

    public static string BusyInspectingRootSecurityTitle => GetOrDefault(nameof(BusyInspectingRootSecurityTitle), "Inspecting Zygisk & AVB Diagnostics");

    public static string BusyInspectingRootSecurityDetailFormat => GetOrDefault(nameof(BusyInspectingRootSecurityDetailFormat), "Reading verified boot, slot, and Zygisk status on '{0}'...");

    public static string DashLiveTelemetryTitle => GetOrDefault(nameof(DashLiveTelemetryTitle), "Live Fleet Telemetry & Mirror Switcher");

    public static string DashRefreshTelemetry => GetOrDefault(nameof(DashRefreshTelemetry), "Refresh Live Telemetry");

    public static string DashMirrorDevice => GetOrDefault(nameof(DashMirrorDevice), "Mirror");

    public static string DashOpenFiles => GetOrDefault(nameof(DashOpenFiles), "Files");

    public static string DashOpenApps => GetOrDefault(nameof(DashOpenApps), "Apps");

    public static string DashOpenFirmware => GetOrDefault(nameof(DashOpenFirmware), "Firmware");

    public static string DashCompareDevicesTitle => GetOrDefault(nameof(DashCompareDevicesTitle), "Side-by-Side Connected Device Comparison");

    public static string DashCompareNow => GetOrDefault(nameof(DashCompareNow), "Compare");

    public static string DashCompareDiffsOnly => GetOrDefault(nameof(DashCompareDiffsOnly), "Differences Only");

    public static string DevMgrSwitchMirrorLabel => GetOrDefault(nameof(DevMgrSwitchMirrorLabel), "Mirror Target:");

    public static string BackupEncryptToggle => GetOrDefault(nameof(BackupEncryptToggle), "Encrypt (AES-256-GCM)");

    public static string BackupPassphraseWatermark => GetOrDefault(nameof(BackupPassphraseWatermark), "Optional archive passphrase (PBKDF2-SHA256)...");

    public static string BackupDecryptPassphraseWatermark => GetOrDefault(nameof(BackupDecryptPassphraseWatermark), "Passphrase for encrypted archive verification/restore (optional unless encrypted)...");

    public static string AppMgrExportBatchApks => GetOrDefault(nameof(AppMgrExportBatchApks), "Export Selected APKs");

    public static string BusyExportingBatchApksTitle => GetOrDefault(nameof(BusyExportingBatchApksTitle), "Batch Exporting APK Bundles");

    public static string BusyExportingBatchApksDetailFormat => GetOrDefault(nameof(BusyExportingBatchApksDetailFormat), "Pulling {0} selected application package(s)...");

    public static string FirmwareLoadSha256Btn => GetOrDefault(nameof(FirmwareLoadSha256Btn), "Load .sha256 Sidecar");

    public static string FirmwareVerifyHashBtn => GetOrDefault(nameof(FirmwareVerifyHashBtn), "Verify Checksum");

    public static string FirmwareInspectSuperBtn => GetOrDefault(nameof(FirmwareInspectSuperBtn), "Inspect Super / Slot");

    public static string FirmwareInspectSuperTip => GetOrDefault(nameof(FirmwareInspectSuperTip), "Parse dynamic logical super partitions and A/B slot health from Fastboot getvar variables");

    public static string RepairTabLogcat => GetOrDefault(nameof(RepairTabLogcat), "Logcat & Crash Inspector");

    public static string RepairTabDeveloperV2 => GetOrDefault(nameof(RepairTabDeveloperV2), "Profiler / UI Tree / Deep-Link");

    public static string RepairProfilerTitle => GetOrDefault(nameof(RepairProfilerTitle), "Per-App Runtime Profiler (PSS Heap, CPU & Network)");

    public static string RepairProfilerPkgWatermark => GetOrDefault(nameof(RepairProfilerPkgWatermark), "Package name (e.g. com.android.settings)...");

    public static string RepairProfilerRunBtn => GetOrDefault(nameof(RepairProfilerRunBtn), "Profile App");

    public static string RepairDeepLinkTitle => GetOrDefault(nameof(RepairDeepLinkTitle), "Deep-Link & Intent Launcher");

    public static string RepairDeepLinkUriWatermark => GetOrDefault(nameof(RepairDeepLinkUriWatermark), "URI (e.g. https://example.com or myapp://route)...");

    public static string RepairDeepLinkPkgWatermark => GetOrDefault(nameof(RepairDeepLinkPkgWatermark), "Optional target package filter...");

    public static string RepairDeepLinkLaunchBtn => GetOrDefault(nameof(RepairDeepLinkLaunchBtn), "Launch Deep-Link");

    public static string RepairUiTreeTitle => GetOrDefault(nameof(RepairUiTreeTitle), "Live UI Automator Layout Hierarchy");

    public static string RepairUiTreeDumpBtn => GetOrDefault(nameof(RepairUiTreeDumpBtn), "Dump UI Hierarchy");

    public static string RepairUiTreeClickableOnly => GetOrDefault(nameof(RepairUiTreeClickableOnly), "Show Clickable Nodes Only");

    public static string BusyStartingMirrorGridTitle => GetOrDefault(nameof(BusyStartingMirrorGridTitle), "Starting Multi-Device Mirror Grid");

    public static string BusyStartingMirrorGridDetailFormat => GetOrDefault(nameof(BusyStartingMirrorGridDetailFormat), "Launching {0} simultaneous clean-room mirror tile(s)...");

    public static string BusyInspectingBatchTitle => GetOrDefault(nameof(BusyInspectingBatchTitle), "Inspecting Batch Fastboot Profile");

    public static string BusyInspectingBatchDetailFormat => GetOrDefault(nameof(BusyInspectingBatchDetailFormat), "Parsing and SHA-256 hashing '{0}'...");

    public static string BusyExecutingBatchTitle => GetOrDefault(nameof(BusyExecutingBatchTitle), "Executing Batch Fastboot Profile");

    public static string BusyExecutingBatchDetailFormat => GetOrDefault(nameof(BusyExecutingBatchDetailFormat), "Running audited Fastboot sequence '{0}'...");

    public static string DevMgrGridTitle => GetOrDefault(nameof(DevMgrGridTitle), "Multi-Device Mirror Grid & Broadcast Control");

    public static string DevMgrGridStartAll => GetOrDefault(nameof(DevMgrGridStartAll), "Start All Online");

    public static string DevMgrGridStopAll => GetOrDefault(nameof(DevMgrGridStopAll), "Stop All");

    public static string DevMgrGridToggleExpand => GetOrDefault(nameof(DevMgrGridToggleExpand), "Show / Hide Grid");

    public static string DevMgrGridStartTile => GetOrDefault(nameof(DevMgrGridStartTile), "Start");

    public static string DevMgrGridStopTile => GetOrDefault(nameof(DevMgrGridStopTile), "Stop");

    public static string DevMgrGridBroadcastToggle => GetOrDefault(nameof(DevMgrGridBroadcastToggle), "Broadcast Input to Checked Tiles");

    public static string DevMgrGridBroadcastWatermark => GetOrDefault(nameof(DevMgrGridBroadcastWatermark), "Broadcast text to all active tiles...");

    public static string DevMgrGridBroadcastTextBtn => GetOrDefault(nameof(DevMgrGridBroadcastTextBtn), "Broadcast Text");

    public static string DevMgrGridBroadcastPasteBtn => GetOrDefault(nameof(DevMgrGridBroadcastPasteBtn), "Broadcast Paste");

    public static string DevMgrGridEmpty => GetOrDefault(nameof(DevMgrGridEmpty), "Connect two or more online ADB devices in System mode to mirror and broadcast inputs simultaneously.");

    public static string FirmwareModeBatchFlashAll => GetOrDefault(nameof(FirmwareModeBatchFlashAll), "Batch Flash-All");

    public static string BatchDirectoryTitle => GetOrDefault(nameof(BatchDirectoryTitle), "Batch Fastboot Profile & flash-all Inspector");

    public static string BatchPolicyNote => GetOrDefault(nameof(BatchPolicyNote), "Safely parses flash-all.{bat,sh} or discovered .img files without invoking a shell; blocks non-allowlisted partitions and wipe flags (-w).");

    public static string BatchDirWatermark => GetOrDefault(nameof(BatchDirWatermark), "Extracted factory folder with flash-all or .img files...");

    public static string BatchInspectBtn => GetOrDefault(nameof(BatchInspectBtn), "Inspect Folder");

    public static string BatchLoadJsonBtn => GetOrDefault(nameof(BatchLoadJsonBtn), "Load Profile JSON");

    public static string BatchSaveJsonBtn => GetOrDefault(nameof(BatchSaveJsonBtn), "Save Profile JSON");

    public static string BatchIssuesTitle => GetOrDefault(nameof(BatchIssuesTitle), "Validation Blockers & Advisories");

    public static string BatchPlanTitle => GetOrDefault(nameof(BatchPlanTitle), "Ordered Fastboot Execution Plan");

    public static string BatchExecuteBtn => GetOrDefault(nameof(BatchExecuteBtn), "Execute Batch Profile");

    public static string ActionPause => GetOrDefault(nameof(ActionPause), "Pause");

    public static string ActionResume => GetOrDefault(nameof(ActionResume), "Resume");

    public static string TransferPauseAll => GetOrDefault(nameof(TransferPauseAll), "Pause All");

    public static string TransferResumeAll => GetOrDefault(nameof(TransferResumeAll), "Resume All");

    public static string BackupIncrementalToggle => GetOrDefault(nameof(BackupIncrementalToggle), "Incremental Diff vs. Selected Baseline");

    public static string BackupIncrementalTip => GetOrDefault(nameof(BackupIncrementalTip), "Reuse SHA-256 verified unchanged files from the selected unencrypted archive's manifest.json instead of pulling them again over USB.");

    public static string AppMgrAuditSelected => GetOrDefault(nameof(AppMgrAuditSelected), "Audit Selected");

    public static string AppMgrEnableSelected => GetOrDefault(nameof(AppMgrEnableSelected), "Enable Selected");

    public static string AppMgrRollbackBatch => GetOrDefault(nameof(AppMgrRollbackBatch), "Rollback Last Batch");

    public static string BusyEnablingBatchAppsTitle => GetOrDefault(nameof(BusyEnablingBatchAppsTitle), "Enabling Checked Applications");

    public static string BusyEnablingBatchAppsDetailFormat => GetOrDefault(nameof(BusyEnablingBatchAppsDetailFormat), "Enabling {0} package(s) for --user 0...");

    public static string BusyAuditingBatchAppsTitle => GetOrDefault(nameof(BusyAuditingBatchAppsTitle), "Auditing Checked Applications");

    public static string BusyAuditingBatchAppsDetailFormat => GetOrDefault(nameof(BusyAuditingBatchAppsDetailFormat), "Inspecting permissions, installers & SDK targets for {0} app(s)...");

    public static string BusyPerfettoTitle => GetOrDefault(nameof(BusyPerfettoTitle), "Recording Perfetto System Trace");

    public static string BusyPerfettoDetailFormat => GetOrDefault(nameof(BusyPerfettoDetailFormat), "Capturing {0} trace for {1}s ({2} MB buffer)...");

    public static string GetModuleTitle(NavigationSectionId id, string fallback) =>
        GetOrDefault($"ModuleTitle{id}", fallback);

    public static string GetModuleShortTitle(NavigationSectionId id, string fallback) =>
        GetOrDefault($"ModuleShortTitle{id}", fallback);

    public static string GetModuleSubtitle(NavigationSectionId id, string fallback) =>
        GetOrDefault($"ModuleSubtitle{id}", fallback);

    public static void ApplyLanguage(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            Culture = null;
            return;
        }

        try
        {
            Culture = CultureInfo.GetCultureInfo(languageCode.Trim());
        }
        catch (CultureNotFoundException)
        {
            Culture = null;
        }
    }

    public static string Get(string key, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return ResourceManager.GetString(key, culture ?? Culture ?? CultureInfo.CurrentUICulture) ?? key;
    }

    public static string GetOrDefault(string key, string fallback, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return ResourceManager.GetString(key, culture ?? Culture ?? CultureInfo.CurrentUICulture) ?? fallback;
    }
}
