using DroidForge.Application.Operations;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DroidForge.Application.Tests;

public sealed class Milestone2AApplicationTests
{
    [Fact]
    public async Task DeviceRegistryService_CachesImmutablePropertiesAndThrottlesVolatileTelemetry()
    {
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var adb = new CountingAdbClient();
        var tools = new ReadyToolRegistry(includeFastboot: false);
        var repo = new InMemoryDeviceRepo();
        using var registry = new DeviceRegistryService(
            adb,
            tools,
            repo,
            NullLogger<DeviceRegistryService>.Instance,
            timeProvider: clock,
            volatileTelemetryTtl: TimeSpan.FromSeconds(30));

        // 1. Initial scan hydrates both immutable properties and volatile telemetry.
        var first = await registry.RefreshAsync();
        Assert.True(first.IsSuccess);
        Assert.Equal(1, adb.GetPropertiesCalls);
        Assert.Equal(1, adb.GetUserNameCalls);
        Assert.Equal(1, adb.GetKernelCalls);
        Assert.Equal(1, adb.GetBatteryCalls);
        Assert.Equal(1, adb.GetStorageCalls);
        Assert.Equal(1, adb.GetSharedStorageCalls);
        Assert.Equal(1, adb.GetUptimeCalls);

        // 2. Steady-state 5-second background poll reuses cached snapshot (ZERO per-device shell calls).
        clock.Advance(TimeSpan.FromSeconds(5));
        var second = await registry.RefreshAsync();
        Assert.True(second.IsSuccess);
        Assert.Equal("Pixel 9 Pro", second.Value[0].Info?.Model);
        Assert.Equal(1, adb.GetPropertiesCalls);
        Assert.Equal(1, adb.GetUserNameCalls);
        Assert.Equal(1, adb.GetKernelCalls);
        Assert.Equal(1, adb.GetBatteryCalls);
        Assert.Equal(1, adb.GetStorageCalls);
        Assert.Equal(1, adb.GetSharedStorageCalls);
        Assert.Equal(1, adb.GetUptimeCalls);

        // 3. After volatile TTL (30s) expires, volatile telemetry refreshes while immutable properties remain cached.
        clock.Advance(TimeSpan.FromSeconds(30));
        adb.BatteryLevel = 72;
        var third = await registry.RefreshAsync();
        Assert.True(third.IsSuccess);
        Assert.Equal(72, third.Value[0].Info?.Battery?.Level);
        Assert.Equal(1, adb.GetPropertiesCalls);
        Assert.Equal(1, adb.GetUserNameCalls);
        Assert.Equal(1, adb.GetKernelCalls);
        Assert.Equal(2, adb.GetBatteryCalls);
        Assert.Equal(2, adb.GetStorageCalls);
        Assert.Equal(2, adb.GetSharedStorageCalls);
        Assert.Equal(2, adb.GetUptimeCalls);

        // 4. Explicit forceFullRefresh bypasses cache and refreshes both static and volatile telemetry.
        var forced = await registry.RefreshAsync(forceFullRefresh: true);
        Assert.True(forced.IsSuccess);
        Assert.Equal(2, adb.GetPropertiesCalls);
        Assert.Equal(2, adb.GetUserNameCalls);
        Assert.Equal(2, adb.GetKernelCalls);
        Assert.Equal(3, adb.GetBatteryCalls);
    }

    [Fact]
    public async Task DeviceRegistryService_InvalidatesCacheOnDisconnectReconnectModeAndTransportIdChange()
    {
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var adb = new CountingAdbClient();
        var fastboot = new CountingFastbootClient();
        var tools = new ReadyToolRegistry(includeFastboot: true);
        var repo = new InMemoryDeviceRepo();
        using var registry = new DeviceRegistryService(
            adb,
            tools,
            repo,
            NullLogger<DeviceRegistryService>.Instance,
            timeProvider: clock,
            fastbootClient: fastboot,
            volatileTelemetryTtl: TimeSpan.FromSeconds(30));

        // Initial connect (transport_id: 1)
        await registry.RefreshAsync();
        Assert.Equal(1, adb.GetPropertiesCalls);
        Assert.Equal(1, fastboot.GetBootloaderInfoCalls);

        // Steady-state Fastboot + ADB cache hit
        clock.Advance(TimeSpan.FromSeconds(5));
        await registry.RefreshAsync();
        Assert.Equal(1, adb.GetPropertiesCalls);
        Assert.Equal(1, fastboot.GetBootloaderInfoCalls);

        // Rapid unplug/replug changing transport_id -> immediate ADB cache invalidation
        clock.Advance(TimeSpan.FromSeconds(5));
        adb.CurrentTransportId = "2";
        await registry.RefreshAsync();
        Assert.Equal(2, adb.GetPropertiesCalls);

        // Mode change (System -> Recovery -> System) -> invalidates cache
        clock.Advance(TimeSpan.FromSeconds(5));
        adb.CurrentMode = DeviceMode.Recovery;
        await registry.RefreshAsync();
        Assert.Null(registry.Devices.First(d => d.Serial == "DEV001").Info);

        clock.Advance(TimeSpan.FromSeconds(5));
        adb.CurrentMode = DeviceMode.System;
        await registry.RefreshAsync();
        Assert.Equal(3, adb.GetPropertiesCalls);

        // Full disconnect -> evicts both ADB and Fastboot caches; reconnect re-hydrates both
        clock.Advance(TimeSpan.FromSeconds(5));
        adb.DeviceConnected = false;
        fastboot.DeviceConnected = false;
        await registry.RefreshAsync();
        Assert.Empty(registry.Devices);

        clock.Advance(TimeSpan.FromSeconds(5));
        adb.DeviceConnected = true;
        fastboot.DeviceConnected = true;
        await registry.RefreshAsync();
        Assert.Equal(4, adb.GetPropertiesCalls);
        Assert.Equal(2, fastboot.GetBootloaderInfoCalls);
    }

    [Fact]
    public async Task OperationEngine_PersistsAllStateTransitionsInStrictChronologicalOrder()
    {
        var recordingRepo = new DelayedOrderRecordingOperationRepo();
        using var engine = new OperationEngine(
            recordingRepo,
            new AlwaysAcceptConfirmation(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance);

        var (record, outcome) = await engine.RunAsync(new OperationDefinition
        {
            Name = "Ordered Transition Test",
            Category = OperationCategory.Maintenance,
            Risk = RiskLevel.Medium,
            DeviceSerial = "DEV001",
            LockMode = DeviceLockMode.Exclusive,
            ValidateAsync = _ => Task.FromResult(Result.Success()),
            ExecuteAsync = _ => Task.FromResult(Result.Success()),
            VerifyAsync = _ => Task.FromResult(Result.Success()),
        });

        Assert.True(outcome.IsSuccess);
        Assert.Equal(OperationState.Completed, record.State);
        Assert.Equal(0, engine.PersistenceFailureCount);
        Assert.Null(engine.LastPersistenceFailure);

        // Verify strict chronological order was preserved even though earlier states had longer persistence latency.
        Assert.Equal(
            [
                OperationState.Created,
                OperationState.Validating,
                OperationState.WaitingForConfirmation,
                OperationState.Running,
                OperationState.Verifying,
                OperationState.Completed,
            ],
            recordingRepo.SavedStates);
    }

    [Fact]
    public async Task OperationEngine_SurfacesPersistenceFailuresObservablyWithoutCrashing()
    {
        var failingRepo = new AlwaysFailingOperationRepo();
        using var engine = new OperationEngine(
            failingRepo,
            new AlwaysAcceptConfirmation(),
            new DeviceLockManager(),
            NullLogger<OperationEngine>.Instance);

        var observedFailures = new List<OperationPersistenceFailure>();
        engine.PersistenceFailed += (_, f) => observedFailures.Add(f);

        var (record, outcome) = await engine.RunAsync(new OperationDefinition
        {
            Name = "Persistence Failure Observability Test",
            Category = OperationCategory.Diagnostics,
            Risk = RiskLevel.None,
            ExecuteAsync = _ => Task.FromResult(Result.Success()),
        });

        Assert.True(outcome.IsSuccess);
        Assert.Equal(OperationState.Completed, record.State);
        Assert.True(engine.PersistenceFailureCount >= 4);
        Assert.Equal(engine.PersistenceFailureCount, observedFailures.Count);
        Assert.NotNull(engine.LastPersistenceFailure);
        Assert.Equal(OperationState.Completed, engine.LastPersistenceFailure!.AttemptedState);
        Assert.Contains("Simulated SQLite disk full", engine.LastPersistenceFailure.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(record.Log, l => l.Level == OperationLogLevel.Warning && l.Message.Contains("Audit persistence warning", StringComparison.Ordinal));
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class ReadyToolRegistry(bool includeFastboot) : IToolRegistry
    {
        public ToolInfo Adb { get; } = new() { Kind = ToolKind.Adb, Status = ToolStatus.Available, Path = "adb", Version = "37.0.0" };
        public ToolInfo Fastboot { get; } = includeFastboot
            ? new() { Kind = ToolKind.Fastboot, Status = ToolStatus.Available, Path = "fastboot", Version = "37.0.0" }
            : ToolInfo.NotChecked(ToolKind.Fastboot);
        public event EventHandler? ToolsChanged { add { } remove { } }
        public ToolInfo Get(ToolKind kind) => kind == ToolKind.Adb ? Adb : Fastboot;
        public Task<IReadOnlyList<ToolInfo>> DetectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolInfo>>([Adb, Fastboot]);
    }

    private sealed class CountingAdbClient : IAdbClient
    {
        public bool DeviceConnected { get; set; } = true;
        public DeviceMode CurrentMode { get; set; } = DeviceMode.System;
        public string CurrentTransportId { get; set; } = "1";
        public int BatteryLevel { get; set; } = 85;

        public int GetPropertiesCalls { get; private set; }
        public int GetUserNameCalls { get; private set; }
        public int GetKernelCalls { get; private set; }
        public int GetBatteryCalls { get; private set; }
        public int GetStorageCalls { get; private set; }
        public int GetSharedStorageCalls { get; private set; }
        public int GetUptimeCalls { get; private set; }

        public Task<Result<IReadOnlyList<DeviceListEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default)
        {
            if (!DeviceConnected)
            {
                return Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success([]));
            }

            IReadOnlyList<DeviceListEntry> list =
            [
                new DeviceListEntry
                {
                    Serial = "DEV001",
                    Status = DeviceStatus.Online,
                    Mode = CurrentMode,
                    RawState = CurrentMode == DeviceMode.Recovery ? "recovery" : "device",
                    Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["usb"] = "1-1",
                        ["model"] = "Pixel_9_Pro",
                        ["transport_id"] = CurrentTransportId,
                    },
                },
            ];
            return Task.FromResult(Result<IReadOnlyList<DeviceListEntry>>.Success(list));
        }

        public Task<Result<IReadOnlyList<DeviceProperty>>> GetPropertiesAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetPropertiesCalls++;
            IReadOnlyList<DeviceProperty> props =
            [
                new DeviceProperty("ro.product.model", "Pixel 9 Pro"),
                new DeviceProperty("ro.product.manufacturer", "Google"),
                new DeviceProperty("ro.build.version.release", "15"),
            ];
            return Task.FromResult(Result<IReadOnlyList<DeviceProperty>>.Success(props));
        }

        public Task<Result<BatteryInfo>> GetBatteryAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetBatteryCalls++;
            return Task.FromResult(Result<BatteryInfo>.Success(new BatteryInfo { Level = BatteryLevel, Scale = 100 }));
        }

        public Task<Result<StorageInfo>> GetStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetStorageCalls++;
            return Task.FromResult(Result<StorageInfo>.Success(new StorageInfo { MountPoint = "/data", TotalBytes = 100_000, UsedBytes = 40_000, AvailableBytes = 60_000 }));
        }

        public Task<Result<StorageInfo>> GetSharedStorageAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetSharedStorageCalls++;
            return Task.FromResult(Result<StorageInfo>.Success(new StorageInfo { MountPoint = "/storage/emulated", TotalBytes = 100_000, UsedBytes = 40_000, AvailableBytes = 60_000 }));
        }

        public Task<Result<string?>> GetUserDeviceNameAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetUserNameCalls++;
            return Task.FromResult(Result<string?>.Success("My Pixel"));
        }

        public Task<Result<string?>> GetKernelVersionAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetKernelCalls++;
            return Task.FromResult(Result<string?>.Success("6.1.99"));
        }

        public Task<Result<TimeSpan>> GetUptimeAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetUptimeCalls++;
            return Task.FromResult(Result<TimeSpan>.Success(TimeSpan.FromMinutes(42)));
        }

        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result<string>> CheckMdnsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("0.0.0"));
        public Task<Result<IReadOnlyList<MdnsWirelessService>>> ListMdnsServicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<MdnsWirelessService>>.Success([]));
        public Task<Result<string>> PairWirelessAsync(NetworkEndpoint endpoint, PairingCode code, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> ConnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result<string>> DisconnectWirelessAsync(NetworkEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(Result<string>.Success("ok"));
        public Task<Result> StartServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
        public Task<Result> KillServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class CountingFastbootClient : IFastbootClient
    {
        public bool DeviceConnected { get; set; } = true;
        public int GetBootloaderInfoCalls { get; private set; }

        public Task<Result<IReadOnlyList<FastbootDeviceEntry>>> ListDevicesAsync(CancellationToken cancellationToken = default)
        {
            if (!DeviceConnected)
            {
                return Task.FromResult(Result<IReadOnlyList<FastbootDeviceEntry>>.Success([]));
            }

            IReadOnlyList<FastbootDeviceEntry> list =
            [
                new FastbootDeviceEntry
                {
                    Serial = "FB001",
                    Status = DeviceStatus.Online,
                    Mode = DeviceMode.Bootloader,
                    RawMode = "fastboot",
                    Attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["usb"] = "1-2" },
                },
            ];
            return Task.FromResult(Result<IReadOnlyList<FastbootDeviceEntry>>.Success(list));
        }

        public Task<Result<FastbootDeviceInfo>> GetBootloaderInfoAsync(DeviceSerial serial, CancellationToken cancellationToken = default)
        {
            GetBootloaderInfoCalls++;
            return Task.FromResult(Result<FastbootDeviceInfo>.Success(new FastbootDeviceInfo { Product = "caiman", LockState = BootloaderLockState.Locked }));
        }

        public Task<Result> RebootAsync(DeviceSerial serial, RebootMode mode, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());
    }

    private sealed class InMemoryDeviceRepo : IDeviceRepository
    {
        private readonly Dictionary<string, KnownDevice> _items = new(StringComparer.Ordinal);
        public Task UpsertAsync(KnownDevice device, CancellationToken cancellationToken = default) { _items[device.Serial] = device; return Task.CompletedTask; }
        public Task<KnownDevice?> GetAsync(string serial, CancellationToken cancellationToken = default) => Task.FromResult(_items.GetValueOrDefault(serial));
        public Task<IReadOnlyList<KnownDevice>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<KnownDevice>>(_items.Values.ToArray());
    }

    private sealed class AlwaysAcceptConfirmation : IConfirmationService
    {
        public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class DelayedOrderRecordingOperationRepo : IOperationRepository
    {
        public List<OperationState> SavedStates { get; } = [];

        public async Task SaveAsync(OperationRecord record, CancellationToken cancellationToken = default)
        {
            // Earlier states take longer than later states; unawaited fire-and-forget would invert write order.
            var delayMs = record.State switch
            {
                OperationState.Created => 30,
                OperationState.Validating => 20,
                OperationState.WaitingForConfirmation => 15,
                OperationState.Running => 10,
                OperationState.Verifying => 5,
                _ => 1,
            };
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            lock (SavedStates)
            {
                SavedStates.Add(record.State);
            }
        }

        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<int> MarkInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class AlwaysFailingOperationRepo : IOperationRepository
    {
        public Task SaveAsync(OperationRecord record, CancellationToken cancellationToken = default) =>
            throw new IOException("Simulated SQLite disk full");
        public Task<OperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<OperationRecord?>(null);
        public Task<IReadOnlyList<OperationRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OperationRecord>>([]);
        public Task<int> MarkInterruptedAsync(DateTimeOffset recoveredAt, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> DeleteAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
