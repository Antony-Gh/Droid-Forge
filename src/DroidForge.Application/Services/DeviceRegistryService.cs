using System.Diagnostics;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidForge.Application.Services;

/// <summary>
/// Maintains the live connected-device inventory across both ADB and Fastboot transports,
/// active device selection, session tracking, per-session immutable property caching,
/// mDNS discovery state, and overall <see cref="ConnectionState"/>.
/// </summary>
public interface IDeviceRegistry
{
    IReadOnlyList<AndroidDevice> Devices { get; }

    AndroidDevice? SelectedDevice { get; }

    ConnectionState ConnectionState { get; }

    IReadOnlyList<DeviceSession> Sessions { get; }

    IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices { get; }

    event EventHandler? StateChanged;

    void SelectDevice(string? serial);

    /// <summary>Refreshes connected devices, leveraging per-session immutable property caching for steady-state scans.</summary>
    Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Refreshes connected devices. When <paramref name="forceFullRefresh"/> is true, bypasses cached device
    /// session snapshots and re-queries both static properties and volatile telemetry.
    /// </summary>
    Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(bool forceFullRefresh, CancellationToken cancellationToken = default) =>
        RefreshAsync(cancellationToken);

    /// <summary>Invalidates cached session metadata for a specific serial, or for all devices when <paramref name="serial"/> is null.</summary>
    void InvalidateCache(string? serial = null) { }

    Task<IReadOnlyList<DeviceSession>> GetRecentSessionsAsync(int limit = 50, CancellationToken cancellationToken = default) =>
        Task.FromResult(Sessions);

    Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default);
}

public sealed class DeviceRegistryService : IDeviceRegistry, IDisposable
{
    /// <summary>
    /// Default interval before steady-state background refreshes re-query volatile telemetry
    /// (battery, storage, uptime). Immutable properties remain cached for the entire session.
    /// </summary>
    public static readonly TimeSpan DefaultVolatileTelemetryTtl = TimeSpan.FromSeconds(30);

    private readonly IAdbClient _adbClient;
    private readonly IFastbootClient? _fastbootClient;
    private readonly IUsbMonitor? _usbMonitor;
    private readonly IAdbDeviceTracker? _adbDeviceTracker;
    private readonly IToolRegistry _toolRegistry;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ILogger<DeviceRegistryService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _volatileTelemetryTtl;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private List<AndroidDevice> _devices = [];
    private List<MdnsWirelessService> _wirelessServices = [];
    private readonly Dictionary<string, DeviceSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly List<DeviceSession> _completedSessions = [];
    private readonly Dictionary<string, CachedAdbSession> _adbSessionCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedFastbootSession> _fastbootSessionCache = new(StringComparer.Ordinal);
    private string? _selectedSerial;
    private bool _isScanning;
    private bool? _mdnsSupported;
    private string? _mdnsVersion;
    private bool _mdnsChecked;
    private ScanSummary _lastScan = ScanSummary.None;

    public DeviceRegistryService(
        IAdbClient adbClient,
        IToolRegistry toolRegistry,
        IDeviceRepository deviceRepository,
        ILogger<DeviceRegistryService> logger,
        TimeProvider? timeProvider = null,
        IFastbootClient? fastbootClient = null,
        IUsbMonitor? usbMonitor = null,
        TimeSpan? volatileTelemetryTtl = null,
        IAdbDeviceTracker? adbDeviceTracker = null)
    {
        _adbClient = adbClient ?? throw new ArgumentNullException(nameof(adbClient));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _fastbootClient = fastbootClient;
        _usbMonitor = usbMonitor;
        _adbDeviceTracker = adbDeviceTracker;
        _volatileTelemetryTtl = volatileTelemetryTtl is { } ttl && ttl >= TimeSpan.Zero
            ? ttl
            : DefaultVolatileTelemetryTtl;

        _toolRegistry.ToolsChanged += OnToolsChanged;
        if (_adbDeviceTracker is not null)
        {
            _adbDeviceTracker.TrackingStateChanged += OnTrackingStateChanged;
        }
    }

    public IReadOnlyList<AndroidDevice> Devices
    {
        get
        {
            lock (_stateLock)
            {
                return _devices.ToArray();
            }
        }
    }

    public AndroidDevice? SelectedDevice
    {
        get
        {
            lock (_stateLock)
            {
                return _selectedSerial is null
                    ? null
                    : _devices.FirstOrDefault(d => string.Equals(d.Serial, _selectedSerial, StringComparison.Ordinal));
            }
        }
    }

    public ConnectionState ConnectionState
    {
        get
        {
            lock (_stateLock)
            {
                return new ConnectionState
                {
                    AdbTool = _toolRegistry.Get(ToolKind.Adb),
                    FastbootTool = _toolRegistry.Get(ToolKind.Fastboot),
                    ScrcpyTool = _toolRegistry.Get(ToolKind.Scrcpy),
                    TotalConnectedDevices = _devices.Count(d => d.IsConnected),
                    AuthorizedDevices = _devices.Count(d => d.Status == DeviceStatus.Online),
                    UnauthorizedDevices = _devices.Count(d => d.Status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing),
                    OfflineDevices = _devices.Count(d => d.Status == DeviceStatus.Offline),
                    PermissionBlockedDevices = _devices.Count(d => d.Status == DeviceStatus.NoPermissions),
                    FastbootDevices = _devices.Count(d => d.Engine == DeviceEngine.Fastboot || d.Mode is DeviceMode.Bootloader or DeviceMode.Fastbootd),
                    RecoveryOrSideloadDevices = _devices.Count(d => d.Mode is DeviceMode.Recovery or DeviceMode.Sideload or DeviceMode.Rescue),
                    IsUsbMonitorActive = _usbMonitor?.IsNativeMonitoringActive ?? false,
                    UsbMonitorDescription = _usbMonitor?.MechanismDescription ?? "Periodic Polling",
                    IsDaemonTrackingActive = _adbDeviceTracker?.IsTrackingActive ?? false,
                    DaemonTrackingDescription = _adbDeviceTracker?.MechanismDescription ?? "Periodic Polling",
                    IsMdnsSupported = _mdnsSupported,
                    MdnsVersion = _mdnsVersion,
                    IsScanning = _isScanning,
                    LastScan = _lastScan,
                };
            }
        }
    }

    public IReadOnlyList<DeviceSession> Sessions
    {
        get
        {
            lock (_stateLock)
            {
                return [.. _activeSessions.Values, .. _completedSessions];
            }
        }
    }

    public IReadOnlyList<MdnsWirelessService> DiscoveredWirelessServices
    {
        get
        {
            lock (_stateLock)
            {
                return _wirelessServices.ToArray();
            }
        }
    }

    public event EventHandler? StateChanged;

    public void SelectDevice(string? serial)
    {
        var changed = false;
        lock (_stateLock)
        {
            var normalized = string.IsNullOrWhiteSpace(serial) ? null : serial;
            if (normalized is not null && !_devices.Any(d => string.Equals(d.Serial, normalized, StringComparison.Ordinal)))
            {
                return;
            }

            if (!string.Equals(_selectedSerial, normalized, StringComparison.Ordinal))
            {
                _selectedSerial = normalized;
                changed = true;
            }
        }

        if (changed)
        {
            _logger.LogInformation("Active device selection changed to {MaskedSerial}.", SerialMasker.Mask(serial));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void InvalidateCache(string? serial = null)
    {
        lock (_stateLock)
        {
            if (string.IsNullOrWhiteSpace(serial))
            {
                _adbSessionCache.Clear();
                _fastbootSessionCache.Clear();
            }
            else
            {
                _adbSessionCache.Remove(serial);
                _fastbootSessionCache.Remove(serial);
            }
        }
    }

    public Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default) =>
        RefreshAsync(forceFullRefresh: false, cancellationToken);

    public async Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(
        bool forceFullRefresh,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            SetScanning(true);

            var adbInfo = _toolRegistry.Get(ToolKind.Adb);
            var fbInfo = _toolRegistry.Get(ToolKind.Fastboot);
            if (adbInfo.Status == ToolStatus.NotChecked && fbInfo.Status == ToolStatus.NotChecked)
            {
                await _toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                adbInfo = _toolRegistry.Get(ToolKind.Adb);
                fbInfo = _toolRegistry.Get(ToolKind.Fastboot);
            }

            var now = _timeProvider.GetUtcNow();
            var fastbootReady = _fastbootClient is not null && fbInfo.IsAvailable;

            if (!adbInfo.IsAvailable && !fastbootReady)
            {
                var toolError = new ErrorInfo(
                    adbInfo.Status is ToolStatus.Invalid or ToolStatus.ConfiguredPathInvalid
                        ? ErrorCode.ToolInvalid
                        : ErrorCode.ToolNotFound,
                    adbInfo.Message ?? "ADB executable is not available.",
                    adbInfo.TechnicalDetails);

                var endedOnToolMissing = ApplyEmptyScan(now, stopwatch.Elapsed, toolError);
                await PersistSessionEventsQuietlyAsync([], [], endedOnToolMissing, cancellationToken).ConfigureAwait(false);
                return Result<IReadOnlyList<AndroidDevice>>.Failure(toolError);
            }

            var hydrated = new List<AndroidDevice>();
            ErrorInfo? primaryError = null;
            var activeAdbSerials = new HashSet<string>(StringComparer.Ordinal);
            var activeFastbootSerials = new HashSet<string>(StringComparer.Ordinal);

            // 1. Enumerate ADB transports when ADB is available.
            if (adbInfo.IsAvailable)
            {
                await EnsureMdnsCheckedAsync(cancellationToken).ConfigureAwait(false);

                var adbListResult = await _adbClient.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
                if (!adbListResult.IsSuccess)
                {
                    primaryError = adbListResult.Error;
                }
                else
                {
                    foreach (var entry in adbListResult.Value)
                    {
                        activeAdbSerials.Add(entry.Serial);
                        var device = await HydrateAdbDeviceAsync(entry, now, forceFullRefresh, cancellationToken).ConfigureAwait(false);
                        hydrated.Add(device);
                    }
                }
            }

            // 2. Enumerate Fastboot transports when Fastboot is available.
            if (fastbootReady)
            {
                var fbListResult = await _fastbootClient!.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
                if (fbListResult.IsSuccess)
                {
                    var seenSerials = new HashSet<string>(hydrated.Select(d => d.Serial), StringComparer.Ordinal);
                    foreach (var fbEntry in fbListResult.Value)
                    {
                        if (!seenSerials.Add(fbEntry.Serial))
                        {
                            continue;
                        }

                        activeFastbootSerials.Add(fbEntry.Serial);
                        var fbDevice = await HydrateFastbootDeviceAsync(fbEntry, now, forceFullRefresh, cancellationToken).ConfigureAwait(false);
                        hydrated.Add(fbDevice);
                    }
                }
                else if (primaryError is null && !adbInfo.IsAvailable)
                {
                    primaryError = fbListResult.Error;
                }
            }

            if (primaryError is not null && hydrated.Count == 0)
            {
                var endedOnError = ApplyEmptyScan(now, stopwatch.Elapsed, primaryError);
                await PersistSessionEventsQuietlyAsync([], [], endedOnError, cancellationToken).ConfigureAwait(false);
                return Result<IReadOnlyList<AndroidDevice>>.Failure(primaryError);
            }

            List<DeviceSession> startedSessions = [];
            List<DeviceSession> updatedSessions = [];
            List<DeviceSession> endedSessions = [];

            lock (_stateLock)
            {
                PruneDisconnectedCachesLocked(activeAdbSerials, activeFastbootSerials);
                UpdateSessionsLocked(hydrated, now, startedSessions, updatedSessions, endedSessions);
                _devices = hydrated;

                if (_selectedSerial is null || !_devices.Any(d => string.Equals(d.Serial, _selectedSerial, StringComparison.Ordinal)))
                {
                    _selectedSerial = (_devices.FirstOrDefault(d => d.Status == DeviceStatus.Online)
                        ?? _devices.FirstOrDefault())?.Serial;
                }

                _isScanning = false;
                _lastScan = new ScanSummary
                {
                    CompletedAt = _timeProvider.GetUtcNow(),
                    Duration = stopwatch.Elapsed,
                    Succeeded = primaryError is null,
                    Error = primaryError,
                };
            }

            await PersistSessionEventsQuietlyAsync(startedSessions, updatedSessions, endedSessions, cancellationToken)
                .ConfigureAwait(false);

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result<IReadOnlyList<AndroidDevice>>.Success(hydrated);
        }
        catch (OperationCanceledException)
        {
            SetScanning(false);
            throw;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default)
    {
        var adbInfo = _toolRegistry.Get(ToolKind.Adb);
        if (!adbInfo.IsAvailable)
        {
            return Result<IReadOnlyList<MdnsWirelessService>>.Failure(
                ErrorCode.ToolNotFound,
                "ADB must be available to discover Wireless Debugging mDNS services.");
        }

        await EnsureMdnsCheckedAsync(cancellationToken).ConfigureAwait(false);
        var res = await _adbClient.ListMdnsServicesAsync(cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            return res;
        }

        lock (_stateLock)
        {
            _wirelessServices = [.. res.Value];
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return res;
    }

    public async Task<IReadOnlyList<DeviceSession>> GetRecentSessionsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var persisted = await _deviceRepository.GetRecentSessionsAsync(limit, cancellationToken).ConfigureAwait(false);
            if (persisted.Count > 0)
            {
                return persisted;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not query persisted device sessions; falling back to in-memory sessions.");
        }

        lock (_stateLock)
        {
            return [.. _activeSessions.Values, .. _completedSessions];
        }
    }

    public void Dispose()
    {
        _toolRegistry.ToolsChanged -= OnToolsChanged;
        if (_adbDeviceTracker is not null)
        {
            _adbDeviceTracker.TrackingStateChanged -= OnTrackingStateChanged;
        }

        _refreshGate.Dispose();
    }

    private void OnTrackingStateChanged(object? sender, bool e) =>
        StateChanged?.Invoke(this, EventArgs.Empty);

    private void OnToolsChanged(object? sender, EventArgs e)
    {
        lock (_stateLock)
        {
            _mdnsChecked = false;
            _mdnsSupported = null;
            _mdnsVersion = null;
            _adbSessionCache.Clear();
            _fastbootSessionCache.Clear();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task EnsureMdnsCheckedAsync(CancellationToken cancellationToken)
    {
        lock (_stateLock)
        {
            if (_mdnsChecked)
            {
                return;
            }
        }

        var check = await _adbClient.CheckMdnsAsync(cancellationToken).ConfigureAwait(false);
        lock (_stateLock)
        {
            _mdnsChecked = true;
            _mdnsSupported = check.IsSuccess;
            _mdnsVersion = check.IsSuccess ? check.Value : null;
        }
    }

    private void SetScanning(bool isScanning)
    {
        lock (_stateLock)
        {
            _isScanning = isScanning;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private List<DeviceSession> ApplyEmptyScan(DateTimeOffset now, TimeSpan duration, ErrorInfo error)
    {
        var ended = new List<DeviceSession>();
        lock (_stateLock)
        {
            _adbSessionCache.Clear();
            _fastbootSessionCache.Clear();
            UpdateSessionsLocked([], now, started: null, updated: null, ended: ended);
            _devices = [];
            _selectedSerial = null;
            _isScanning = false;
            _lastScan = new ScanSummary
            {
                CompletedAt = now,
                Duration = duration,
                Succeeded = false,
                Error = error,
            };
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return ended;
    }

    private void PruneDisconnectedCachesLocked(
        HashSet<string> activeAdbSerials,
        HashSet<string> activeFastbootSerials)
    {
        foreach (var serial in _adbSessionCache.Keys.ToArray())
        {
            if (!activeAdbSerials.Contains(serial))
            {
                _adbSessionCache.Remove(serial);
            }
        }

        foreach (var serial in _fastbootSessionCache.Keys.ToArray())
        {
            if (!activeFastbootSerials.Contains(serial))
            {
                _fastbootSessionCache.Remove(serial);
            }
        }
    }

    private async Task<AndroidDevice> HydrateAdbDeviceAsync(
        DeviceListEntry entry,
        DateTimeOffset now,
        bool forceFullRefresh,
        CancellationToken cancellationToken)
    {
        var (connectionType, inferred) = ConnectionClassifier.Classify(entry);
        var transportId = entry.GetAttribute("transport_id");

        CachedAdbSession? cached;
        lock (_stateLock)
        {
            _adbSessionCache.TryGetValue(entry.Serial, out cached);
        }

        var sessionMatches = cached is not null
            && cached.Status == entry.Status
            && cached.Mode == entry.Mode
            && cached.ConnectionType == connectionType
            && string.Equals(cached.TransportId, transportId, StringComparison.Ordinal);

        if (cached is not null && !sessionMatches)
        {
            // Device status, mode, transport, or transport_id changed — invalidate stale session cache immediately.
            lock (_stateLock)
            {
                _adbSessionCache.Remove(entry.Serial);
            }

            cached = null;
        }

        KnownDevice? existing = null;
        if (cached is null)
        {
            try
            {
                existing = await _deviceRepository.GetAsync(entry.Serial, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read persisted device record for {MaskedSerial}.", SerialMasker.Mask(entry.Serial));
            }
        }

        var firstSeen = cached?.FirstSeen ?? existing?.FirstSeen ?? now;
        DeviceInfo? info = null;
        ErrorInfo? infoError = null;
        var shouldPersistKnownDevice = cached is null || forceFullRefresh;

        if (entry.Status == DeviceStatus.Online
            && entry.Mode == DeviceMode.System
            && DeviceSerial.TryCreate(entry.Serial, out var validatedSerial))
        {
            if (!forceFullRefresh
                && cached is not null
                && cached.Info is not null
                && (now - cached.LastVolatileRefreshAt) < _volatileTelemetryTtl)
            {
                // Steady-state cache hit: reuse both immutable properties and fresh volatile telemetry (zero shell spawns).
                info = cached.Info;
            }
            else if (!forceFullRefresh && cached is not null && cached.StaticProperties.Count > 0)
            {
                // Static session cache hit, volatile telemetry TTL expired: refresh only volatile metrics (skip getprop/uname/device_name).
                var (battery, storage, sharedStorage, uptime, warnings) = await FetchVolatileTelemetryAsync(validatedSerial.Value, cancellationToken)
                    .ConfigureAwait(false);

                info = DeviceInfoMapper.Map(
                    cached.StaticProperties,
                    battery,
                    storage,
                    cached.UserDeviceName,
                    uptime,
                    warnings,
                    now,
                    sharedStorage,
                    cached.KernelVersion);

                var updatedCache = cached with
                {
                    Info = info,
                    LastVolatileRefreshAt = now,
                };
                lock (_stateLock)
                {
                    _adbSessionCache[entry.Serial] = updatedCache;
                }
            }
            else
            {
                // Full session hydration (initial connect, mode/transport change, reconnect, or explicit forceFullRefresh).
                var propsResult = await _adbClient.GetPropertiesAsync(validatedSerial.Value, cancellationToken).ConfigureAwait(false);
                if (!propsResult.IsSuccess)
                {
                    infoError = propsResult.Error;
                }
                else
                {
                    var volatileTask = FetchVolatileTelemetryAsync(validatedSerial.Value, cancellationToken);
                    var nameTask = _adbClient.GetUserDeviceNameAsync(validatedSerial.Value, cancellationToken);
                    var kernelTask = _adbClient.GetKernelVersionAsync(validatedSerial.Value, cancellationToken);

                    await Task.WhenAll(volatileTask, nameTask, kernelTask).ConfigureAwait(false);

                    var (battery, storage, sharedStorage, uptime, warnings) = await volatileTask.ConfigureAwait(false);
                    var nameRes = await nameTask.ConfigureAwait(false);
                    var kernelRes = await kernelTask.ConfigureAwait(false);

                    var userDeviceName = nameRes.IsSuccess ? nameRes.Value : null;
                    var kernelVersion = kernelRes.IsSuccess ? kernelRes.Value : null;

                    info = DeviceInfoMapper.Map(
                        propsResult.Value,
                        battery,
                        storage,
                        userDeviceName,
                        uptime,
                        warnings,
                        now,
                        sharedStorage,
                        kernelVersion);

                    var newCache = new CachedAdbSession(
                        entry.Status,
                        entry.Mode,
                        connectionType,
                        transportId,
                        firstSeen,
                        propsResult.Value,
                        userDeviceName,
                        kernelVersion,
                        info,
                        now);

                    lock (_stateLock)
                    {
                        _adbSessionCache[entry.Serial] = newCache;
                    }

                    shouldPersistKnownDevice = true;
                }
            }
        }
        else if (cached is not null)
        {
            // Device is not Online+System (e.g. Offline, Unauthorized, Recovery, Sideload) — ensure no stale System cache lingers.
            lock (_stateLock)
            {
                _adbSessionCache.Remove(entry.Serial);
            }
        }

        var device = new AndroidDevice
        {
            Serial = entry.Serial,
            Engine = DeviceEngine.Adb,
            Status = entry.Status,
            Mode = entry.Mode,
            ConnectionType = connectionType,
            ConnectionTypeInferred = inferred,
            RawState = entry.RawState,
            StateMessage = entry.StateMessage,
            ListingModel = entry.GetAttribute("model"),
            ListingProduct = entry.GetAttribute("product"),
            ListingDevice = entry.GetAttribute("device"),
            TransportId = transportId,
            UsbPath = entry.GetAttribute("usb"),
            Info = info,
            InfoError = infoError,
            FirstSeen = firstSeen,
            LastSeen = now,
        };

        if (shouldPersistKnownDevice)
        {
            await PersistKnownDeviceQuietlyAsync(device, existing, firstSeen, now, cancellationToken).ConfigureAwait(false);
        }

        return device;
    }

    private async Task<(BatteryInfo? Battery, StorageInfo? Storage, StorageInfo? SharedStorage, TimeSpan? Uptime, List<string> Warnings)> FetchVolatileTelemetryAsync(
        DeviceSerial serial,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var batteryTask = _adbClient.GetBatteryAsync(serial, cancellationToken);
        var storageTask = _adbClient.GetStorageAsync(serial, cancellationToken);
        var sharedStorageTask = _adbClient.GetSharedStorageAsync(serial, cancellationToken);
        var uptimeTask = _adbClient.GetUptimeAsync(serial, cancellationToken);

        await Task.WhenAll(batteryTask, storageTask, sharedStorageTask, uptimeTask).ConfigureAwait(false);

        var batteryRes = await batteryTask.ConfigureAwait(false);
        if (!batteryRes.IsSuccess)
        {
            warnings.Add($"Battery telemetry unavailable: {batteryRes.Error.Message}");
        }

        var storageRes = await storageTask.ConfigureAwait(false);
        if (!storageRes.IsSuccess)
        {
            warnings.Add($"Internal storage telemetry unavailable: {storageRes.Error.Message}");
        }

        var sharedStorageRes = await sharedStorageTask.ConfigureAwait(false);
        var uptimeRes = await uptimeTask.ConfigureAwait(false);

        return (
            batteryRes.IsSuccess ? batteryRes.Value : null,
            storageRes.IsSuccess ? storageRes.Value : null,
            sharedStorageRes.IsSuccess ? sharedStorageRes.Value : null,
            uptimeRes.IsSuccess ? uptimeRes.Value : null,
            warnings);
    }

    private async Task<AndroidDevice> HydrateFastbootDeviceAsync(
        FastbootDeviceEntry entry,
        DateTimeOffset now,
        bool forceFullRefresh,
        CancellationToken cancellationToken)
    {
        var usbAttr = entry.GetAttribute("usb");
        CachedFastbootSession? cached;
        lock (_stateLock)
        {
            _fastbootSessionCache.TryGetValue(entry.Serial, out cached);
        }

        var sessionMatches = cached is not null
            && cached.Status == entry.Status
            && cached.RawMode == entry.RawMode
            && string.Equals(cached.UsbPath, usbAttr, StringComparison.Ordinal);

        if (cached is not null && !sessionMatches)
        {
            lock (_stateLock)
            {
                _fastbootSessionCache.Remove(entry.Serial);
            }

            cached = null;
        }

        KnownDevice? existing = null;
        if (cached is null)
        {
            try
            {
                existing = await _deviceRepository.GetAsync(entry.Serial, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read persisted Fastboot device record for {MaskedSerial}.", SerialMasker.Mask(entry.Serial));
            }
        }

        var firstSeen = cached?.FirstSeen ?? existing?.FirstSeen ?? now;
        FastbootDeviceInfo? fbInfo = null;
        ErrorInfo? infoError = null;
        var mode = entry.Mode;
        var shouldPersistKnownDevice = cached is null || forceFullRefresh;

        if (entry.Status == DeviceStatus.Online && DeviceSerial.TryCreate(entry.Serial, out var validatedSerial))
        {
            if (!forceFullRefresh && cached is not null && cached.Info is not null)
            {
                fbInfo = cached.Info;
                mode = cached.ResolvedMode;
            }
            else
            {
                var infoRes = await _fastbootClient!.GetBootloaderInfoAsync(validatedSerial.Value, cancellationToken).ConfigureAwait(false);
                if (infoRes.IsSuccess)
                {
                    fbInfo = infoRes.Value;
                    if (fbInfo.IsUserspaceFastbootd == true)
                    {
                        mode = DeviceMode.Fastbootd;
                    }

                    lock (_stateLock)
                    {
                        _fastbootSessionCache[entry.Serial] = new CachedFastbootSession(
                            entry.Status,
                            entry.RawMode,
                            mode,
                            usbAttr,
                            firstSeen,
                            fbInfo);
                    }

                    shouldPersistKnownDevice = true;
                }
                else
                {
                    infoError = infoRes.Error;
                }
            }
        }

        var device = new AndroidDevice
        {
            Serial = entry.Serial,
            Engine = DeviceEngine.Fastboot,
            Status = entry.Status,
            Mode = mode,
            ConnectionType = ConnectionType.Usb,
            ConnectionTypeInferred = string.IsNullOrWhiteSpace(usbAttr),
            RawState = entry.RawMode,
            ListingProduct = fbInfo?.Product,
            UsbPath = usbAttr,
            FastbootInfo = fbInfo,
            InfoError = infoError,
            FirstSeen = firstSeen,
            LastSeen = now,
        };

        if (shouldPersistKnownDevice)
        {
            await PersistKnownDeviceQuietlyAsync(device, existing, firstSeen, now, cancellationToken).ConfigureAwait(false);
        }

        return device;
    }

    private async Task PersistKnownDeviceQuietlyAsync(
        AndroidDevice device,
        KnownDevice? existing,
        DateTimeOffset firstSeen,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (device.Status == DeviceStatus.NoPermissions && device.Serial.StartsWith("fastboot-", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _deviceRepository.UpsertAsync(
                new KnownDevice
                {
                    Serial = device.Serial,
                    Model = device.Info?.Model ?? device.FastbootInfo?.Product ?? device.ListingModel?.Replace('_', ' ') ?? existing?.Model,
                    Manufacturer = device.Info?.Manufacturer ?? existing?.Manufacturer,
                    AndroidVersion = device.Info?.AndroidVersion ?? existing?.AndroidVersion,
                    FirstSeen = firstSeen,
                    LastSeen = now,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist known device metadata for {MaskedSerial}.", SerialMasker.Mask(device.Serial));
        }
    }

    private void UpdateSessionsLocked(
        IReadOnlyList<AndroidDevice> currentDevices,
        DateTimeOffset now,
        List<DeviceSession>? started,
        List<DeviceSession>? updated,
        List<DeviceSession>? ended)
    {
        var currentSerials = new HashSet<string>(currentDevices.Select(d => d.Serial), StringComparer.Ordinal);

        foreach (var kvp in _activeSessions.ToArray())
        {
            if (!currentSerials.Contains(kvp.Key))
            {
                _activeSessions.Remove(kvp.Key);
                var finished = kvp.Value with { DisconnectedAt = now, LastStatus = DeviceStatus.Disconnected };
                _completedSessions.Insert(0, finished);
                if (_completedSessions.Count > 50)
                {
                    _completedSessions.RemoveAt(_completedSessions.Count - 1);
                }

                ended?.Add(finished);
                _logger.LogInformation("Device disconnected: {MaskedSerial}.", SerialMasker.Mask(kvp.Key));
            }
        }

        foreach (var device in currentDevices)
        {
            if (_activeSessions.TryGetValue(device.Serial, out var active))
            {
                var changed = active.LastStatus != device.Status
                    || active.LastMode != device.Mode
                    || active.ConnectionType != device.ConnectionType;

                if (active.LastStatus != device.Status || active.LastMode != device.Mode)
                {
                    _logger.LogInformation(
                        "Device {MaskedSerial} state changed from {OldStatus}/{OldMode} to {NewStatus}/{NewMode} ({Engine}).",
                        SerialMasker.Mask(device.Serial),
                        active.LastStatus,
                        active.LastMode,
                        device.Status,
                        device.Mode,
                        device.Engine);
                }

                var updatedSession = active with
                {
                    LastStatus = device.Status,
                    LastMode = device.Mode,
                    ConnectionType = device.ConnectionType,
                };
                _activeSessions[device.Serial] = updatedSession;
                if (changed)
                {
                    updated?.Add(updatedSession);
                }
            }
            else
            {
                var createdSession = new DeviceSession
                {
                    Id = Guid.NewGuid(),
                    Serial = device.Serial,
                    ConnectedAt = now,
                    LastStatus = device.Status,
                    LastMode = device.Mode,
                    ConnectionType = device.ConnectionType,
                };
                _activeSessions[device.Serial] = createdSession;
                started?.Add(createdSession);

                _logger.LogInformation(
                    "Device connected via {Engine}: {MaskedSerial} ({Status}, Mode={Mode}, Transport={Transport}).",
                    device.Engine,
                    SerialMasker.Mask(device.Serial),
                    device.Status,
                    device.Mode,
                    device.ConnectionType);
            }
        }
    }

    private async Task PersistSessionEventsQuietlyAsync(
        IReadOnlyList<DeviceSession> started,
        IReadOnlyList<DeviceSession> updated,
        IReadOnlyList<DeviceSession> ended,
        CancellationToken cancellationToken)
    {
        if (started.Count == 0 && updated.Count == 0 && ended.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var session in started)
            {
                await _deviceRepository.RecordSessionStartAsync(session, cancellationToken).ConfigureAwait(false);
            }

            foreach (var session in updated)
            {
                await _deviceRepository.UpdateSessionStateAsync(session, cancellationToken).ConfigureAwait(false);
            }

            foreach (var session in ended)
            {
                await _deviceRepository.RecordSessionEndAsync(
                    session.Id,
                    session.DisconnectedAt ?? _timeProvider.GetUtcNow(),
                    session.LastStatus,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not persist device session history entries to SQLite.");
        }
    }

    private sealed record CachedAdbSession(
        DeviceStatus Status,
        DeviceMode Mode,
        ConnectionType ConnectionType,
        string? TransportId,
        DateTimeOffset FirstSeen,
        IReadOnlyList<DeviceProperty> StaticProperties,
        string? UserDeviceName,
        string? KernelVersion,
        DeviceInfo? Info,
        DateTimeOffset LastVolatileRefreshAt);

    private sealed record CachedFastbootSession(
        DeviceStatus Status,
        string RawMode,
        DeviceMode ResolvedMode,
        string? UsbPath,
        DateTimeOffset FirstSeen,
        FastbootDeviceInfo? Info);
}
