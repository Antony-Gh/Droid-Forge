using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Application.Validators;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class ApplicationEngineAndServicesTests
{
    [Fact]
    public async Task OperationEngine_CompletesFullLifecycleAndPersistsAuditLog()
    {
        var repo = new InMemoryOperationRepository();
        var confirm = new StubConfirmationService(true);
        var engine = new OperationEngine(repo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var verified = false;

        var (record, outcome) = await engine.RunAsync(new OperationDefinition<int>
        {
            Name = "Sample Inspection",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            DeviceSerial = "R58M42ABCDE",
            LockMode = DeviceLockMode.Shared,
            ValidateAsync = _ => Task.FromResult(Result.Success()),
            ExecuteAsync = ctx =>
            {
                ctx.ReportProgress(50, "Halfway");
                ctx.LogInfo("Read properties.");
                return Task.FromResult(Result<int>.Success(42));
            },
            VerifyAsync = (_, val) =>
            {
                verified = val == 42;
                return Task.FromResult(Result.Success());
            },
        });

        Assert.True(outcome.IsSuccess);
        Assert.Equal(42, outcome.Value);
        Assert.True(verified);
        Assert.Equal(OperationState.Completed, record.State);
        Assert.Equal(100.0, record.Progress);
        Assert.Contains(record.Log, l => l.Message.Contains("Read properties", StringComparison.Ordinal));

        var stored = await repo.GetAsync(record.Id);
        Assert.NotNull(stored);
        Assert.Equal(OperationState.Completed, stored.State);
    }

    [Fact]
    public async Task OperationEngine_CancelsWithoutExecutingWhenConfirmationDeclined()
    {
        var repo = new InMemoryOperationRepository();
        var confirm = new StubConfirmationService(false);
        var engine = new OperationEngine(repo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);
        var executed = false;

        var (record, outcome) = await engine.RunAsync(new OperationDefinition
        {
            Name = "Reboot Device",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Medium,
            DeviceSerial = "R58M42ABCDE",
            ExecuteAsync = _ =>
            {
                executed = true;
                return Task.FromResult(Result.Success());
            },
        });

        Assert.False(executed);
        Assert.False(outcome.IsSuccess);
        Assert.Equal(ErrorCode.ConfirmationDeclined, outcome.Error.Code);
        Assert.Equal(OperationState.Cancelled, record.State);
    }

    [Fact]
    public async Task OperationEngine_EnforcesTimeoutAndExclusiveDeviceLocks()
    {
        var repo = new InMemoryOperationRepository();
        var confirm = new StubConfirmationService(true);
        var engine = new OperationEngine(repo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sharedTask = engine.RunAsync(new OperationDefinition
        {
            Name = "Long Shared Read",
            Category = OperationCategory.Diagnostics,
            DeviceSerial = "DEV12345",
            LockMode = DeviceLockMode.Shared,
            ExecuteAsync = async ctx =>
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(ctx.CancellationToken);
                return Result.Success();
            },
        });

        await started.Task;

        // Exclusive lock on same device must fail immediately with OperationConflict.
        var (conflictRecord, conflictOutcome) = await engine.RunAsync(new OperationDefinition
        {
            Name = "Conflicting Exclusive Op",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Low,
            DeviceSerial = "DEV12345",
            LockMode = DeviceLockMode.Exclusive,
            ExecuteAsync = _ => Task.FromResult(Result.Success()),
        });

        Assert.False(conflictOutcome.IsSuccess);
        Assert.Equal(ErrorCode.OperationConflict, conflictOutcome.Error.Code);
        Assert.Equal(OperationState.Failed, conflictRecord.State);

        gate.TrySetResult();
        var (_, sharedOutcome) = await sharedTask;
        Assert.True(sharedOutcome.IsSuccess);

        // Timeout test
        var (timeoutRecord, timeoutOutcome) = await engine.RunAsync(new OperationDefinition
        {
            Name = "Slow Op",
            Category = OperationCategory.Diagnostics,
            Timeout = TimeSpan.FromMilliseconds(80),
            ExecuteAsync = async ctx =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.CancellationToken);
                return Result.Success();
            },
        });

        Assert.False(timeoutOutcome.IsSuccess);
        Assert.Equal(ErrorCode.Timeout, timeoutOutcome.Error.Code);
        Assert.Equal(OperationState.Failed, timeoutRecord.State);
    }

    [Fact]
    public async Task OperationEngine_CancelOperationMarksRunningTimedOperationCancelled()
    {
        var repo = new InMemoryOperationRepository();
        var confirm = new StubConfirmationService(true);
        var engine = new OperationEngine(repo, confirm, new DeviceLockManager(), NullLogger<OperationEngine>.Instance);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid runningOpId = Guid.Empty;
        engine.OperationUpdated += (_, rec) =>
        {
            if (rec.State == OperationState.Running)
            {
                runningOpId = rec.Id;
            }
        };

        var task = engine.RunAsync(new OperationDefinition
        {
            Name = "Cancellable Timed Read",
            Category = OperationCategory.Diagnostics,
            DeviceSerial = "DEV12345",
            LockMode = DeviceLockMode.Shared,
            Timeout = TimeSpan.FromSeconds(10),
            ExecuteAsync = async ctx =>
            {
                started.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ctx.CancellationToken);
                return Result.Success();
            },
        });

        await started.Task;
        Assert.NotEqual(Guid.Empty, runningOpId);
        Assert.True(engine.CancelOperation(runningOpId));

        var (record, outcome) = await task;
        Assert.False(outcome.IsSuccess);
        Assert.Equal(ErrorCode.Cancelled, outcome.Error.Code);
        Assert.Equal(OperationState.Cancelled, record.State);
        Assert.True(record.CancellationRequested);
    }

    [Fact]
    public void DeviceInfoMapper_DoesNotFabricateUnknownOrMissingValues()
    {
        IReadOnlyList<DeviceProperty> props =
        [
            new("ro.product.model", "Pixel 8 Pro"),
            new("ro.product.manufacturer", "Google"),
            new("ro.build.version.release", "15"),
            new("ro.build.version.sdk", "35"),
            new("ro.product.marketname", "unknown"),
            new("ro.serialno", ""),
        ];

        var info = DeviceInfoMapper.Map(props, null, null, "null", null, [], DateTimeOffset.UtcNow);

        Assert.Equal("Pixel 8 Pro", info.Model);
        Assert.Equal("Google", info.Manufacturer);
        Assert.Equal("15", info.AndroidVersion);
        Assert.Equal(35, info.SdkLevel);
        Assert.Null(info.MarketName);
        Assert.Null(info.UserDeviceName);
        Assert.Null(info.ReportedSerial);
        Assert.Null(info.Battery);
    }

    [Fact]
    public void ConnectionClassifier_DistinguishesUsbWirelessAndEmulatorTransports()
    {
        var usbExplicit = new DeviceListEntry
        {
            Serial = "R58M12345",
            RawState = "device",
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
            Attributes = new Dictionary<string, string> { ["usb"] = "1-2" },
        };
        Assert.Equal((ConnectionType.Usb, false), ConnectionClassifier.Classify(usbExplicit));

        var usbWindows = new DeviceListEntry
        {
            Serial = "R58M12345",
            RawState = "device",
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
        };
        Assert.Equal((ConnectionType.Usb, true), ConnectionClassifier.Classify(usbWindows));

        var wirelessTcp = new DeviceListEntry
        {
            Serial = "192.168.1.50:5555",
            RawState = "device",
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
        };
        Assert.Equal((ConnectionType.WirelessTcp, false), ConnectionClassifier.Classify(wirelessTcp));

        var wirelessTls = new DeviceListEntry
        {
            Serial = "adb-R58M12345-k9Lm._adb-tls-connect._tcp",
            RawState = "device",
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
        };
        Assert.Equal((ConnectionType.WirelessTls, false), ConnectionClassifier.Classify(wirelessTls));

        var emulator = new DeviceListEntry
        {
            Serial = "emulator-5554",
            RawState = "device",
            Status = DeviceStatus.Online,
            Mode = DeviceMode.System,
        };
        Assert.Equal((ConnectionType.Emulator, false), ConnectionClassifier.Classify(emulator));
    }

    [Fact]
    public void SettingsValidator_RejectsOutOfBoundsAndRelativeToolPaths()
    {
        Assert.True(SettingsValidator.Validate(new AppSettings()).IsSuccess);

        var badInterval = new AppSettings { AutoRefreshIntervalSeconds = 0 };
        Assert.False(SettingsValidator.Validate(badInterval).IsSuccess);

        var relativePath = new AppSettings { AdbPathOverride = @"tools\adb.exe" };
        Assert.False(SettingsValidator.Validate(relativePath).IsSuccess);

        Assert.True(SettingsValidator.Validate(new AppSettings { ThemeMode = AppThemeMode.Light }).IsSuccess);
        Assert.True(SettingsValidator.Validate(new AppSettings { ThemeMode = AppThemeMode.System }).IsSuccess);
        Assert.False(SettingsValidator.Validate(new AppSettings { ThemeMode = (AppThemeMode)999 }).IsSuccess);
        Assert.Equal(AppThemeMode.Dark, SettingsValidator.Normalize(new AppSettings { ThemeMode = (AppThemeMode)999 }).ThemeMode);

        var normalizedCompanion = SettingsValidator.Normalize(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile
            {
                DisplayName = "  Optional Helper ",
                PackageName = " org.example.helper ",
                ExpectedSignerSha256 = "aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99:aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99",
                MinVersionCode = 5,
                AllowBaseApkPullFallback = true,
            },
        });
        Assert.NotNull(normalizedCompanion.CompanionProfile);
        Assert.Equal("Optional Helper", normalizedCompanion.CompanionProfile!.DisplayName);
        Assert.Equal("org.example.helper", normalizedCompanion.CompanionProfile.PackageName);
        Assert.Equal(64, normalizedCompanion.CompanionProfile.ExpectedSignerSha256!.Length);
        Assert.Equal(normalizedCompanion.CompanionProfile.ExpectedSignerSha256, normalizedCompanion.CompanionProfile.ExpectedSignerSha256.ToUpperInvariant());
        Assert.True(SettingsValidator.Validate(normalizedCompanion).IsSuccess);

        Assert.False(SettingsValidator.Validate(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile { PackageName = "not valid pkg" },
        }).IsSuccess);
        Assert.False(SettingsValidator.Validate(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile { PackageName = "org.example.helper", ExpectedSignerSha256 = "1234" },
        }).IsSuccess);
        Assert.False(SettingsValidator.Validate(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile { PackageName = "org.example.helper", MinVersionCode = -1 },
        }).IsSuccess);

        var badPresetPort = new AppSettings
        {
            PortForwardPresets = [new SavedPortForwardPreset("Bad", AdbForwardDirection.Forward, 0, 8080)],
        };
        Assert.False(SettingsValidator.Validate(badPresetPort).IsSuccess);

        var validPresets = SettingsValidator.Normalize(new AppSettings
        {
            PortForwardPresets =
            [
                new SavedPortForwardPreset("  Vite Dev  ", AdbForwardDirection.Reverse, 5173, 5173),
                new SavedPortForwardPreset("   ", AdbForwardDirection.Forward, 8080, 8080),
            ],
        });
        Assert.True(SettingsValidator.Validate(validPresets).IsSuccess);
        Assert.Equal("Vite Dev", validPresets.PortForwardPresets[0].Label);
        Assert.Equal("Forward 8080↔8080", validPresets.PortForwardPresets[1].Label);

        Assert.False(SettingsValidator.Validate(new AppSettings
        {
            PortForwardPresets = Enumerable.Range(1, 51).Select(i => new SavedPortForwardPreset($"P{i}", AdbForwardDirection.Forward, 8000 + i, 8000 + i)).ToArray(),
        }).IsSuccess);
        Assert.False(SettingsValidator.Validate(new AppSettings
        {
            PortForwardPresets = [new SavedPortForwardPreset(new string('X', 61), AdbForwardDirection.Forward, 8080, 8080)],
        }).IsSuccess);
        Assert.False(SettingsValidator.Validate(new AppSettings
        {
            CompanionProfile = new CompanionHelperProfile { PackageName = "org.example.helper", DisplayName = new string('D', 121) },
        }).IsSuccess);
    }

    private sealed class StubConfirmationService(bool decision) : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(decision);
    }

    private sealed class InMemoryOperationRepository : IOperationRepository
    {
        private readonly Dictionary<Guid, OperationRecord> _store = [];

        public Task SaveAsync(OperationRecord operation, CancellationToken cancellationToken = default)
        {
            _store[operation.Id] = operation;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OperationRecord>>(_store.Values.OrderByDescending(x => x.CreatedAt).Take(limit).ToArray());

        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_store.GetValueOrDefault(id));

        public Task<int> MarkInterruptedAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default)
        {
            var count = _store.Count;
            _store.Clear();
            return Task.FromResult(count);
        }
    }
}
