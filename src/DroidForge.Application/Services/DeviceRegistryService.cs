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
/// active device selection, session tracking, mDNS discovery state, and overall <see cref="ConnectionState"/>.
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

    Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<MdnsWirelessService>>> RefreshWirelessServicesAsync(CancellationToken cancellationToken = default);
}

public sealed class DeviceRegistryService : IDeviceRegistry, IDisposable
{
    private readonly IAdbClient _adbClient;
    private readonly IFastbootClient? _fastbootClient;
    private readonly IUsbMonitor? _usbMonitor;
    private readonly IToolRegistry _toolRegistry;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ILogger<DeviceRegistryService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private List<AndroidDevice> _devices = [];
    private List<MdnsWirelessService> _wirelessServices = [];
    private readonly Dictionary<string, DeviceSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly List<DeviceSession> _completedSessions = [];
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
        IUsbMonitor? usbMonitor = null)
    {
        _adbClient = adbClient ?? throw new ArgumentNullException(nameof(adbClient));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _fastbootClient = fastbootClient;
        _usbMonitor = usbMonitor;

        _toolRegistry.ToolsChanged += OnToolsChanged;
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
                    TotalConnectedDevices = _devices.Count(d => d.IsConnected),
                    AuthorizedDevices = _devices.Count(d => d.Status == DeviceStatus.Online),
                    UnauthorizedDevices = _devices.Count(d => d.Status is DeviceStatus.Unauthorized or DeviceStatus.Authorizing),
                    OfflineDevices = _devices.Count(d => d.Status == DeviceStatus.Offline),
                    PermissionBlockedDevices = _devices.Count(d => d.Status == DeviceStatus.NoPermissions),
                    FastbootDevices = _devices.Count(d => d.Engine == DeviceEngine.Fastboot || d.Mode is DeviceMode.Bootloader or DeviceMode.Fastbootd),
                    RecoveryOrSideloadDevices = _devices.Count(d => d.Mode is DeviceMode.Recovery or DeviceMode.Sideload or DeviceMode.Rescue),
                    IsUsbMonitorActive = _usbMonitor?.IsNativeMonitoringActive ?? false,
                    UsbMonitorDescription = _usbMonitor?.MechanismDescription ?? "Periodic Polling",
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

    public async Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default)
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

                ApplyEmptyScan(now, stopwatch.Elapsed, toolError);
                return Result<IReadOnlyList<AndroidDevice>>.Failure(toolError);
            }

            var hydrated = new List<AndroidDevice>();
            ErrorInfo? primaryError = null;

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
                        var device = await HydrateAdbDeviceAsync(entry, now, cancellationToken).ConfigureAwait(false);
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

                        var fbDevice = await HydrateFastbootDeviceAsync(fbEntry, now, cancellationToken).ConfigureAwait(false);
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
                ApplyEmptyScan(now, stopwatch.Elapsed, primaryError);
                return Result<IReadOnlyList<AndroidDevice>>.Failure(primaryError);
            }

            lock (_stateLock)
            {
                UpdateSessionsLocked(hydrated, now);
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

    public void Dispose()
    {
        _toolRegistry.ToolsChanged -= OnToolsChanged;
        _refreshGate.Dispose();
    }

    private void OnToolsChanged(object? sender, EventArgs e)
    {
        lock (_stateLock)
        {
            _mdnsChecked = false;
            _mdnsSupported = null;
            _mdnsVersion = null;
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

    private void ApplyEmptyScan(DateTimeOffset now, TimeSpan duration, ErrorInfo error)
    {
        lock (_stateLock)
        {
            UpdateSessionsLocked([], now);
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
    }

    private async Task<AndroidDevice> HydrateAdbDeviceAsync(
        DeviceListEntry entry,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (connectionType, inferred) = ConnectionClassifier.Classify(entry);

        KnownDevice? existing = null;
        try
        {
            existing = await _deviceRepository.GetAsync(entry.Serial, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read persisted device record for {MaskedSerial}.", SerialMasker.Mask(entry.Serial));
        }

        var firstSeen = existing?.FirstSeen ?? now;
        DeviceInfo? info = null;
        ErrorInfo? infoError = null;

        if (entry.Status == DeviceStatus.Online
            && entry.Mode == DeviceMode.System
            && DeviceSerial.TryCreate(entry.Serial, out var validatedSerial))
        {
            var propsResult = await _adbClient.GetPropertiesAsync(validatedSerial.Value, cancellationToken).ConfigureAwait(false);
            if (!propsResult.IsSuccess)
            {
                infoError = propsResult.Error;
            }
            else
            {
                var warnings = new List<string>();
                var batteryTask = _adbClient.GetBatteryAsync(validatedSerial.Value, cancellationToken);
                var storageTask = _adbClient.GetStorageAsync(validatedSerial.Value, cancellationToken);
                var sharedStorageTask = _adbClient.GetSharedStorageAsync(validatedSerial.Value, cancellationToken);
                var nameTask = _adbClient.GetUserDeviceNameAsync(validatedSerial.Value, cancellationToken);
                var kernelTask = _adbClient.GetKernelVersionAsync(validatedSerial.Value, cancellationToken);
                var uptimeTask = _adbClient.GetUptimeAsync(validatedSerial.Value, cancellationToken);

                await Task.WhenAll(batteryTask, storageTask, sharedStorageTask, nameTask, kernelTask, uptimeTask)
                    .ConfigureAwait(false);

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
                var nameRes = await nameTask.ConfigureAwait(false);
                var kernelRes = await kernelTask.ConfigureAwait(false);
                var uptimeRes = await uptimeTask.ConfigureAwait(false);

                info = DeviceInfoMapper.Map(
                    propsResult.Value,
                    batteryRes.IsSuccess ? batteryRes.Value : null,
                    storageRes.IsSuccess ? storageRes.Value : null,
                    nameRes.IsSuccess ? nameRes.Value : null,
                    uptimeRes.IsSuccess ? uptimeRes.Value : null,
                    warnings,
                    now,
                    sharedStorageRes.IsSuccess ? sharedStorageRes.Value : null,
                    kernelRes.IsSuccess ? kernelRes.Value : null);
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
            TransportId = entry.GetAttribute("transport_id"),
            UsbPath = entry.GetAttribute("usb"),
            Info = info,
            InfoError = infoError,
            FirstSeen = firstSeen,
            LastSeen = now,
        };

        await PersistKnownDeviceQuietlyAsync(device, existing, firstSeen, now, cancellationToken).ConfigureAwait(false);
        return device;
    }

    private async Task<AndroidDevice> HydrateFastbootDeviceAsync(
        FastbootDeviceEntry entry,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        KnownDevice? existing = null;
        try
        {
            existing = await _deviceRepository.GetAsync(entry.Serial, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read persisted Fastboot device record for {MaskedSerial}.", SerialMasker.Mask(entry.Serial));
        }

        var firstSeen = existing?.FirstSeen ?? now;
        FastbootDeviceInfo? fbInfo = null;
        ErrorInfo? infoError = null;
        var mode = entry.Mode;

        if (entry.Status == DeviceStatus.Online && DeviceSerial.TryCreate(entry.Serial, out var validatedSerial))
        {
            var infoRes = await _fastbootClient!.GetBootloaderInfoAsync(validatedSerial.Value, cancellationToken).ConfigureAwait(false);
            if (infoRes.IsSuccess)
            {
                fbInfo = infoRes.Value;
                if (fbInfo.IsUserspaceFastbootd == true)
                {
                    mode = DeviceMode.Fastbootd;
                }
            }
            else
            {
                infoError = infoRes.Error;
            }
        }

        var usbAttr = entry.GetAttribute("usb");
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

        await PersistKnownDeviceQuietlyAsync(device, existing, firstSeen, now, cancellationToken).ConfigureAwait(false);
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

    private void UpdateSessionsLocked(IReadOnlyList<AndroidDevice> currentDevices, DateTimeOffset now)
    {
        var currentSerials = new HashSet<string>(currentDevices.Select(d => d.Serial), StringComparer.Ordinal);

        foreach (var kvp in _activeSessions.ToArray())
        {
            if (!currentSerials.Contains(kvp.Key))
            {
                _activeSessions.Remove(kvp.Key);
                _completedSessions.Insert(0, kvp.Value with { DisconnectedAt = now, LastStatus = DeviceStatus.Disconnected });
                if (_completedSessions.Count > 50)
                {
                    _completedSessions.RemoveAt(_completedSessions.Count - 1);
                }

                _logger.LogInformation("Device disconnected: {MaskedSerial}.", SerialMasker.Mask(kvp.Key));
            }
        }

        foreach (var device in currentDevices)
        {
            if (_activeSessions.TryGetValue(device.Serial, out var active))
            {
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

                _activeSessions[device.Serial] = active with
                {
                    LastStatus = device.Status,
                    LastMode = device.Mode,
                    ConnectionType = device.ConnectionType,
                };
            }
            else
            {
                _activeSessions[device.Serial] = new DeviceSession
                {
                    Id = Guid.NewGuid(),
                    Serial = device.Serial,
                    ConnectedAt = now,
                    LastStatus = device.Status,
                    LastMode = device.Mode,
                    ConnectionType = device.ConnectionType,
                };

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
}
