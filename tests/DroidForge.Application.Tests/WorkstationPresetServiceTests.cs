using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class WorkstationPresetServiceTests : IDisposable
{
    private readonly string _tempDir;

    public WorkstationPresetServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "df-preset-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task ExportImportApply_PreservesSensitivePathsAndExecutesAllowlistedOnboarding()
    {
        var initial = new AppSettings
        {
            AdbPathOverride = Path.Combine(_tempDir, "adb"),
            CompanionProfile = new CompanionHelperProfile
            {
                DisplayName = "Custom Companion",
                PackageName = "com.droidforge.companion",
                ExpectedSignerSha256 = new string('a', 64),
            },
            ThemeMode = AppThemeMode.Dark,
            UiLanguageCode = "en",
            CommandTimeoutSeconds = 20,
            LogcatFilterPresets = [new SavedLogcatFilterPreset("AppTag", LogcatBuffer.Main, LogcatSeverityLevel.Warning, "tag:MyApp")],
        };

        var settingsService = new StubSettingsService(initial);
        var maintenance = new StubOnboardingMaintenance();
        var presetService = new WorkstationPresetService(settingsService, maintenance, TimeProvider.System);

        var recipe = new DeviceOnboardingRecipe(StayAwakeOnUsb: true, AnimationScale: DeveloperAnimationScale.Half, ShowLayoutBounds: false);
        var doc = presetService.CreateFromCurrentSettings("QA Bench", "Standard test device onboarding", recipe) with
        {
            Settings = new WorkstationSettingsPreset
            {
                AutoRefreshEnabled = false,
                AutoRefreshIntervalSeconds = 12,
                CommandTimeoutSeconds = 45,
                MaskSerialNumbers = false,
                ThemeMode = AppThemeMode.Light,
                UiLanguageCode = "ar",
                LogRetentionDays = 30,
                HistoryRetentionDays = 180,
                PortForwardPresets = [new SavedPortForwardPreset("Metro", AdbForwardDirection.Reverse, 8081, 8081)],
                LogcatFilterPresets = [new SavedLogcatFilterPreset("Crashes", LogcatBuffer.Crash, LogcatSeverityLevel.Error, string.Empty)],
            },
        };

        var jsonPath = Path.Combine(_tempDir, "bench.json");
        var exportRes = await presetService.ExportToFileAsync(jsonPath, doc);
        Assert.True(exportRes.IsSuccess);
        var rawJson = await File.ReadAllTextAsync(jsonPath);
        Assert.DoesNotContain("adbPathOverride", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expectedSignerSha256", rawJson, StringComparison.OrdinalIgnoreCase);

        var importRes = await presetService.ImportFromFileAsync(jsonPath);
        Assert.True(importRes.IsSuccess);

        var applyRes = await presetService.ApplyAsync(importRes.Value, applySettings: true, targetDeviceSerial: "PIX9_TEST");
        Assert.True(applyRes.IsSuccess);
        Assert.True(applyRes.Value.SettingsUpdated);
        Assert.Equal(3, applyRes.Value.DeviceTogglesApplied);

        // Local tool path & pinned companion identity must remain preserved!
        Assert.Equal(initial.AdbPathOverride, settingsService.Current.AdbPathOverride);
        Assert.Equal(initial.CompanionProfile, settingsService.Current.CompanionProfile);
        Assert.Equal(AppThemeMode.Light, settingsService.Current.ThemeMode);
        Assert.Equal("ar", settingsService.Current.UiLanguageCode);
        Assert.Equal(45, settingsService.Current.CommandTimeoutSeconds);

        Assert.Equal(("PIX9_TEST", true), maintenance.StayAwakeApplied);
        Assert.Equal(("PIX9_TEST", DeveloperAnimationScale.Half), maintenance.AnimScaleApplied);
        Assert.Equal(("PIX9_TEST", false), maintenance.LayoutBoundsApplied);
    }

    [Fact]
    public async Task ParseAndValidate_RejectsUnsupportedSchemaVersionMalformedAndOutOfRangeValues()
    {
        var settingsService = new StubSettingsService(new AppSettings());
        var maintenance = new StubOnboardingMaintenance();
        var presetService = new WorkstationPresetService(settingsService, maintenance, TimeProvider.System);

        Assert.False(presetService.ParseAndValidate("not json {").IsSuccess);
        Assert.False(presetService.ParseAndValidate("""{"schemaVersion":99,"name":"Future","settings":{}}""").IsSuccess);
        Assert.False(presetService.ParseAndValidate("""{"schemaVersion":1,"name":"Empty"}""").IsSuccess);
        Assert.False(presetService.ParseAndValidate("""{"schemaVersion":1,"name":"BadTimeout","settings":{"commandTimeoutSeconds":9999}}""").IsSuccess);

        var oversizedPath = Path.Combine(_tempDir, "too-big.json");
        await File.WriteAllTextAsync(oversizedPath, new string(' ', WorkstationPresetService.MaxPresetFileBytes + 10));
        var bigRes = await presetService.ImportFromFileAsync(oversizedPath);
        Assert.False(bigRes.IsSuccess);
        Assert.Equal(ErrorCode.ValidationFailed, bigRes.Error.Code);
    }

    private sealed class StubSettingsService(AppSettings initial) : ISettingsService
    {
        public AppSettings Current { get; private set; } = initial;
        public event EventHandler<AppSettings>? SettingsChanged;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Result> UpdateAsync(AppSettings updated, CancellationToken cancellationToken = default)
        {
            Current = updated;
            SettingsChanged?.Invoke(this, updated);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class StubOnboardingMaintenance : IDeviceMaintenanceService
    {
        public (string, bool)? StayAwakeApplied { get; private set; }
        public (string, DeveloperAnimationScale)? AnimScaleApplied { get; private set; }
        public (string, bool)? LayoutBoundsApplied { get; private set; }

        public Task<(OperationRecord, Result<IReadOnlyList<AndroidDevice>>)> ScanDevicesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result<IReadOnlyList<ToolInfo>>)> RedetectToolsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result)> StartAdbServerAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result)> RestartAdbServerAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result)> RebootDeviceAsync(string serial, RebootMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result<IReadOnlyList<MdnsWirelessService>>)> DiscoverWirelessServicesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result<string>)> PairWirelessDeviceAsync(string e, string c, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result<string>)> ConnectWirelessDeviceAsync(string e, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(OperationRecord, Result<string>)> DisconnectWirelessDeviceAsync(string e, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<(OperationRecord Record, Result Outcome)> SetStayAwakeAsync(string serial, bool enabled, CancellationToken cancellationToken = default)
        {
            StayAwakeApplied = (serial, enabled);
            return Task.FromResult((OkOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> SetAnimationScaleAsync(string serial, DeveloperAnimationScale scale, CancellationToken cancellationToken = default)
        {
            AnimScaleApplied = (serial, scale);
            return Task.FromResult((OkOp(), Result.Success()));
        }

        public Task<(OperationRecord Record, Result Outcome)> SetLayoutBoundsAsync(string serial, bool enabled, CancellationToken cancellationToken = default)
        {
            LayoutBoundsApplied = (serial, enabled);
            return Task.FromResult((OkOp(), Result.Success()));
        }

        private static OperationRecord OkOp() => new() { Id = Guid.NewGuid(), Name = "Stub", Category = OperationCategory.Maintenance, Risk = RiskLevel.Low, State = OperationState.Completed, CreatedAt = DateTimeOffset.UtcNow };
    }
}
