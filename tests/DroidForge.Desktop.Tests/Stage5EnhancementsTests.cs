using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using DroidForge.Application;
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
using DroidForge.Desktop.Views;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Logging;
using DroidForge.Modules;
using DroidForge.Platform.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DroidForge.Desktop.Tests;

[Collection("DesktopStaticUiState")]
public sealed class Stage5EnhancementsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeBinDir;

    public Stage5EnhancementsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-stage5-" + Guid.NewGuid().ToString("N"));
        _fakeBinDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(_fakeBinDir);
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "adb.exe" : "adb"), "mock");
        File.WriteAllText(Path.Combine(_fakeBinDir, OperatingSystem.IsWindows() ? "fastboot.exe" : "fastboot"), "mock");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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
    public async Task LogsHistoryViewModel_FiltersBySeverityAndQuery_AndTogglesVerboseDiagnostics()
    {
        var runner = new DummyProcessRunner();
        var levelController = new SerilogLogLevelController();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddSingleton<ILogLevelController>(levelController);
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddSingleton<IProcessRunner>(runner);
        services.AddDroidForgeDesktop();

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        var settingsService = sp.GetRequiredService<ISettingsService>();
        await settingsService.InitializeAsync();

        var buffer = sp.GetRequiredService<ILiveLogBuffer>();
        var vm = sp.GetRequiredService<LogsHistoryViewModel>();

        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Debug, "DfcpClient", "Frame hex 0x01"));
        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Information, "AdbClient", "Connected PIX9USB01"));
        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warning, "MirrorServer", "Audio degraded"));
        buffer.Append(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Error, "DfcpClient", "EOF during handshake"));

        Assert.Equal(4, vm.LiveLogs.Count);
        Assert.Equal("4 / 4", vm.LiveLogSummary);
        Assert.True(vm.HasFilteredLiveLogs);

        vm.SetLogSeverityFilterCommand.Execute("Error");
        Assert.True(vm.IsFilterError);
        var onlyErr = Assert.Single(vm.LiveLogs);
        Assert.Contains("EOF during handshake", onlyErr, StringComparison.Ordinal);

        vm.SetLogSeverityFilterCommand.Execute("Warning");
        Assert.Equal(2, vm.LiveLogs.Count);

        vm.SetLogSeverityFilterCommand.Execute("Debug");
        Assert.Single(vm.LiveLogs);

        vm.SetLogSeverityFilterCommand.Execute("All");
        vm.LiveLogSearchQuery = "DfcpClient";
        Assert.Equal(2, vm.LiveLogs.Count);
        Assert.Equal("2 / 4", vm.LiveLogSummary);

        vm.LiveLogSearchQuery = "NonExistentToken";
        Assert.Empty(vm.LiveLogs);
        Assert.False(vm.HasFilteredLiveLogs);

        // Live verbose diagnostics toggle updates controller & persists into AppSettings
        vm.IsVerboseDiagnosticsEnabled = true;
        await Task.Delay(50);
        Assert.True(levelController.IsVerboseEnabled);
        Assert.True(settingsService.Current.VerboseDiagnosticsLogging);
    }

    [AvaloniaFact]
    public async Task DeviceManagerViewModel_TracksMirrorTelemetry_PopoutWindowAndViewLogsOnError()
    {
        var mirror = new FakeCleanMirrorService();
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9MIR01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICleanMirrorService>(mirror);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();

        var workspace = sp.GetRequiredService<IWorkspaceContext>();
        var vm = sp.GetRequiredService<DeviceManagerViewModel>();

        // 1. Failing start surfaces mirror error banner & navigates to LogsAndHistory on View Logs click
        mirror.StartFailure = Result.Failure(ErrorCode.ConnectionRefused, "DFCP mirror handshake failed");
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.True(vm.HasEmbeddedMirrorError);
        Assert.Contains("DFCP mirror handshake failed", vm.EmbeddedMirrorErrorBannerText, StringComparison.Ordinal);

        vm.OpenLogsAndHistoryCommand.Execute(null);
        Assert.Equal(NavigationSectionId.LogsAndHistory, workspace.CurrentSection);

        // 2. Successful start clears error banner, emits frames -> updates telemetry HUD, supports Popout window
        mirror.StartFailure = null;
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.False(vm.HasEmbeddedMirrorError);
        Assert.True(vm.IsEmbeddedMirrorActive);

        mirror.EmitDummyFrame(onlineDevice.Serial, 1080, 2400, 12);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.HasEmbeddedMirrorTelemetry);
        Assert.Contains("1080×2400", vm.EmbeddedMirrorTelemetryText, StringComparison.Ordinal);
        Assert.Contains("H264", vm.EmbeddedMirrorTelemetryText, StringComparison.Ordinal);
        Assert.Contains("Frame #12", vm.EmbeddedMirrorTelemetryText, StringComparison.Ordinal);

        var popout = new MirrorPopoutWindow { DataContext = vm };
        popout.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsEmbeddedMirrorPoppedOut);
        Assert.False(vm.IsEmbeddedMirrorFullScreen);

        // Full screen toggle & restore keeps native taskbar & title bar visible (Maximized + SystemDecorations.Full)
        popout.SetFullScreen(true);
        Dispatcher.UIThread.RunJobs();
        Assert.True(popout.IsFullScreen);
        Assert.True(vm.IsEmbeddedMirrorFullScreen);
        Assert.Equal(Avalonia.Controls.WindowState.Maximized, popout.WindowState);
        Assert.Equal(Avalonia.Controls.SystemDecorations.Full, popout.SystemDecorations);
        Assert.False(popout.ExtendClientAreaToDecorationsHint);

        // Switch audio output live from PC Speakers -> Phone Speaker without closing popout/fullscreen window
        Assert.True(vm.MirrorAudioOutputToPc);
        Assert.True(mirror.LastStartOptions?.IncludeAudio);
        await vm.SetMirrorAudioOutputCommand.ExecuteAsync("phone");
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.MirrorAudioOutputToPc);
        Assert.True(vm.IsMirrorAudioOutputPhone);
        Assert.True(vm.ScrcpyDisableAudio);
        Assert.False(mirror.LastStartOptions?.IncludeAudio);
        Assert.True(vm.IsEmbeddedMirrorActive);
        Assert.True(vm.IsEmbeddedMirrorPoppedOut);
        Assert.True(vm.IsEmbeddedMirrorFullScreen);

        popout.SetFullScreen(false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(popout.IsFullScreen);
        Assert.False(vm.IsEmbeddedMirrorFullScreen);
        Assert.Equal(Avalonia.Controls.WindowState.Normal, popout.WindowState);
        Assert.Equal(Avalonia.Controls.SystemDecorations.Full, popout.SystemDecorations);

        popout.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsEmbeddedMirrorPoppedOut);
        Assert.False(vm.IsEmbeddedMirrorFullScreen);

        // 3. Abnormal termination sets error banner cleanly
        mirror.EmitSessionEnded("Mirror stream closed unexpectedly (exit code 2).");
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsEmbeddedMirrorActive);
        Assert.True(vm.HasEmbeddedMirrorError);
        Assert.False(vm.HasEmbeddedMirrorTelemetry);
    }

    [Fact]
    public void MirrorInputHelper_NormalizesClicksUsingUniformFittedBitmapRectInsteadOfLetterboxBars()
    {
        // Control bounds 850x460 displaying a 576x1280 portrait phone stream -> fitted image is 207x460 at offsetX=321.5
        var bounds = new Avalonia.Size(850, 460);
        var bmp = new Avalonia.PixelSize(576, 1280);

        // Center click maps to exact (0.5, 0.5)
        Assert.True(MirrorInputHelper.TryNormalizePointerPosition(bounds, bmp, new Avalonia.Point(425, 230), clampOutside: false, out var cx, out var cy));
        Assert.Equal(0.5, cx, 3);
        Assert.Equal(0.5, cy, 3);

        // Right edge of rendered phone image (offsetX + renderW = 321.5 + 207 = 528.5) maps to nx=1.0, not 0.62
        Assert.True(MirrorInputHelper.TryNormalizePointerPosition(bounds, bmp, new Avalonia.Point(528.5, 460), clampOutside: false, out var rx, out var ry));
        Assert.Equal(1.0, rx, 3);
        Assert.Equal(1.0, ry, 3);

        // Left letterbox bar is ignored on initial press (clampOutside=false), but clamped cleanly during drag/release
        Assert.False(MirrorInputHelper.TryNormalizePointerPosition(bounds, bmp, new Avalonia.Point(100, 230), clampOutside: false, out _, out _));
        Assert.True(MirrorInputHelper.TryNormalizePointerPosition(bounds, bmp, new Avalonia.Point(100, 230), clampOutside: true, out var dragX, out var dragY));
        Assert.Equal(0.0, dragX, 3);
        Assert.Equal(0.5, dragY, 3);
    }

    [AvaloniaFact]
    public async Task DeviceManagerViewModel_TouchControlUsesPhysicalDisplayResolutionAndAdaptsToLandscapeStream()
    {
        var mirror = new FakeCleanMirrorService();
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9TOUCH1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var runner = new WmSizeDummyProcessRunner("Physical size: 1080x2400");
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICleanMirrorService>(mirror);
        services.AddSingleton<IProcessRunner>(runner);

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();
        await sp.GetRequiredService<IDeviceMaintenanceService>().RedetectToolsAsync();

        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }

        // Portrait video stream is downscaled (576x1280), but touch message must carry true physical display size (1080x2400).
        mirror.EmitDummyFrame(onlineDevice.Serial, 576, 1280, 1);
        Dispatcher.UIThread.RunJobs();

        await vm.SendEmbeddedPointerAsync(MirrorTouchAction.Down, 0.5, 0.25, 1);
        var portraitMsg = Assert.IsType<MirrorTouchControlMessage>(Assert.Single(mirror.SentControls));
        Assert.Equal((ushort)1080, portraitMsg.ScreenWidth);
        Assert.Equal((ushort)2400, portraitMsg.ScreenHeight);
        Assert.Equal((ushort)32768, portraitMsg.NormalizedX);
        Assert.Equal((ushort)16384, portraitMsg.NormalizedY);

        // Landscape video stream (1280x576) flips target dimensions automatically to 2400x1080.
        mirror.EmitDummyFrame(onlineDevice.Serial, 1280, 576, 2);
        Dispatcher.UIThread.RunJobs();

        await vm.SendEmbeddedPointerAsync(MirrorTouchAction.Up, 1.0, 1.0, 0);
        Assert.Equal(2, mirror.SentControls.Count);
        var landscapeMsg = Assert.IsType<MirrorTouchControlMessage>(mirror.SentControls[1]);
        Assert.Equal((ushort)2400, landscapeMsg.ScreenWidth);
        Assert.Equal((ushort)1080, landscapeMsg.ScreenHeight);
    }

    [AvaloniaFact]
    public async Task StartEmbeddedMirror_AutoInstallsLatestCompanionApkBeforeStartingMirroring_WhenSameSignerOlderVersionIsInstalled()
    {
        var mirror = new FakeCleanMirrorService();
        var setup = new FakeUpgradeMirrorSetupService(@"C:\tools\DroidForgeCompanion-7.11.0-release.apk");
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9UPG01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICleanMirrorService>(mirror);
        services.AddSingleton<IEmbeddedMirrorSetupService>(setup);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();

        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(@"C:\tools\DroidForgeCompanion-7.11.0-release.apk", Assert.Single(setup.InstalledPaths));
        Assert.True(vm.IsEmbeddedMirrorActive);
    }

    [AvaloniaFact]
    public async Task EmbeddedMirror_SnapshotPngAndStreamRecording_SaveArtifactsAndTrackStatus()
    {
        var mirror = new FakeCleanMirrorService();
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9REC01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var saveFolder = Path.Combine(_tempDir, "captures");
        Directory.CreateDirectory(saveFolder);
        var picker = new Stage5SaveFilePicker(saveFolder);

        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICleanMirrorService>(mirror);
        services.AddSingleton<IHostFilePicker>(picker);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();

        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsEmbeddedMirrorActive);
        Assert.False(vm.CanCaptureMirrorSnapshot);
        Assert.True(vm.CanStartEmbeddedRecording);

        // Render a frame -> CanCaptureMirrorSnapshot becomes true and writes real PNG
        mirror.EmitDummyFrame("PIX9REC01", 64, 128, 1);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.CanCaptureMirrorSnapshot);

        await vm.CaptureMirrorSnapshotCommand.ExecuteAsync(null);
        Assert.NotNull(vm.LastCapturedArtifactPath);
        Assert.EndsWith(".png", vm.LastCapturedArtifactPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(vm.LastCapturedArtifactPath));
        var pngBytes = await File.ReadAllBytesAsync(vm.LastCapturedArtifactPath);
        Assert.True(pngBytes.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes[..8]);

        // Start & stop embedded stream recording
        await vm.StartEmbeddedRecordingCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsEmbeddedMirrorRecording);
        Assert.True(vm.CanStopEmbeddedRecording);
        Assert.Contains("REC •", vm.EmbeddedRecordingStatusText, StringComparison.Ordinal);

        await vm.StopEmbeddedRecordingCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsEmbeddedMirrorRecording);
        Assert.EndsWith(".mp4", vm.LastCapturedArtifactPath, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task CompanionBridge_SyncsClipboardBidirectionallyAndUpdatesTelemetryBadges()
    {
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9SYNC1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var session = new FakeCompanionBridgeSession { PhoneClipboardText = "OTP-482910" };
        var sessionService = new FixedCompanionSessionService(session);
        var clipboard = new InMemoryClipboardService { Text = "FromPC-Text" };

        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICompanionSessionService>(sessionService);
        services.AddSingleton<IClipboardService>(clipboard);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();

        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        Assert.True(vm.HasCompanionBridge);
        Assert.True(vm.CanUseCompanionBridgeActions);

        await vm.RefreshCompanionTelemetryCommand.ExecuteAsync(null);
        Assert.Contains("91%", vm.CompanionBatteryBadge, StringComparison.Ordinal);
        Assert.Contains("Moderate", vm.CompanionThermalBadge, StringComparison.Ordinal);
        Assert.Contains("Unrestricted", vm.CompanionTelemetrySummary, StringComparison.Ordinal);

        await vm.PullPhoneClipboardToPcCommand.ExecuteAsync(null);
        Assert.Equal("OTP-482910", clipboard.Text);
        Assert.Contains("OTP-482910", vm.CompanionClipboardPreview, StringComparison.Ordinal);

        clipboard.Text = "SyncBackToPhone-123";
        await vm.PushPcClipboardToPhoneCommand.ExecuteAsync(null);
        Assert.Equal("SyncBackToPhone-123", session.PhoneClipboardText);
    }

    [AvaloniaFact]
    public void MirrorInputHelper_RoutesArabicTextInputAndShiftEnterVsEnterProperly()
    {
        var mirror = new FakeCleanMirrorService();
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9KEY01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICleanMirrorService>(mirror);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        vm.IsEmbeddedMirrorActive = true;
        vm.EmbeddedMirrorInputText = "draft in box";
        var host = new Avalonia.Controls.Border { Focusable = true };

        // Enter alone -> KEYCODE_ENTER with metaState = 0
        var enterArgs = new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.Enter, KeyModifiers = Avalonia.Input.KeyModifiers.None };
        Assert.True(MirrorInputHelper.HandleKeyEvent(host, vm, MirrorKeyAction.Down, enterArgs));

        // Shift + Enter -> KEYCODE_ENTER with META_SHIFT_ON | META_SHIFT_LEFT_ON (0x41)
        var shiftEnterArgs = new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.Enter, KeyModifiers = Avalonia.Input.KeyModifiers.Shift };
        Assert.True(MirrorInputHelper.HandleKeyEvent(host, vm, MirrorKeyAction.Down, shiftEnterArgs));

        // Plain printable keys & AltGr defer to OS keyboard layout / TextInput instead of emitting raw US ASCII keycodes
        var plainA = new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.A, KeyModifiers = Avalonia.Input.KeyModifiers.None };
        Assert.False(MirrorInputHelper.HandleKeyEvent(host, vm, MirrorKeyAction.Down, plainA));

        var altGrAt = new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.D2, KeyModifiers = Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt };
        Assert.False(MirrorInputHelper.HandleKeyEvent(host, vm, MirrorKeyAction.Down, altGrAt));

        // Ctrl+V shortcut is forwarded as Android KeyEvent
        var ctrlV = new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.V, KeyModifiers = Avalonia.Input.KeyModifiers.Control };
        Assert.True(MirrorInputHelper.HandleKeyEvent(host, vm, MirrorKeyAction.Down, ctrlV));

        // TextInput forwards Arabic text directly and ignores Enter control noise
        var crNoise = new Avalonia.Input.TextInputEventArgs { Text = "\r\n" };
        Assert.False(MirrorInputHelper.HandleTextInput(vm, crNoise));

        var arabicInput = new Avalonia.Input.TextInputEventArgs { Text = "مرحبا؟" };
        Assert.True(MirrorInputHelper.HandleTextInput(vm, arabicInput));
        Assert.Equal("draft in box", vm.EmbeddedMirrorInputText);

        Assert.Equal(4, mirror.SentControls.Count);
        var msg0 = Assert.IsType<MirrorKeyControlMessage>(mirror.SentControls[0]);
        Assert.Equal(66, msg0.AndroidKeyCode);
        Assert.Equal(0, msg0.MetaState);

        var msg1 = Assert.IsType<MirrorKeyControlMessage>(mirror.SentControls[1]);
        Assert.Equal(66, msg1.AndroidKeyCode);
        Assert.Equal(0x41, msg1.MetaState);

        var msg2 = Assert.IsType<MirrorKeyControlMessage>(mirror.SentControls[2]);
        Assert.Equal(50, msg2.AndroidKeyCode);
        Assert.Equal(0x3000, msg2.MetaState);

        var msg3 = Assert.IsType<MirrorTextControlMessage>(mirror.SentControls[3]);
        Assert.Equal("مرحبا؟", msg3.Text);
    }

    [AvaloniaFact]
    public async Task MainWindowViewModel_ShowsAnimatedBusyOverlayAcrossNestedTasksAndYieldsDuringConfirmation()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IOperationEngine>().InitializeAsync();

        var workspace = sp.GetRequiredService<IWorkspaceContext>();
        var confirmSvc = sp.GetRequiredService<Dialogs.ModalConfirmationService>();
        var mainVm = sp.GetRequiredService<MainWindowViewModel>();
        var mainWindow = new MainWindow { DataContext = mainVm };
        mainWindow.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.False(mainVm.HasActiveBusyOperation);
        Assert.False(mainVm.ShowBusyOverlay);
        Assert.True(mainVm.IsShellInteractive);

        using (var outer = workspace.BeginBusyOperation("Starting Embedded Mirroring", "Checking prerequisites..."))
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainVm.HasActiveBusyOperation);
            Assert.True(mainVm.ShowBusyOverlay);
            Assert.False(mainVm.IsShellInteractive);
            Assert.Equal("Starting Embedded Mirroring", mainVm.BusyDialogTitle);
            Assert.Equal("Checking prerequisites...", mainVm.BusyDialogDetail);
            Assert.False(mainVm.HasDeterminateBusyProgress);

            outer.ReportProgress("Downloading package...", 45);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Downloading package...", mainVm.BusyDialogDetail);
            Assert.True(mainVm.HasDeterminateBusyProgress);
            Assert.Equal("45%", mainVm.BusyProgressPercentText);

            // Nested inner scope temporarily takes precedence, then restores outer on dispose
            using (var inner = workspace.BeginBusyOperation("Installing DroidForge Companion", "Pushing APK via ADB..."))
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Installing DroidForge Companion", mainVm.BusyDialogTitle);
                Assert.Equal("Pushing APK via ADB...", mainVm.BusyDialogDetail);
            }

            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Starting Embedded Mirroring", mainVm.BusyDialogTitle);

            // Active confirmation prompt yields busy overlay cleanly so prompt stays interactive on top
            var confirmTask = confirmSvc.ConfirmAsync(new ConfirmationRequest
            {
                Title = "Confirm Action",
                Message = "Proceed?",
            });
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainVm.HasActiveConfirmation);
            Assert.False(mainVm.ShowBusyOverlay);

            mainVm.ActiveConfirmation!.ConfirmCommand.Execute(null);
            Assert.True(await confirmTask);
            Dispatcher.UIThread.RunJobs();
            Assert.False(mainVm.HasActiveConfirmation);
            Assert.True(mainVm.ShowBusyOverlay);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.False(mainVm.HasActiveBusyOperation);
        Assert.False(mainVm.ShowBusyOverlay);
        Assert.True(mainVm.IsShellInteractive);
        mainWindow.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task DeviceManagerViewModel_SmoothScrollEmitsInterpolatedMoveSteps_AndTryExtractProgressPercentWorks()
    {
        var mirror = new FakeCleanMirrorService();
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9SCRL1",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<ICleanMirrorService>(mirror);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        vm.IsEmbeddedMirrorActive = true;

        await vm.SendEmbeddedScrollGestureAsync(0.5, 0.5, 1.0);
        Assert.Equal(6, mirror.SentControls.Count); // 1 Down + 4 interpolated Move + 1 Up
        Assert.Equal(MirrorTouchAction.Down, Assert.IsType<MirrorTouchControlMessage>(mirror.SentControls[0]).Action);
        for (var i = 1; i <= 4; i++)
        {
            Assert.Equal(MirrorTouchAction.Move, Assert.IsType<MirrorTouchControlMessage>(mirror.SentControls[i]).Action);
        }

        Assert.Equal(MirrorTouchAction.Up, Assert.IsType<MirrorTouchControlMessage>(mirror.SentControls[5]).Action);

        Assert.True(WorkspaceContext.TryExtractProgressPercent("Downloading LGPL FFmpeg 7.1... 48% (24.0 / 50.0 MB)", out var pct));
        Assert.Equal(48.0, pct, 1);
        Assert.True(WorkspaceContext.TryExtractProgressPercent("Verifying SHA-256 checksum... 96%", out var pct2));
        Assert.Equal(96.0, pct2, 1);
        Assert.False(WorkspaceContext.TryExtractProgressPercent("Checking status...", out _));
    }

    [AvaloniaFact]
    public async Task DeviceManagerViewModel_MirrorDropRoutesApksToInstallAndFilesToUploadQueue()
    {
        var apkFile = Path.Combine(_tempDir, "sample.apk");
        var mediaFile = Path.Combine(_tempDir, "photo.jpg");
        File.WriteAllBytes(apkFile, [0x50, 0x4B, 0x03, 0x04]);
        File.WriteAllText(mediaFile, "image-data");

        var appMgr = new FakeDropAppManagerService();
        var transferQueue = new FakeDropTransferQueueService();
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9DRP01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(onlineDevice);
        var confirm = new AutoApproveDropConfirmation();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddDroidForgeApplication();
        services.AddDroidForgeInfrastructure(new TestPlatformService(_tempDir, _fakeBinDir));
        services.AddDroidForgeDesktop();
        services.AddSingleton<IDeviceRegistry>(registry);
        services.AddSingleton<IConfirmationService>(confirm);
        services.AddSingleton<IAppManagerService>(appMgr);
        services.AddSingleton<ITransferQueueService>(transferQueue);
        services.AddSingleton<IProcessRunner>(new DummyProcessRunner());

        using var sp = services.BuildServiceProvider();
        var vm = sp.GetRequiredService<DeviceManagerViewModel>();
        await vm.HandleMirrorFileDropAsync([apkFile, mediaFile]);

        Assert.Equal(1, confirm.CallCount);
        Assert.Equal(apkFile, Assert.Single(appMgr.InstalledPaths));
        var uploaded = Assert.Single(transferQueue.UploadedFiles);
        Assert.Equal(mediaFile, uploaded.HostFile);
        Assert.Equal("/sdcard/Download", uploaded.RemoteDir);
        Assert.True(transferQueue.Started);
    }

    private sealed class AutoApproveDropConfirmation : IConfirmationService
    {
        public int CallCount { get; private set; }
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeDropAppManagerService : IAppManagerService
    {
        public List<string> InstalledPaths { get; } = [];
        public Task<Result<IReadOnlyList<AndroidPackageSummary>>> ListPackagesAsync(string serial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<AndroidPackageDetails>> GetPackageDetailsAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> InstallApksAsync(string serial, IReadOnlyList<string> localApkPaths, ApkInstallOptions? options = null, CancellationToken cancellationToken = default)
        {
            InstalledPaths.AddRange(localApkPaths);
            return Task.FromResult((new OperationRecord
            {
                Id = Guid.NewGuid(),
                Name = "Install",
                Category = OperationCategory.Applications,
                Risk = RiskLevel.Low,
                DeviceSerial = serial,
                State = OperationState.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
            }, Result<string>.Success("Installed")));
        }
        public Task<(OperationRecord Record, Result Outcome)> UninstallPackageAsync(string serial, AndroidPackageSummary package, bool keepData = false, bool allowSystemUserUninstall = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> SetPackageEnabledAsync(string serial, AndroidPackageSummary package, bool enabled, bool allowSystemModification = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> ForceStopPackageAsync(string serial, AndroidPackageName packageName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ExportApkAsync(string serial, AndroidPackageSummary package, string hostDestinationDirectory, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeDropTransferQueueService : ITransferQueueService
    {
        public List<(string HostFile, string RemoteDir)> UploadedFiles { get; } = [];
        public bool Started { get; private set; }
        public IReadOnlyList<TransferJob> Jobs => [];
        public event EventHandler<TransferJob>? JobUpdated { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void StartQueuedJobs() => Started = true;
        public Task<Result<TransferJob>> EnqueueDownloadAsync(string serial, RemotePath remoteSource, string hostDestinationDirectory, string? hostFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, string? expectedSha256 = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<TransferJob>> EnqueueUploadAsync(string serial, string hostSourceFile, RemotePath remoteDestinationDirectory, string? remoteFileNameOverride = null, TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip, CancellationToken cancellationToken = default)
        {
            UploadedFiles.Add((hostSourceFile, remoteDestinationDirectory.Value));
            return Task.FromResult(Result<TransferJob>.Success(new TransferJob
            {
                Id = Guid.NewGuid(),
                DeviceSerial = serial,
                Direction = TransferDirection.Upload,
                SourcePath = hostSourceFile,
                DestinationPath = $"{remoteDestinationDirectory.Value}/{Path.GetFileName(hostSourceFile)}",
                State = TransferJobState.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
            }));
        }
        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult<TransferJob?>(null);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeUpgradeMirrorSetupService(string apkPath) : IEmbeddedMirrorSetupService
    {
        private static readonly string Sha = new('B', 64);
        public List<string> InstalledPaths { get; } = [];

        public Task<Result<EmbeddedMirrorPreflightResult>> InspectPrerequisitesAsync(string serial, CancellationToken cancellationToken = default)
        {
            var status = new CompanionVerificationResult(
                CompanionVerificationState.Verified,
                CompanionVerificationSource.DumpsysSignatures,
                "Verified",
                [],
                InstalledVersionCode: 3,
                InstalledVersionName: "4.0.0",
                ObservedSignerSha256: Sha);
            var candidate = new CompanionApkCandidate(apkPath, true, "Packaged Tools Companion Folder");
            var details = new LocalApkInspection
            {
                SourcePaths = [apkPath],
                Kind = LocalApkPackageKind.SingleApk,
                DisplayTitle = "DroidForge Companion",
                PackageName = CompanionProtocolConstants.DefaultCompanionPackageId,
                VersionCode = 71100,
                VersionName = "7.11.0",
                Signing = new LocalApkSigningSummary("APK Sig v2", "CN=DroidForge", "CN=DroidForge", Sha, null, null),
            };

            return Task.FromResult(Result<EmbeddedMirrorPreflightResult>.Success(new EmbeddedMirrorPreflightResult(
                EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk,
                true,
                new FfmpegStatusInfo(true, "ffmpeg", "Ready"),
                status,
                candidate,
                details,
                null,
                "Update available")));
        }

        public Task<Result<CompanionVerificationResult>> InstallAndPinCompanionAsync(string serial, string localApkPath, CancellationToken cancellationToken = default)
        {
            InstalledPaths.Add(localApkPath);
            return Task.FromResult(Result<CompanionVerificationResult>.Success(new CompanionVerificationResult(
                CompanionVerificationState.Verified,
                CompanionVerificationSource.DumpsysSignatures,
                "Updated",
                [],
                InstalledVersionCode: 71100,
                InstalledVersionName: "7.11.0",
                ObservedSignerSha256: Sha)));
        }

        public Task<Result<CompanionVerificationResult>> PinInstalledCompanionAsync(string serial, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [AvaloniaFact]
    public async Task TransferQueueViewModel_GroupsTransfersByDestinationFolder_AndTracksAggregateBatchProgress()
    {
        var now = DateTimeOffset.UtcNow;
        var destDirA = Path.Combine(_tempDir, ".AME");
        var destDirB = Path.Combine(_tempDir, "DCIM");
        var job1 = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = "PIX9TRN01",
            Direction = TransferDirection.Download,
            SourcePath = "/sdcard/.AME/alpha.bin",
            DestinationPath = Path.Combine(destDirA, "alpha.bin"),
            TotalBytes = 1000,
            TransferredBytes = 1000,
            State = TransferJobState.Completed,
            CreatedAt = now.AddSeconds(-10),
            CompletedAt = now.AddSeconds(-5),
        };
        var job2 = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = "PIX9TRN01",
            Direction = TransferDirection.Download,
            SourcePath = "/sdcard/.AME/beta.bin",
            DestinationPath = Path.Combine(destDirA, "beta.bin"),
            TotalBytes = 1000,
            TransferredBytes = 500,
            State = TransferJobState.Running,
            CreatedAt = now.AddSeconds(-8),
            UpdatedAt = now,
        };
        var job3 = new TransferJob
        {
            Id = Guid.NewGuid(),
            DeviceSerial = "PIX9TRN01",
            Direction = TransferDirection.Download,
            SourcePath = "/sdcard/DCIM/photo.jpg",
            DestinationPath = Path.Combine(destDirB, "photo.jpg"),
            TotalBytes = 2000,
            TransferredBytes = 0,
            State = TransferJobState.Failed,
            ErrorMessage = "Simulated failure",
            CreatedAt = now.AddSeconds(-6),
            UpdatedAt = now.AddSeconds(-4),
        };

        var fakeService = new FakeTransferQueueService([job1, job2, job3]);
        var device = new AndroidDevice
        {
            Serial = "PIX9TRN01",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
            RawState = "device",
        };
        var registry = new SingleOnlineRegistry(device);
        var workspace = new WorkspaceContext();
        var dispatcher = new AvaloniaUiDispatcher();

        using var vm = new TransferQueueViewModel(fakeService, registry, workspace, dispatcher);

        Assert.True(vm.GroupByDestinationFolder);
        Assert.True(vm.ShowGroupedJobs);
        Assert.False(vm.ShowFlatJobs);
        Assert.Equal(2, vm.VisibleGroups.Count);

        var ameGroup = Assert.Single(vm.VisibleGroups, g => g.FolderName == ".AME");
        Assert.Equal(2, ameGroup.ItemsCount);
        Assert.True(ameGroup.IsExpanded);
        Assert.True(ameGroup.HasDeterminateProgress);
        Assert.Equal(75.0, ameGroup.AggregateProgressValue, 1);
        Assert.Contains("1/2 done", ameGroup.ProgressSummaryText, StringComparison.Ordinal);
        Assert.True(ameGroup.CanCancelBatch);

        // Collapse state is preserved across byte-progress ticks and toggle commands
        ameGroup.ToggleExpandedCommand.Execute(null);
        Assert.False(ameGroup.IsExpanded);

        fakeService.EmitUpdate(job2 with { TransferredBytes = 800, UpdatedAt = now.AddSeconds(1) });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(90.0, ameGroup.AggregateProgressValue, 1);
        Assert.False(ameGroup.IsExpanded);

        // Batch cancel cancels active jobs inside the batch, and batch retry retries failed jobs in DCIM
        await ameGroup.CancelBatchCommand.ExecuteAsync(null);
        Assert.Contains(job2.Id, fakeService.CancelledIds);

        var dcimGroup = Assert.Single(vm.VisibleGroups, g => g.FolderName == "DCIM");
        Assert.True(dcimGroup.CanRetryBatch);
        await dcimGroup.RetryBatchCommand.ExecuteAsync(null);
        Assert.Contains(job3.Id, fakeService.RetriedIds);

        // Toggle flat vs grouped cleanly switches view visibility flags
        vm.GroupByDestinationFolder = false;
        Assert.False(vm.ShowGroupedJobs);
        Assert.True(vm.ShowFlatJobs);
    }

    private sealed class FakeTransferQueueService(IReadOnlyList<TransferJob> initialJobs) : ITransferQueueService
    {
        private readonly List<TransferJob> _jobs = [.. initialJobs];
        public List<Guid> CancelledIds { get; } = [];
        public List<Guid> RetriedIds { get; } = [];
        public IReadOnlyList<TransferJob> Jobs => _jobs;
        public event EventHandler<TransferJob>? JobUpdated;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void StartQueuedJobs() { }

        public Task<Result<TransferJob>> EnqueueDownloadAsync(
            string serial,
            RemotePath remoteSource,
            string hostDestinationDirectory,
            string? hostFileNameOverride = null,
            TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
            string? expectedSha256 = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<TransferJob>> EnqueueUploadAsync(
            string serial,
            string hostSourceFile,
            RemotePath remoteDestinationDirectory,
            string? remoteFileNameOverride = null,
            TransferConflictPolicy conflictPolicy = TransferConflictPolicy.Skip,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CancelJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            CancelledIds.Add(jobId);
            return Task.FromResult(true);
        }

        public Task<Result<TransferJob>> RetryJobAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            RetriedIds.Add(jobId);
            var existing = _jobs.First(j => j.Id == jobId);
            var retried = existing with { State = TransferJobState.Queued, ErrorMessage = null };
            EmitUpdate(retried);
            return Task.FromResult(Result<TransferJob>.Success(retried));
        }

        public Task<int> ClearTerminalJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<TransferJob?> WaitForJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.FromResult<TransferJob?>(null);

        public void EmitUpdate(TransferJob updated)
        {
            var idx = _jobs.FindIndex(j => j.Id == updated.Id);
            if (idx >= 0) _jobs[idx] = updated;
            else _jobs.Add(updated);
            JobUpdated?.Invoke(this, updated);
        }

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SingleOnlineRegistry(AndroidDevice device) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices { get; } = [device];
        public AndroidDevice? SelectedDevice => device;
        public ConnectionState ConnectionState { get; } = new()
        {
            AdbTool = new ToolInfo { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "adb", Version = "35.0.2" },
            FastbootTool = ToolInfo.NotChecked(ToolKind.Fastboot),
        };
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public void InvalidateCache(string? serial = null) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeCleanMirrorService : ICleanMirrorService
    {
        public Result? StartFailure { get; set; }
        public CleanMirrorStartOptions? LastStartOptions { get; private set; }
        public List<MirrorControlMessage> SentControls { get; } = [];
        public bool IsActive { get; private set; }
        public string? ActiveDeviceSerial { get; private set; }
        public MirrorAudioStatus AudioStatus { get; } = new(MirrorAudioState.Disabled, false, false, 1.0f, "Audio idle");
        public bool IsAudioMuted { get; private set; }
        public float AudioVolume { get; private set; } = 1.0f;
        public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived;
        public event EventHandler<string>? SessionEnded;
        public event EventHandler<MirrorAudioStatus>? AudioStatusChanged;
        public event EventHandler<MirrorRecordingStatus>? RecordingStatusChanged;
        public bool IsRecording { get; private set; }
        public string? ActiveRecordingPath { get; private set; }

        public Task<Result<string>> StartRecordingAsync(string outputFilePath, CancellationToken cancellationToken = default)
        {
            IsRecording = true;
            ActiveRecordingPath = outputFilePath;
            RecordingStatusChanged?.Invoke(this, new MirrorRecordingStatus(MirrorRecordingState.Recording, outputFilePath, 0, 0, $"REC • {Path.GetFileName(outputFilePath)}"));
            return Task.FromResult(Result<string>.Success(outputFilePath));
        }

        public Task<Result<MirrorRecordingResult>> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            var path = ActiveRecordingPath ?? string.Empty;
            IsRecording = false;
            ActiveRecordingPath = null;
            var res = new MirrorRecordingResult(path, 2048, 12);
            RecordingStatusChanged?.Invoke(this, new MirrorRecordingStatus(MirrorRecordingState.Stopped, path, res.FileSizeBytes, res.PacketsWritten, "Saved"));
            return Task.FromResult(Result<MirrorRecordingResult>.Success(res));
        }

        public FfmpegStatusInfo GetFfmpegStatus() =>
            new(true, "ffmpeg", "Test FFmpeg");

        public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(bool lgplLicenseAccepted, FfmpegReleaseDescriptor release, IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(GetFfmpegStatus()));

        public Task<Result> StartAsync(string serial, CleanMirrorStartOptions? options = null, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default)
        {
            if (StartFailure is { } err)
            {
                return Task.FromResult(err);
            }

            LastStartOptions = options;
            IsActive = true;
            ActiveDeviceSerial = serial;
            return Task.FromResult(Result.Success());
        }

        public void EmitDummyFrame(string serial, int width, int height, long seq)
        {
            var stride = width * 4;
            var pixels = new byte[stride * height];
            FrameReceived?.Invoke(this, new CleanMirrorFrameEventArgs(serial, new DecodedVideoFrame(width, height, stride, pixels), seq));
        }

        public void EmitSessionEnded(string reason)
        {
            IsActive = false;
            ActiveDeviceSerial = null;
            SessionEnded?.Invoke(this, reason);
        }

        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default)
        {
            SentControls.Add(message);
            return Task.FromResult(Result.Success());
        }

        public void SetAudioMuted(bool muted) => IsAudioMuted = muted;
        public void SetAudioVolume(float volume)
        {
            AudioVolume = volume;
            AudioStatusChanged?.Invoke(this, AudioStatus with { Volume = volume });
        }

        public Task StopAsync()
        {
            var prevSerial = ActiveDeviceSerial;
            IsActive = false;
            ActiveDeviceSerial = null;
            if (prevSerial is not null)
            {
                SessionEnded?.Invoke(this, $"Ended clean-room mirroring for {prevSerial}.");
            }

            return Task.CompletedTask;
        }

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = string.Empty });
    }

    private sealed class WmSizeDummyProcessRunner(string wmSizeOutput) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var args = string.Join(' ', request.Arguments);
            var stdout = args.Equals("version", StringComparison.Ordinal)
                ? "Android Debug Bridge version 1.0.41\nVersion 35.0.2"
                : args.Contains("wm size", StringComparison.Ordinal)
                    ? wmSizeOutput
                    : string.Empty;
            return Task.FromResult(new ProcessResult { ExitCode = 0, StandardOutput = stdout });
        }
    }

    private sealed class TestPlatformService(string dataDir, string binDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Stage5 Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");
        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) =>
            [new ToolSearchLocation(binDir, ToolSource.SystemPath)];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => ["Check cable"];
        public IReadOnlyList<string> GetKnownLimitations() => ["Polling mode"];
    }

    private sealed class Stage5SaveFilePicker(string folder) : IHostFilePicker
    {
        public Task<string?> PickDestinationFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(folder);
        public Task<IReadOnlyList<string>> PickFilesForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickFileForUploadAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, string filterLabel, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(Path.Combine(folder, suggestedFileName));
    }

    private sealed class InMemoryClipboardService : IClipboardService
    {
        public string? Text { get; set; }
        public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            Text = text;
            return Task.FromResult(true);
        }
        public Task<string?> GetTextAsync(CancellationToken cancellationToken = default) => Task.FromResult(Text);
    }

    private sealed class FixedCompanionSessionService(ICompanionSession session) : ICompanionSessionService
    {
        public Task<Result<ICompanionSession>> OpenVerifiedSessionAsync(string serial, CompanionHelperProfile? profileOverride = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<ICompanionSession>.Success(session));
    }

    private sealed class FakeCompanionBridgeSession : ICompanionSession
    {
        public string PhoneClipboardText { get; set; } = string.Empty;
        public DeviceSerial DeviceSerial { get; } = DeviceSerial.Create("PIX9SYNC1");
        public int LocalForwardPort => 55501;
        public Task<Result<long>> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<long>.Success(1));
        public Task<Result<CompanionCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimContactEntry>>> ExportContactsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimCallLogEntry>>> ExportCallLogsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<PimSmsEntry>>> ExportSmsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CompanionBackupRoot>>> GetBackupRootsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<long>> StreamBackupFileAsync(string remotePath, Stream destination, IProgress<long>? bytesProgress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<CompanionDeviceTelemetry>> GetTelemetryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionDeviceTelemetry>.Success(new CompanionDeviceTelemetry(
                91, 33.2, 4210, "Charging", "USB", 2, "Moderate", 16L * 1024 * 1024 * 1024, 64L * 1024 * 1024 * 1024, true, true, 1_760_000_000_000L)));
        public Task<Result<CompanionClipboardSnapshot>> GetClipboardAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<CompanionClipboardSnapshot>.Success(new CompanionClipboardSnapshot(PhoneClipboardText, PhoneClipboardText.Length > 0, 1_760_000_000_000L)));
        public Task<Result> SetClipboardAsync(string text, CancellationToken cancellationToken = default)
        {
            PhoneClipboardText = text;
            return Task.FromResult(Result.Success());
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
