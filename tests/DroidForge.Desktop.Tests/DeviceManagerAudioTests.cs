using DroidForge.Application;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Protocols;
using DroidForge.Core.Results;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Desktop.ViewModels;
using DroidForge.Infrastructure;
using DroidForge.Infrastructure.Mirror;
using DroidForge.Platform.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Xunit;

namespace DroidForge.Desktop.Tests;

public sealed class DeviceManagerAudioTests : IDisposable
{
    private readonly string _tempDir;

    public DeviceManagerAudioTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "droidforge-audio-tests-" + Guid.NewGuid().ToString("N"));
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
    public async Task DependencyInjection_ResolvesAudioDecoderSinkFactoriesAndCleanMirrorService_WithoutMutatingSerilog()
    {
        var originalLogger = Log.Logger;

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddDroidForgeInfrastructure(new IsolatedPlatformService(_tempDir));
        services.AddDroidForgeApplication();
        services.AddDroidForgeDesktop(new ImmediateDispatcher());

        await using var provider = services.BuildServiceProvider();

        var audioDecoderFactory = provider.GetRequiredService<IMirrorAudioDecoderFactory>();
        var audioSinkFactory = provider.GetRequiredService<IMirrorAudioSinkFactory>();
        var cleanMirrorService = provider.GetRequiredService<ICleanMirrorService>();

        Assert.IsType<FfmpegPipeAudioDecoderFactory>(audioDecoderFactory);
        Assert.IsType<MirrorAudioSinkFactory>(audioSinkFactory);
        Assert.IsType<CleanMirrorService>(cleanMirrorService);
        Assert.Same(originalLogger, Log.Logger);
    }

    [Fact]
    public async Task DeviceManagerViewModel_AudioWiring_SynchronizesMuteVolumeOptionsAndStatus()
    {
        using var vm = CreateDeviceManagerViewModel(out var mirrorService);

        Assert.False(vm.IsEmbeddedAudioActive);
        Assert.False(vm.IsEmbeddedAudioMuted);
        Assert.Equal(100.0, vm.EmbeddedAudioVolume);
        Assert.Equal("Audio: Ready (Android 10+ opt-in)", vm.EmbeddedAudioStatusText);
        Assert.False(vm.ToggleEmbeddedAudioMuteCommand.CanExecute(null));

        // Disabling audio propagates IncludeAudio = false into CleanMirrorStartOptions
        vm.ScrcpyDisableAudio = true;
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.True(vm.IsEmbeddedMirrorActive);
        Assert.False(mirrorService.LastOptions?.IncludeAudio);
        Assert.True(vm.ToggleEmbeddedAudioMuteCommand.CanExecute(null));

        await vm.StopEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.False(vm.IsEmbeddedMirrorActive);
        Assert.False(vm.ToggleEmbeddedAudioMuteCommand.CanExecute(null));
        Assert.Equal("Audio: Disabled (--no-audio)", vm.EmbeddedAudioStatusText);

        // Re-enable audio, preset mute + 40% volume, start mirror -> pushed before StartAsync
        vm.ScrcpyDisableAudio = false;
        vm.IsEmbeddedAudioMuted = true;
        vm.EmbeddedAudioVolume = 40.0;
        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.True(mirrorService.LastOptions?.IncludeAudio);
        Assert.True(mirrorService.IsAudioMuted);
        Assert.Equal(0.4f, mirrorService.AudioVolume, 3);

        // Toggle command updates service mute state cleanly
        vm.ToggleEmbeddedAudioMuteCommand.Execute(null);
        Assert.False(vm.IsEmbeddedAudioMuted);
        Assert.False(mirrorService.IsAudioMuted);

        // Live volume updates scale to [0.0f, 1.0f]
        vm.EmbeddedAudioVolume = 75.0;
        Assert.Equal(0.75f, mirrorService.AudioVolume, 3);

        // AudioStatusChanged from service updates ViewModel without re-triggering SetAudioMuted
        var muteCallsBeforeStatusEvent = mirrorService.SetAudioMutedCallCount;
        mirrorService.EmitAudioStatus(
            new MirrorAudioStatus(
                MirrorAudioState.Active,
                IsAudioActive: true,
                IsMuted: true,
                Volume: 0.75f,
                Description: "Audio muted (Test Sink)",
                SinkMechanism: "Test Sink"));

        Assert.True(vm.IsEmbeddedAudioActive);
        Assert.True(vm.IsEmbeddedAudioMuted);
        Assert.Equal("Audio muted (Test Sink)", vm.EmbeddedAudioStatusText);
        Assert.Equal(muteCallsBeforeStatusEvent, mirrorService.SetAudioMutedCallCount);

        mirrorService.EmitAudioStatus(
            new MirrorAudioStatus(
                MirrorAudioState.Unavailable,
                IsAudioActive: false,
                IsMuted: true,
                Volume: 0.75f,
                Description: "CAPTURE_AUDIO_OUTPUT denied"));

        Assert.False(vm.IsEmbeddedAudioActive);
        Assert.Equal("CAPTURE_AUDIO_OUTPUT denied", vm.EmbeddedAudioStatusText);

        await vm.StopEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.False(vm.IsEmbeddedAudioActive);
        Assert.Equal("Audio: Ready (Android 10+ opt-in)", vm.EmbeddedAudioStatusText);
    }

    [Fact]
    public async Task DeviceManagerViewModel_AudioGuardrails_PreservesLiveStatusOnDisableToggleAndClampsOutOfRangeVolume()
    {
        using var vm = CreateDeviceManagerViewModel(out var mirrorService);

        await vm.StartEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.True(vm.IsEmbeddedMirrorActive);

        mirrorService.EmitAudioStatus(
            new MirrorAudioStatus(
                MirrorAudioState.Active,
                IsAudioActive: true,
                IsMuted: false,
                Volume: 1.0f,
                Description: "Audio active (Test Sink)",
                SinkMechanism: "Test Sink"));

        Assert.True(vm.IsEmbeddedAudioActive);
        Assert.Equal("Audio active (Test Sink)", vm.EmbeddedAudioStatusText);

        // Toggling ScrcpyDisableAudio while active must not clobber live status text
        vm.ScrcpyDisableAudio = true;
        Assert.Equal("Audio active (Test Sink)", vm.EmbeddedAudioStatusText);

        // Out-of-range volume percentages must clamp to [0.0f, 1.0f] before hitting ICleanMirrorService
        vm.EmbeddedAudioVolume = -25.0;
        Assert.Equal(0.0f, mirrorService.LastSetAudioVolumeInput!.Value, 3);
        Assert.Equal(0.0f, mirrorService.AudioVolume, 3);

        vm.EmbeddedAudioVolume = 175.0;
        Assert.Equal(1.0f, mirrorService.LastSetAudioVolumeInput!.Value, 3);
        Assert.Equal(1.0f, mirrorService.AudioVolume, 3);

        await vm.StopEmbeddedMirrorCommand.ExecuteAsync(null);
        Assert.False(vm.IsEmbeddedMirrorActive);
        Assert.Equal("Audio: Disabled (--no-audio)", vm.EmbeddedAudioStatusText);
    }

    private static DeviceManagerViewModel CreateDeviceManagerViewModel(out FakeCleanMirrorService mirrorService)
    {
        var onlineDevice = new AndroidDevice
        {
            Serial = "PIX9AUD",
            Engine = DeviceEngine.Adb,
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            ConnectionType = ConnectionType.Usb,
        };

        mirrorService = new FakeCleanMirrorService();
        return new DeviceManagerViewModel(
            new SingleDeviceRegistry(onlineDevice),
            new StubMaintenanceService(),
            new WorkspaceContext(),
            new ImmediateDispatcher(),
            cleanMirrorService: mirrorService);
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
    }

    private sealed class IsolatedPlatformService(string dataDir) : IPlatformService
    {
        public OperatingSystemKind OperatingSystem => OperatingSystemKind.Windows;
        public string OperatingSystemDescription => "Isolated Audio Test Host";
        public string ApplicationDataDirectory => dataDir;
        public string LogDirectory => Path.Combine(dataDir, "logs");
        public string DatabasePath => Path.Combine(dataDir, "droidforge.db");
        public string SettingsPath => Path.Combine(dataDir, "settings.json");

        public string GetExecutableFileName(string baseName) =>
            System.OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

        public IReadOnlyList<ToolSearchLocation> GetToolSearchLocations(ToolKind kind) => [];
        public IReadOnlyList<string> GetConnectionTroubleshootingHints() => [];
        public IReadOnlyList<string> GetKnownLimitations() => [];
    }

    private sealed class SingleDeviceRegistry(AndroidDevice device) : IDeviceRegistry
    {
        public IReadOnlyList<AndroidDevice> Devices => [device];
        public AndroidDevice? SelectedDevice => device;
        public ConnectionState ConnectionState => new();
        public IReadOnlyList<DeviceSession> Sessions => [];
        public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices => [];
        public event EventHandler? StateChanged { add { } remove { } }
        public void SelectDevice(string? serial) { }
        public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AndroidDevice>>.Success(Devices));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
    }

    private sealed class FakeCleanMirrorService : ICleanMirrorService
    {
        public bool IsActive { get; private set; }
        public string? ActiveDeviceSerial { get; private set; }
        public CleanMirrorStartOptions? LastOptions { get; private set; }
        public MirrorAudioStatus AudioStatus { get; private set; } = new(MirrorAudioState.Disabled, false, false, 1.0f, "Audio idle");
        public bool IsAudioMuted { get; private set; }
        public float AudioVolume { get; private set; } = 1.0f;
        public float? LastSetAudioVolumeInput { get; private set; }
        public int SetAudioMutedCallCount { get; private set; }

        public event EventHandler<CleanMirrorFrameEventArgs>? FrameReceived { add { } remove { } }
        public event EventHandler<string>? SessionEnded;
        public event EventHandler<MirrorAudioStatus>? AudioStatusChanged;

        public FfmpegStatusInfo GetFfmpegStatus() => new(true, "/usr/bin/ffmpeg", "Stub FFmpeg");

        public Task<Result<FfmpegStatusInfo>> InstallFfmpegAsync(
            bool lgplLicenseAccepted,
            FfmpegReleaseDescriptor release,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FfmpegStatusInfo>.Success(GetFfmpegStatus()));

        public Task<Result> StartAsync(
            string serial,
            CleanMirrorStartOptions? options = null,
            CompanionHelperProfile? profileOverride = null,
            CancellationToken cancellationToken = default)
        {
            IsActive = true;
            ActiveDeviceSerial = serial;
            LastOptions = options;
            AudioStatus = options?.IncludeAudio ?? true
                ? new MirrorAudioStatus(
                    IsAudioMuted ? MirrorAudioState.Muted : MirrorAudioState.WaitingForStream,
                    false,
                    IsAudioMuted,
                    AudioVolume,
                    "Waiting for Android device audio stream...")
                : new MirrorAudioStatus(
                    MirrorAudioState.Disabled,
                    false,
                    IsAudioMuted,
                    AudioVolume,
                    "Audio disabled (--no-audio)");
            AudioStatusChanged?.Invoke(this, AudioStatus);
            return Task.FromResult(Result.Success());
        }

        public void EmitAudioStatus(MirrorAudioStatus status)
        {
            AudioStatus = status;
            IsAudioMuted = status.IsMuted;
            AudioVolume = status.Volume;
            AudioStatusChanged?.Invoke(this, status);
        }

        public Task<Result> SendControlAsync(MirrorControlMessage message, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public void SetAudioMuted(bool muted)
        {
            SetAudioMutedCallCount++;
            IsAudioMuted = muted;
            AudioStatus = AudioStatus with
            {
                IsMuted = muted,
                State = AudioStatus.IsAudioActive ? (muted ? MirrorAudioState.Muted : MirrorAudioState.Active) : AudioStatus.State,
            };
            AudioStatusChanged?.Invoke(this, AudioStatus);
        }

        public void SetAudioVolume(float volume)
        {
            LastSetAudioVolumeInput = volume;
            AudioVolume = Math.Clamp(volume, 0.0f, 1.0f);
            AudioStatus = AudioStatus with { Volume = AudioVolume };
            AudioStatusChanged?.Invoke(this, AudioStatus);
        }

        public Task StopAsync()
        {
            IsActive = false;
            var prev = ActiveDeviceSerial;
            ActiveDeviceSerial = null;
            AudioStatus = new MirrorAudioStatus(MirrorAudioState.Disabled, false, IsAudioMuted, AudioVolume, "Audio idle");
            AudioStatusChanged?.Invoke(this, AudioStatus);
            if (prev is not null)
            {
                SessionEnded?.Invoke(this, "Stopped");
            }

            return Task.CompletedTask;
        }

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubMaintenanceService : IDeviceMaintenanceService
    {
        public Task<(OperationRecord Record, Result<IReadOnlyList<AndroidDevice>> Outcome)> ScanDevicesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<ToolInfo>> Outcome)> RedetectToolsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> StartAdbServerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RestartAdbServerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result Outcome)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<IReadOnlyList<MdnsWirelessService>> Outcome)> DiscoverWirelessServicesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> PairWirelessDeviceAsync(string endpointText, string pairingCodeText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> ConnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<(OperationRecord Record, Result<string> Outcome)> DisconnectWirelessDeviceAsync(string endpointText, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
