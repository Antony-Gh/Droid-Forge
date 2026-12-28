using Avalonia.Headless.XUnit;
using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DroidForge.Desktop.Tests;

[Collection("DesktopStaticUiState")]
public sealed class Phase9DesktopViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public Phase9DesktopViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-p9vm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task DeviceManagerViewModel_ExercisesFleetRunnerUndoRollbackAndDeveloperQuickToggles()
    {
        var usbXiaomi = new AndroidDevice
        {
            Serial = "XIA_DEV1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Xiaomi", Model = "23113RKC6G" },
        };

        var registry = new StubRegistry([usbXiaomi]);
        var maintenance = new StubMaintenanceService();
        var fleet = new StubFleetExecutionService();
        var workspace = new WorkspaceContext { MaskSerialNumbers = true };
        var picker = new TempFolderFilePicker(_tempDir);

        using var vm = new DeviceManagerViewModel(
            registry,
            maintenance,
            workspace,
            new ImmediateDispatcher(),
            filePicker: picker,
            fleetExecutionService: fleet,
            oemCatalogService: new OemCatalogService());

        // 1. Export conservative template & run on fleet
        await vm.ExportConservativeProfileCommand.ExecuteAsync(null);
        Assert.True(vm.HasLoadedProfile);
        Assert.Single(Directory.GetFiles(_tempDir, "droidforge-profile-*.json"));

        await vm.RunProfileOnFleetCommand.ExecuteAsync(null);
        Assert.True(vm.HasLastFleetReport);
        Assert.Contains("Batch", vm.FleetRunSummary);
        Assert.True(vm.HasUndoRecords);
        Assert.Single(vm.UndoRecords);
        Assert.Equal(SerialMasker.Mask("XIA_DEV1"), vm.UndoRecords[0].SerialDisplay);

        // 2. Rollback undo record
        await vm.RollbackUndoItemCommand.ExecuteAsync(vm.UndoRecords[0]);
        Assert.True(vm.UndoRecords[0].IsRolledBack);

        // 3. Export fleet report JSON
        await vm.ExportLastFleetReportCommand.ExecuteAsync(null);
        Assert.Single(Directory.GetFiles(_tempDir, "droidforge-fleet-report-*.json"));

        // 4. Developer Quick Toggles & Window Inspector
        await vm.RefreshDeveloperQuickStateCommand.ExecuteAsync(null);
        Assert.Contains("com.example/.Home", vm.DeveloperTopActivity);
        Assert.Contains("1080x2400", vm.DeveloperDisplayGeometry);
        Assert.Contains("Animations: 0.5x", vm.DeveloperQuickStateSummary);

        await vm.SetStayAwakeCommand.ExecuteAsync(true);
        await vm.SetAnimationScaleCommand.ExecuteAsync("Off");
        await vm.SetLayoutBoundsCommand.ExecuteAsync(true);
        await vm.ResetDisplayOverridesCommand.ExecuteAsync(null);

        Assert.Equal(true, maintenance.LastStayAwake);
        Assert.Equal(DeveloperAnimationScale.Off, maintenance.LastAnimScale);
        Assert.Equal(true, maintenance.LastLayoutBounds);
        Assert.Equal(1, maintenance.DisplayResetCalls);
    }

    [Fact]
    public async Task ConnectionCenterViewModel_PopulatesQuirkHintsAndEnforcesLicenseGateBeforePlatformToolsDownload()
    {
        var unauthorizedXiaomi = new AndroidDevice
        {
            Serial = "XIA_UNAUTH",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Unauthorized,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "unauthorized",
            Info = new DeviceInfo { Manufacturer = "Xiaomi" },
        };

        var registry = new StubRegistry([unauthorizedXiaomi]);
        var maintenance = new StubMaintenanceService();
        var downloader = new StubPlatformToolsDownloader(_tempDir);
        var confirmation = new StubConfirmationService { NextApprove = false };
        var workspace = new WorkspaceContext();

        using var vm = new ConnectionCenterViewModel(
            registry,
            maintenance,
            new DiagnosticsService(),
            new StubPlatformService(_tempDir),
            workspace,
            new ImmediateDispatcher(),
            new DeviceQuirkAdvisor(),
            downloader,
            confirmation);

        // QuirkHints should contain both Xiaomi and unauthorized recovery guidance
        Assert.True(vm.HasQuirkHints);
        Assert.Contains(vm.QuirkHints, h => h.Id == "xiaomi-usb-security");
        Assert.Contains(vm.QuirkHints, h => h.Id == "adb-transport-recovery");

        // Declining license dialog must never trigger download
        await vm.DownloadPlatformToolsCommand.ExecuteAsync(null);
        Assert.Equal(0, downloader.DownloadCallCount);

        // Accepting license dialog triggers verified download and RedetectToolsAsync
        confirmation.NextApprove = true;
        await vm.DownloadPlatformToolsCommand.ExecuteAsync(null);
        Assert.Equal(1, downloader.DownloadCallCount);
        Assert.Equal(1, maintenance.RedetectCount);
    }

    [Fact]
    public async Task ConnectionCenterViewModel_And_SettingsViewModel_InspectOptionalCompanionProfile()
    {
        var onlineAdb = new AndroidDevice
        {
            Serial = "PIX9COMP",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new StubRegistry([onlineAdb]);
        var maintenance = new StubMaintenanceService();
        var workspace = new WorkspaceContext();
        var settingsService = new StubSettingsService();
        var companionService = new StubCompanionVerificationService();

        using var settingsVm = new SettingsViewModel(
            settingsService,
            maintenance,
            new StubPlatformService(_tempDir),
            workspace,
            null,
            new ImmediateDispatcher());

        settingsVm.CompanionDisplayName = "External Helper";
        settingsVm.CompanionPackageName = "org.example.helper";
        settingsVm.CompanionExpectedSha256 = new string('a', 64);
        settingsVm.CompanionMinVersionCodeText = "10";
        settingsVm.CompanionAllowBaseApkPullFallback = true;
        await settingsVm.SaveSettingsCommand.ExecuteAsync(null);

        Assert.False(settingsVm.HasValidationError);
        Assert.Equal("org.example.helper", settingsService.Current.CompanionProfile?.PackageName);

        using var connVm = new ConnectionCenterViewModel(
            registry,
            maintenance,
            new DiagnosticsService(),
            new StubPlatformService(_tempDir),
            workspace,
            new ImmediateDispatcher(),
            new DeviceQuirkAdvisor(),
            new StubPlatformToolsDownloader(_tempDir),
            new StubConfirmationService { NextApprove = true },
            companionService,
            settingsService);

        Assert.True(connVm.IsCompanionConfigured);
        Assert.True(connVm.CanInspectCompanion);
        Assert.Equal("Ready to Inspect", connVm.CompanionStatusBadge);

        await connVm.InspectCompanionCommand.ExecuteAsync(null);
        Assert.Equal("Verified", connVm.CompanionStatusBadge);
        Assert.True(connVm.HasCompanionDetails);

        settingsVm.ClearCompanionProfileCommand.Execute(null);
        await settingsVm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.False(connVm.IsCompanionConfigured);
        Assert.Equal("Not Configured", connVm.CompanionStatusBadge);

        // Legacy USB-to-Wi-Fi bridge (PROP-05)
        Assert.True(connVm.CanEnableTcpIp);
        Assert.True(connVm.CanRevertToUsb);
        await connVm.EnableTcpIpModeCommand.ExecuteAsync(null);
        Assert.Equal(5555, maintenance.LastTcpIpPort);
        Assert.True(connVm.HasTcpIpStatus);
        Assert.Contains("adb usb", connVm.TcpIpStatusText, StringComparison.OrdinalIgnoreCase);

        await connVm.RevertAdbToUsbCommand.ExecuteAsync(null);
        Assert.Equal(1, maintenance.RevertUsbCalls);
    }

    [Fact]
    public async Task LogsHistoryViewModel_LoadsDeviceSessionsWithPrivacyMasking()
    {
        var sessions = new[]
        {
            new DeviceSession
            {
                Id = Guid.NewGuid(),
                Serial = "SENSITIVE_SERIAL_99",
                ConnectedAt = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
                LastStatus = DeviceStatus.Online,
                LastMode = DeviceMode.System,
                ConnectionType = ConnectionType.Usb,
            },
        };

        var registry = new StubRegistry([], sessions);
        var workspace = new WorkspaceContext { MaskSerialNumbers = true };

        using var vm = new LogsHistoryViewModel(
            new StubOperationEngine(),
            new LiveLogBuffer(50),
            new StubLogExportService(_tempDir),
            new StubConfirmationService { NextApprove = true },
            new StubPlatformService(_tempDir),
            workspace,
            new ImmediateDispatcher(),
            registry);

        await vm.RefreshSessionsCommand.ExecuteAsync(null);
        Assert.True(vm.HasSessions);
        var sessionRow = Assert.Single(vm.DeviceSessions);
        Assert.Equal(SerialMasker.Mask("SENSITIVE_SERIAL_99"), sessionRow.SerialDisplay);
        Assert.Equal("ACTIVE", sessionRow.StatusDisplay);
    }

    [Fact]
    public async Task BackupRestoreViewModel_ExportUsbPimRespectsWorkspaceMaskSetting()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX_PIM_123",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };

        var registry = new StubRegistry([usb]);
        var pim = new StubPimSyncService();
        var workspace = new WorkspaceContext { MaskSerialNumbers = true };

        using var vm = new BackupRestoreViewModel(
            new StubBackupService(),
            registry,
            workspace,
            new TempFolderFilePicker(_tempDir),
            new StubOpener(),
            new ImmediateDispatcher(),
            pim);

        await vm.ExportUsbPimCommand.ExecuteAsync(null);
        Assert.Equal(1, pim.CallCount);
        Assert.True(pim.LastMaskSerialInOutput);
        Assert.Contains("3 contact(s)", vm.FeedbackMessage);
    }

    [Fact]
    public async Task DeviceManagerViewModel_ProfileAndReportFileIoErrors_SurfaceNotificationWithoutThrowing()
    {
        var usb = new AndroidDevice
        {
            Serial = "IO_DEV1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9" },
        };

        var workspace = new WorkspaceContext();
        using var vm = new DeviceManagerViewModel(
            new StubRegistry([usb]),
            new StubMaintenanceService(),
            workspace,
            new ImmediateDispatcher(),
            filePicker: new FixedPathFilePicker(savePath: _tempDir, openPath: _tempDir),
            fleetExecutionService: new StubFleetExecutionService(),
            oemCatalogService: new OemCatalogService());

        await vm.ExportConservativeProfileCommand.ExecuteAsync(null);
        Assert.False(vm.HasLoadedProfile);
        Assert.Equal(NotificationTone.Error, workspace.NotificationTone);
        Assert.Contains("Failed to save device profile", workspace.NotificationMessage, StringComparison.OrdinalIgnoreCase);

        await vm.ImportProfileCommand.ExecuteAsync(null);
        Assert.Equal(NotificationTone.Error, workspace.NotificationTone);
        Assert.Contains("Failed to read device profile", workspace.NotificationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeviceManagerViewModel_RefreshUndoJournalFailure_LogsWarningAndNotifies()
    {
        var workspace = new WorkspaceContext();
        var logger = new RecordingLogger<DeviceManagerViewModel>();
        using var vm = new DeviceManagerViewModel(
            new StubRegistry([]),
            new StubMaintenanceService(),
            workspace,
            new ImmediateDispatcher(),
            fleetExecutionService: new StubFleetExecutionService { ThrowOnUndoQuery = true },
            logger: logger);

        await vm.RefreshUndoJournalCommand.ExecuteAsync(null);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("undo journal", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(NotificationTone.Warning, workspace.NotificationTone);
        Assert.Contains("undo journal", workspace.NotificationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeviceManagerViewModel_PortForwardingRequiresAdvancedMode_AndManagesRules()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX9PORT",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9" },
        };

        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        var maintenance = new StubMaintenanceService();
        using var vm = new DeviceManagerViewModel(
            new StubRegistry([usb]),
            maintenance,
            workspace,
            new ImmediateDispatcher());

        Assert.False(vm.CanManagePortForwards);

        workspace.IsAdvancedMode = true;
        Assert.True(vm.CanManagePortForwards);

        vm.SelectedForwardDirection = AdbForwardDirection.Reverse;
        vm.ForwardHostPort = 5173;
        vm.ForwardDevicePort = 8081;
        await vm.AddPortForwardCommand.ExecuteAsync(null);

        Assert.True(vm.HasPortForwardRules);
        var ruleVm = Assert.Single(vm.PortForwardRules);
        Assert.Equal(AdbForwardDirection.Reverse, ruleVm.Rule.Direction);
        Assert.Equal(5173, ruleVm.Rule.HostPort);
        Assert.Equal(8081, ruleVm.Rule.DevicePort);

        await vm.RemovePortForwardCommand.ExecuteAsync(ruleVm);
        Assert.False(vm.HasPortForwardRules);
        Assert.Empty(vm.PortForwardRules);
    }

    [Fact]
    public async Task DeviceManagerViewModel_SavesAppliesDeletesPortPresets_AndAutoRefreshesInAdvancedMode()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX9PRESET",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
            Info = new DeviceInfo { Manufacturer = "Google", Model = "Pixel 9" },
        };

        var workspace = new WorkspaceContext { IsAdvancedMode = false };
        var maintenance = new StubMaintenanceService();
        // Pre-populate an active rule to verify auto-refresh on entering Advanced Mode
        await maintenance.AddPortForwardAsync("PIX9PRESET", AdbForwardDirection.Forward, 8081, 8081, allowAdvancedOperations: true);
        var settingsService = new StubSettingsService();

        using var vm = new DeviceManagerViewModel(
            new StubRegistry([usb]),
            maintenance,
            workspace,
            new ImmediateDispatcher(),
            settingsService: settingsService);

        Assert.NotEmpty(vm.PortForwardPresets);
        Assert.False(vm.HasPortForwardRules);

        // Switching to Advanced Mode triggers background auto-refresh of active tunnels
        workspace.IsAdvancedMode = true;
        for (var i = 0; i < 40 && !vm.HasPortForwardRules; i++)
        {
            await Task.Delay(10);
        }
        Assert.True(vm.HasPortForwardRules);
        Assert.Contains(vm.PortForwardRules, r => r.Rule.HostPort == 8081);

        // Save a custom preset and persist into AppSettings
        vm.SelectedForwardDirection = AdbForwardDirection.Reverse;
        vm.ForwardHostPort = 4200;
        vm.ForwardDevicePort = 4201;
        vm.ForwardPresetLabelInput = "Angular";
        await vm.SavePortForwardPresetCommand.ExecuteAsync(null);

        var saved = Assert.Single(settingsService.Current.PortForwardPresets);
        Assert.Equal("Angular", saved.Label);
        var customItem = Assert.Single(vm.PortForwardPresets, p => p.IsSavedCustom);

        // Apply custom preset and verify active tunnel added
        await customItem.ApplyCommand.ExecuteAsync(customItem);
        Assert.Contains(vm.PortForwardRules, r => r.Rule.Direction == AdbForwardDirection.Reverse && r.Rule.HostPort == 4200 && r.Rule.DevicePort == 4201);

        // Delete custom preset
        await customItem.DeleteCommand.ExecuteAsync(customItem);
        Assert.Empty(settingsService.Current.PortForwardPresets);
        Assert.DoesNotContain(vm.PortForwardPresets, p => p.IsSavedCustom);
    }

    [Fact]
    public void DeviceManagerViewModel_GatesScrcpyExtendedControlsByDetectedVersion()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX9SCR",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        var registry = new StubRegistry([usb]) { ScrcpyVersionOverride = "2.4" };
        using var vm = new DeviceManagerViewModel(
            registry,
            new StubMaintenanceService(),
            new WorkspaceContext(),
            new ImmediateDispatcher());

        Assert.True(vm.IsScrcpyAvailable);
        Assert.True(vm.IsScrcpyNoAudioSupported);
        Assert.False(vm.IsScrcpyVirtualDisplaySupported);
        Assert.Contains("3.0+", vm.ScrcpyCompatibilityHint, StringComparison.Ordinal);

        registry.ScrcpyVersionOverride = "3.1";
        registry.RaiseStateChanged();
        Assert.True(vm.IsScrcpyNoAudioSupported);
        Assert.True(vm.IsScrcpyVirtualDisplaySupported);
        Assert.Contains("--new-display", vm.ScrcpyCompatibilityHint, StringComparison.Ordinal);

        // Downgrading to scrcpy 1.25 disables both extended controls and resets toggles
        vm.ScrcpyDisableAudio = true;
        vm.ScrcpyVirtualDisplay = true;
        registry.ScrcpyVersionOverride = "1.25";
        registry.RaiseStateChanged();
        Assert.False(vm.IsScrcpyNoAudioSupported);
        Assert.False(vm.IsScrcpyVirtualDisplaySupported);
        Assert.False(vm.ScrcpyDisableAudio);
        Assert.False(vm.ScrcpyVirtualDisplay);
    }

    [Fact]
    public async Task DeviceManagerViewModel_ClearsPortRulesWhenExitingAdvancedMode_AndRejectsInvalidPresetPort()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX9EDGE",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var maintenance = new StubMaintenanceService();
        await maintenance.AddPortForwardAsync("PIX9EDGE", AdbForwardDirection.Forward, 9000, 9000, allowAdvancedOperations: true);
        var workspace = new WorkspaceContext { IsAdvancedMode = true };
        var settings = new StubSettingsService();

        using var vm = new DeviceManagerViewModel(
            new StubRegistry([usb]),
            maintenance,
            workspace,
            new ImmediateDispatcher(),
            settingsService: settings);

        for (var i = 0; i < 40 && !vm.HasPortForwardRules; i++)
        {
            await Task.Delay(10);
        }
        Assert.True(vm.HasPortForwardRules);

        // Exiting Advanced Mode clears displayed active tunnels
        workspace.IsAdvancedMode = false;
        Assert.False(vm.HasPortForwardRules);
        Assert.Empty(vm.PortForwardRules);

        // Invalid preset port does not persist
        workspace.IsAdvancedMode = true;
        vm.ForwardHostPort = 0;
        vm.ForwardDevicePort = 8080;
        await vm.SavePortForwardPresetCommand.ExecuteAsync(null);
        Assert.Empty(settings.Current.PortForwardPresets);
    }

    [Fact]
    public void LocalizationStringsAndMarkupExtension_ResolveAllEmbeddedResxKeysAndCultureFallback()
    {
        try
        {
            DroidForge.Desktop.Localization.Strings.Culture = System.Globalization.CultureInfo.InvariantCulture;
            string[] expectedNonEmpty =
            [
                DroidForge.Desktop.Localization.Strings.AppTitle,
                DroidForge.Desktop.Localization.Strings.AppTagline,
                DroidForge.Desktop.Localization.Strings.ModeNormal,
                DroidForge.Desktop.Localization.Strings.ModeAdvanced,
                DroidForge.Desktop.Localization.Strings.ActionSave,
                DroidForge.Desktop.Localization.Strings.ActionCancel,
                DroidForge.Desktop.Localization.Strings.ActionClear,
                DroidForge.Desktop.Localization.Strings.ActionResetDefaults,
                DroidForge.Desktop.Localization.Strings.SettingsPlatformToolsTitle,
                DroidForge.Desktop.Localization.Strings.SettingsPreferencesTitle,
                DroidForge.Desktop.Localization.Strings.SettingsAppearanceTheme,
                DroidForge.Desktop.Localization.Strings.SettingsAppearanceThemeHint,
                DroidForge.Desktop.Localization.Strings.SettingsDataRetentionTitle,
                DroidForge.Desktop.Localization.Strings.SettingsCompanionTitle,
                DroidForge.Desktop.Localization.Strings.SettingsStorageTitle,
                DroidForge.Desktop.Localization.Strings.SettingsAboutTitle,
            ];
            Assert.All(expectedNonEmpty, s => Assert.False(string.IsNullOrWhiteSpace(s)));
            Assert.Equal("UnmappedResourceKey", DroidForge.Desktop.Localization.Strings.Get("UnmappedResourceKey"));

            var ext = new DroidForge.Desktop.Localization.LocalizeExtension("ModeAdvanced");
            var binding = Assert.IsAssignableFrom<Avalonia.Data.IBinding>(ext.ProvideValue(new DummyServiceProvider()));
            Assert.NotNull(binding);
            Assert.Equal("Advanced Mode", DroidForge.Desktop.Localization.LocalizationService.Instance["ModeAdvanced"]);
            Assert.Equal(
                Avalonia.Media.FlowDirection.LeftToRight,
                DroidForge.Desktop.Localization.LocalizationService.Instance.CurrentFlowDirection);

            DroidForge.Desktop.Localization.Strings.ApplyLanguage("ar");
            Assert.True(DroidForge.Desktop.Localization.LocalizationService.Instance.IsRightToLeft);
            Assert.Equal(
                Avalonia.Media.FlowDirection.RightToLeft,
                DroidForge.Desktop.Localization.LocalizationService.Instance.CurrentFlowDirection);
            Assert.Equal("الوضع المتقدم", DroidForge.Desktop.Localization.LocalizationService.Instance["ModeAdvanced"]);

            DroidForge.Desktop.Localization.Strings.ApplyLanguage(null);
            Assert.Equal(
                Avalonia.Media.FlowDirection.LeftToRight,
                DroidForge.Desktop.Localization.LocalizationService.Instance.CurrentFlowDirection);
        }
        finally
        {
            DroidForge.Desktop.Localization.Strings.Culture = null;
        }
    }

    [Fact]
    public async Task ConnectionCenterViewModel_ValidatesTcpIpPortAndHandlesCompanionErrorCleanly()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX9ERR",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var maintenance = new StubMaintenanceService();
        var workspace = new WorkspaceContext();
        var settings = new StubSettingsService();
        await settings.UpdateAsync(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile { DisplayName = "H", PackageName = "org.example.helper" },
        });
        var companion = new StubCompanionVerificationService { FailNext = true };

        using var vm = new ConnectionCenterViewModel(
            new StubRegistry([usb]),
            maintenance,
            new DiagnosticsService(),
            new StubPlatformService(_tempDir),
            workspace,
            new ImmediateDispatcher(),
            new DeviceQuirkAdvisor(),
            new StubPlatformToolsDownloader(_tempDir),
            new StubConfirmationService { NextApprove = true },
            companion,
            settings);

        // Out-of-bounds TCP/IP port warns cleanly without calling maintenance
        vm.TcpIpPortInput = "99";
        await vm.EnableTcpIpModeCommand.ExecuteAsync(null);
        Assert.Null(maintenance.LastTcpIpPort);
        Assert.Contains("1024", workspace.NotificationMessage ?? string.Empty);

        // Service error on companion sets Error status badge without throwing
        await vm.InspectCompanionCommand.ExecuteAsync(null);
        Assert.Equal("Error", vm.CompanionStatusBadge);
        Assert.False(vm.HasCompanionDetails);
    }

    [AvaloniaFact]
    public async Task DeviceManagerViewModel_EmbeddedMirrorLifecycle_RendersFramesAndSendsControls()
    {
        var usb = new AndroidDevice
        {
            Serial = "PIX9EMB",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };
        var cleanMirror = new StubCleanMirrorService();
        var workspace = new WorkspaceContext();
        using var vm = new DeviceManagerViewModel(
            new StubRegistry([usb]),
            new StubMaintenanceService(),
            workspace,
            new ImmediateDispatcher(),
            cleanMirrorService: cleanMirror);

        Assert.True(vm.IsFfmpegAvailable);
        Assert.True(vm.CanStartEmbeddedMirror);

        vm.EmbeddedMirrorCodec = "h265";
        vm.EmbeddedMirrorBitrateMbps = 12m;
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.True(vm.IsEmbeddedMirrorActive);
        Assert.Equal("PIX9EMB", cleanMirror.ActiveDeviceSerial);
        Assert.Equal("h265", cleanMirror.LastOptions?.VideoCodec);
        Assert.Equal(12_000_000, cleanMirror.LastOptions?.VideoBitrateBps);

        // Emit synthetic 4x4 BGRA32 frame -> updates WriteableBitmap dimensions & status
        cleanMirror.EmitFrame(new DecodedVideoFrame(4, 4, 16, new byte[4 * 4 * 4]));
        Assert.NotNull(vm.EmbeddedMirrorBitmap);
        Assert.Equal(4, vm.EmbeddedMirrorBitmap!.PixelSize.Width);
        Assert.Equal(4, vm.EmbeddedMirrorBitmap.PixelSize.Height);
        Assert.Contains("4×4", vm.EmbeddedMirrorStatusText);

        await vm.SendEmbeddedPointerAsync(MirrorTouchAction.Down, 0.5, 0.25, 1);
        await vm.SendEmbeddedHardwareKeyCommand.ExecuteAsync("4");
        vm.EmbeddedMirrorInputText = "hello";
        await vm.SendEmbeddedClipboardCommand.ExecuteAsync(null);
        await vm.SendEmbeddedRawKeyAsync(MirrorKeyAction.Down, 66);
        await vm.SendEmbeddedScrollGestureAsync(0.5, 0.5, 1.0);
        Assert.Equal(11, cleanMirror.SentControls.Count); // 1 Touch + 2 NavKeys + 1 Clipboard + 1 RawKey + 6 Smooth Scroll Touch
        Assert.Equal(string.Empty, vm.EmbeddedMirrorInputText);

        await vm.StopEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.False(vm.IsEmbeddedMirrorActive);
    }

    private sealed class StubCleanMirrorService : ICleanMirrorService
    {
        public bool IsActive { get; private set; }
        public string? ActiveDeviceSerial { get; private set; }
        public CleanMirrorStartOptions? LastOptions { get; private set; }
        public MirrorAudioStatus AudioStatus { get; private set; } = new(MirrorAudioState.Disabled, false, false, 1.0f, "Audio idle");
        public bool IsAudioMuted { get; private set; }
        public float AudioVolume { get; private set; } = 1.0f;
        public List<MirrorControlMessage> SentControls { get; } = [];
        public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;
        public event EventHandler<string>? SessionEnded;
        public event EventHandler<MirrorAudioStatus>? AudioStatusChanged;

        public FfmpegStatusInfo GetFfmpegStatus() => new(true, "/usr/bin/ffmpeg", "Stub FFmpeg");
        public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(GetFfmpegStatus()));

        public Task<Result> StartAsync(string serial, CleanMirrorStartOptions? options = null, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default)
        {
            IsActive = true;
            ActiveDeviceSerial = serial;
            LastOptions = options;
            return Task.FromResult(Result.Success());
        }

        public void EmitFrame(DecodedVideoFrame frame) =>
            FrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(ActiveDeviceSerial ?? "PIX9EMB", frame, 1));

        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            SentControls.Add(message);
            return Task.FromResult(Result.Success());
        }

        public void SetAudioMuted(bool muted)
        {
            IsAudioMuted = muted;
            AudioStatus = AudioStatus with
            {
                IsMuted = muted,
                State = IsActive ? (muted ? MirrorAudioState.Muted : MirrorAudioState.Active) : AudioStatus.State,
            };
            AudioStatusChanged?.Invoke(this, AudioStatus);
        }

        public void SetAudioVolume(float volume)
        {
            AudioVolume = Math.Clamp(volume, 0.0f, 1.0f);
            AudioStatus = AudioStatus with { Volume = AudioVolume };
            AudioStatusChanged?.Invoke(this, AudioStatus);
        }

        public Task StopAsync()
        {
            IsActive = false;
            var prev = ActiveDeviceSerial;
            ActiveDeviceSerial = null;
            AudioStatus = new(MirrorAudioState.Disabled, false, IsAudioMuted, AudioVolume, "Audio idle");
            AudioStatusChanged?.Invoke(this, AudioStatus);
            if (prev is not null) SessionEnded?.Invoke(this, "Stopped");
            return Task.CompletedTask;
        }

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class TempFolderFilePicker(string folder) : IHostFilePicker
    {
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(folder);
    }

    private sealed class FixedPathFilePicker(string? savePath, string? openPath) : IHostFilePicker
    {
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult(openPath);
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, string filterDescription, CancellationToken cancellationToken = default) =>
            Task.FromResult(savePath);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubOpener : IHostFileOpener
    {
        public Task<Result> OpenFileAsync(string localFilePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    private sealed class StubConfirmationService : IConfirmationService
    {
        public bool NextApprove { get; set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextApprove);
    }

    private sealed class StubRegistry(
        IReadOnlyList<AndroidDevice> devices,
        IReadOnlyList<DeviceSession>? sessions = null) : IDeviceRegistry
    {
        public string? ScrcpyVersionOverride { get; set; }
        public IReadOnlyList<AndroidDevice> Devices => devices;
        public AndroidDevice? SelectedDevice => devices.FirstOrDefault();
        public ConnectionState ConnectionState => new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "/usr/bin/adb", Version = "35.0.2" },
            FastbootTool = new ToolInfo { Kind = ToolKind.Fastboot, Status = ToolStatus.NotFound },
            ScrcpyTool = string.IsNullOrWhiteSpace(ScrcpyVersionOverride)
                ? new ToolInfo { Kind = ToolKind.Scrcpy, Status = ToolStatus.NotFound }
                : new ToolInfo { Kind = ToolKind.Scrcpy, Status = ToolStatus.Available, Path = "/usr/bin/scrcpy", Version = ScrcpyVersionOverride },
        };
        public IReadOnlyList<DeviceSession> Sessions => sessions ?? [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged;
        public void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(devices));
        public Task<IReadOnlyList<DeviceSession>> GetRecentSessionsAsync(int limit = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult(Sessions);
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class StubMaintenanceService : IDeviceMaintenanceService
    {
        public bool? LastStayAwake { get; private set; }
        public DeveloperAnimationScale? LastAnimScale { get; private set; }
        public bool? LastLayoutBounds { get; private set; }
        public int DisplayResetCalls { get; private set; }
        public int RedetectCount { get; private set; }

        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default)
        {
            RedetectCount++;
            return Task.FromResult((MakeOp(), Result<IReadOnlyList<ToolInfo>>.Success([])));
        }
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<DeveloperQuickState>> GetDeveloperQuickStateAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<DeveloperQuickState>.Success(new DeveloperQuickState(true, "0.5x", false, "mResumedActivity=com.example/.Home", "1080x2400 @ 420 dpi")));
        public Task<(OperationRecord Record, Result Outcome)> SetStayAwakeAsync(string serial, bool stayAwake, CancellationToken cancellationToken = default)
        {
            LastStayAwake = stayAwake;
            return Task.FromResult((MakeOp(), Result.Success()));
        }
        public Task<(OperationRecord Record, Result Outcome)> SetAnimationScaleAsync(string serial, DeveloperAnimationScale scale, CancellationToken cancellationToken = default)
        {
            LastAnimScale = scale;
            return Task.FromResult((MakeOp(), Result.Success()));
        }
        public Task<(OperationRecord Record, Result Outcome)> SetLayoutBoundsAsync(string serial, bool enabled, CancellationToken cancellationToken = default)
        {
            LastLayoutBounds = enabled;
            return Task.FromResult((MakeOp(), Result.Success()));
        }
        public Task<(OperationRecord Record, Result Outcome)> ResetDisplayOverridesAsync(string serial, CancellationToken cancellationToken = default)
        {
            DisplayResetCalls++;
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        private readonly List<AdbPortForwardRule> _portRules = [];

        public Task<Result<IReadOnlyList<AdbPortForwardRule>>> ListPortForwardsAsync(string serial, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdbPortForwardRule>>.Success(_portRules.ToArray()));

        public Task<(OperationRecord Record, Result Outcome)> AddPortForwardAsync(
            string serial,
            AdbForwardDirection direction,
            int hostPort,
            int devicePort,
            bool allowAdvancedOperations = false,
            CancellationToken cancellationToken = default)
        {
            if (!allowAdvancedOperations)
            {
                return Task.FromResult((MakeOp(), Result.Failure(ErrorCode.PermissionDenied, "Requires Advanced Mode")));
            }

            _portRules.Add(new AdbPortForwardRule(direction, hostPort, devicePort, $"tcp:{hostPort}", $"tcp:{devicePort}"));
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> RemovePortForwardAsync(
            string serial,
            AdbPortForwardRule rule,
            bool allowAdvancedOperations = false,
            CancellationToken cancellationToken = default)
        {
            if (!allowAdvancedOperations)
            {
                return Task.FromResult((MakeOp(), Result.Failure(ErrorCode.PermissionDenied, "Requires Advanced Mode")));
            }

            _portRules.Remove(rule);
            return Task.FromResult((MakeOp(), Result.Success()));
        }

        public int? LastTcpIpPort { get; private set; }
        public int RevertUsbCalls { get; private set; }

        public Task<(OperationRecord Record, Result<string> Outcome)> EnableWirelessTcpIpAsync(string serial, int port = 5555, CancellationToken cancellationToken = default)
        {
            LastTcpIpPort = port;
            return Task.FromResult((MakeOp(), Result<string>.Success($"TCP/IP enabled on port {port}. Click 'Revert to USB (adb usb)' or reboot when done.")));
        }

        public Task<(OperationRecord Record, Result<string> Outcome)> RevertAdbToUsbAsync(string serial, CancellationToken cancellationToken = default)
        {
            RevertUsbCalls++;
            return Task.FromResult((MakeOp(), Result<string>.Success("Reverted to USB-only ADB mode (restarting in USB mode).")));
        }

        private static OperationRecord MakeOp() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Stub",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            State = OperationState.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private sealed class StubFleetExecutionService : IFleetExecutionService
    {
        private readonly List<UndoRecord> _records = [];
        public bool ThrowOnUndoQuery { get; set; }

        public Task<Result<FleetRunReport>> ExecuteProfileAsync(DeviceProfile profile, IReadOnlyList<AndroidDevice> targetDevices, bool maskSerialsInReport = false, CancellationToken cancellationToken = default)
        {
            var batchId = Guid.NewGuid();
            foreach (var d in targetDevices)
            {
                _records.Add(new UndoRecord
                {
                    Id = Guid.NewGuid(),
                    BatchId = batchId,
                    DeviceIdentity = DeviceIdentityHasher.Compute(d),
                    DeviceSerial = d.Serial,
                    ActionKind = UndoActionKind.DisablePackage,
                    Target = "com.miui.msa.global",
                    PreviousState = "Enabled",
                    AppliedState = "Disabled",
                    RecordedAt = DateTimeOffset.UtcNow,
                });
            }

            return Task.FromResult(Result<FleetRunReport>.Success(new FleetRunReport(
                batchId,
                profile.Name,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                targetDevices.Select(d => new FleetDeviceResult(d.Serial, SerialMasker.Mask(d.Serial), "id", d.DisplayName, true, 1, 0, 0, "1 applied", [])).ToArray())));
        }

        public Task<Result> RollbackUndoRecordAsync(Guid undoRecordId, CancellationToken cancellationToken = default)
        {
            var idx = _records.FindIndex(r => r.Id == undoRecordId);
            if (idx >= 0)
            {
                _records[idx] = _records[idx] with { RolledBackAt = DateTimeOffset.UtcNow };
            }

            return Task.FromResult(Result.Success());
        }

        public Task<IReadOnlyList<UndoRecord>> GetRecentUndoRecordsAsync(string? deviceIdentity = null, int limit = 100, CancellationToken cancellationToken = default)
        {
            if (ThrowOnUndoQuery)
            {
                throw new InvalidOperationException("Simulated SQLite read failure");
            }

            return Task.FromResult<IReadOnlyList<UndoRecord>>(_records.ToArray());
        }

        public string ExportReportJson(FleetRunReport report) => "{}";
    }

    private sealed class StubPlatformToolsDownloader(string dir) : IPlatformToolsDownloader
    {
        public int DownloadCallCount { get; private set; }
        public string InstallDirectory => Path.Combine(dir, "tools", "platform-tools");
        public Task<Result<PlatformToolsReleaseInfo>> FetchLatestManifestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<PlatformToolsReleaseInfo>.Success(new PlatformToolsReleaseInfo(
                "35.0.2",
                "https://dl.google.com/android/repository/platform-tools_r35.0.2-windows.zip",
                6_000_000,
                "abc123",
                "sha1")));

        public Task<Result<PlatformToolsInstallResult>> DownloadAndInstallAsync(
            bool androidSdkLicenseAccepted,
            PlatformToolsReleaseInfo? expectedManifest = null,
            string? explicitExpectedSha256Hex = null,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            DownloadCallCount++;
            return Task.FromResult(Result<PlatformToolsInstallResult>.Success(new PlatformToolsInstallResult(
                InstallDirectory,
                Path.Combine(InstallDirectory, "adb.exe"),
                Path.Combine(InstallDirectory, "fastboot.exe"),
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "35.0.2")));
        }
    }

    private sealed class StubPlatformService(string dir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Test";
        public string ApplicationDataDirectory => dir;
        public string? LegacyApplicationDataDirectory => null;
        public bool UsingLegacyEnvironmentOverride => false;
        public string LogDirectory => Path.Combine(dir, "logs");
        public string DatabasePath => Path.Combine(dir, "db.sqlite");
        public string SettingsPath => Path.Combine(dir, "settings.json");
        public string GetExecutableFileName(string baseName) => baseName + ".exe";
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }

    private sealed class StubOperationEngine : IOperationEngine
    {
        public IReadOnlyList<OperationRecord> Operations => [];
        public int PersistenceFailureCount => 0;
        public OperationPersistenceFailure? LastPersistenceFailure => null;
        public event EventHandler<OperationRecord>? OperationUpdated { add { } remove { } }
        public event EventHandler? HistoryCleared { add { } remove { } }
        public event EventHandler<OperationPersistenceFailure>? PersistenceFailed { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(OperationRecord Record, Result Outcome)> RunAsync(OperationDefinition definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<T> Outcome)> RunAsync<T>(OperationDefinition<T> definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public bool CancelOperation(Guid operationId) => false;
        public Task ClearHistoryAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubLogExportService(string dir) : ILogExportService
    {
        public string LogDirectory => Path.Combine(dir, "logs");
        public Task<int> ExportAsync(string destinationFile, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class StubPimSyncService : IPimSyncService
    {
        public int CallCount { get; private set; }
        public bool LastMaskSerialInOutput { get; private set; }

        public Task<Result<PimExportSummary>> ExportUsbPimBundleAsync(
            string serial,
            string destinationJsonPath,
            bool includeContacts = true,
            bool includeSms = true,
            bool includeCallLogs = true,
            bool maskSerialInOutput = false,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastMaskSerialInOutput = maskSerialInOutput;
            return Task.FromResult(Result<PimExportSummary>.Success(new PimExportSummary(
                destinationJsonPath,
                3,
                5,
                2,
                "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")));
        }
    }

    private sealed class StubBackupService : IBackupService
    {
        public IReadOnlyList<BackupSourceTarget> DefaultPresets => [];
        public Task<Result<IReadOnlyList<BackupRecord>>> ListBackupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<BackupRecord>>.Success([]));
        public Task<Result<BackupRecord>> CreateBackupAsync(string serial, string destinationRootDirectory, IReadOnlyList<string> remoteSourcePaths, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupVerificationResult>> VerifyBackupAsync(string backupIdOrPath, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupRestorePreview>> PreviewRestoreAsync(string serial, string backupId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupRestoreSummary>> RestoreBackupAsync(string serial, string backupId, IReadOnlyList<string> selectedRelativePaths, BackupRestoreConflictMode conflictMode, IProgress<BackupProgressInfo>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result<BackupRecord>> ImportExistingBackupAsync(string backupFolderPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Result> DeleteBackupAsync(string backupId, bool deleteFilesOnDisk, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
        {
            var validation = DroidForge.Application.Validators.SettingsValidator.Validate(updated);
            if (!validation.IsSuccess)
            {
                return Task.FromResult(validation);
            }

            Current = DroidForge.Application.Validators.SettingsValidator.Normalize(updated);
            SettingsChanged?.Invoke(this, Current);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class StubCompanionVerificationService : ICompanionVerificationService
    {
        public bool FailNext { get; set; }
        public Task<Result<CompanionVerificationResult>> InspectCompanionAsync(
            string serial,
            CompanionHelperProfile? profile,
            CancellationToken cancellationToken = default)
        {
            if (FailNext)
            {
                return Task.FromResult(Result<CompanionVerificationResult>.Failure(ErrorCode.CommandFailed, "Simulated inspection failure"));
            }

            return Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Verified,
                CompanionVerificationSource.DumpsysSignatures,
                "External Helper verified cryptographically.",
                ["Package: org.example.helper", "Observed SHA-256: verified"],
                InstalledVersionCode: 12,
                InstalledVersionName: "1.2.0",
                ObservedSignerSha256: profile?.ExpectedSignerSha256)));
        }
    }
}
