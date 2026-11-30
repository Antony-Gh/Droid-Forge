using System.Diagnostics;
using DroidLab.Core.Entities;
using DroidLab.Core.Enums;
using DroidLab.Core.Interfaces;
using DroidLab.Core.Models;
using DroidLab.Core.Results;
using DroidLab.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DroidLab.Application.Services;

/// <summary>
/// Maintains the live connected-device inventory, active device selection, session tracking,
/// and overall <see cref="ConnectionState"/>.
/// </summary>
public interface IDeviceRegistry
{
    IReadOnlyList<AndroidDevice> Devices { get; }

    AndroidDevice? SelectedDevice { get; }

    ConnectionState ConnectionState { get; }

    IReadOnlyList<DeviceSession> Sessions { get; }

    event EventHandler? StateChanged;

    void SelectDevice(string? serial);

    Task<Result<IReadOnlyList<AndroidDevice>>> RefreshAsync(CancellationToken cancellationToken = default);
}

public sealed class DeviceRegistryService : IDeviceRegistry, IDisposable
{
    private readonly IAdbClient _adbClient;
    private readonly IToolRegistry _toolRegistry;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ILogger<DeviceRegistryService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private List<AndroidDevice> _devices = [];
    private readonly Dictionary<string, DeviceSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly List<DeviceSession> _completedSessions = [];
    private string? _selectedSerial;
    private bool _isScanning;
    private ScanSummary _lastScan = ScanSummary.None;

    public DeviceRegistryService(
        IAdbClient adbClient,
        IToolRegistry toolRegistry,
        IDeviceRepository deviceRepository,
        ILogger<DeviceRegistryService> logger,
        TimeProvider? timeProvider = null)
    {
        _adbClient = adbClient ?? throw new ArgumentNullException(nameof(adbClient));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;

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
            if (adbInfo.Status == ToolStatus.NotChecked)
            {
                await _toolRegistry.DetectAsync(cancellationToken).ConfigureAwait(false);
                adbInfo = _toolRegistry.Get(ToolKind.Adb);
            }

            var now = _timeProvider.GetUtcNow();
            if (!adbInfo.IsAvailable)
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

            var listResult = await _adbClient.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
            if (!listResult.IsSuccess)
            {
                ApplyEmptyScan(now, stopwatch.Elapsed, listResult.Error);
                return Result<IReadOnlyList<AndroidDevice>>.Failure(listResult.Error);
            }

            var hydrated = new List<AndroidDevice>(listResult.Value.Count);
            foreach (var entry in listResult.Value)
            {
                var device = await HydrateDeviceAsync(entry, now, cancellationToken).ConfigureAwait(false);
                hydrated.Add(device);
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
                    Succeeded = true,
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

    public void Dispose()
    {
        _toolRegistry.ToolsChanged -= OnToolsChanged;
        _refreshGate.Dispose();
    }

    private void OnToolsChanged(object? sender, EventArgs e) =>
        StateChanged?.Invoke(this, EventArgs.Empty);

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

    private async Task<AndroidDevice> HydrateDeviceAsync(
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
                var nameTask = _adbClient.GetUserDeviceNameAsync(validatedSerial.Value, cancellationToken);
                var uptimeTask = _adbClient.GetUptimeAsync(validatedSerial.Value, cancellationToken);

                await Task.WhenAll(batteryTask, storageTask, nameTask, uptimeTask).ConfigureAwait(false);

                var batteryRes = await batteryTask.ConfigureAwait(false);
                if (!batteryRes.IsSuccess)
                {
                    warnings.Add($"Battery telemetry unavailable: {batteryRes.Error.Message}");
                }

                var storageRes = await storageTask.ConfigureAwait(false);
                if (!storageRes.IsSuccess)
                {
                    warnings.Add($"Storage telemetry unavailable: {storageRes.Error.Message}");
                }

                var nameRes = await nameTask.ConfigureAwait(false);
                var uptimeRes = await uptimeTask.ConfigureAwait(false);

                info = DeviceInfoMapper.Map(
                    propsResult.Value,
                    batteryRes.IsSuccess ? batteryRes.Value : null,
                    storageRes.IsSuccess ? storageRes.Value : null,
                    nameRes.IsSuccess ? nameRes.Value : null,
                    uptimeRes.IsSuccess ? uptimeRes.Value : null,
                    warnings,
                    now);
            }
        }

        var device = new AndroidDevice
        {
            Serial = entry.Serial,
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

        try
        {
            await _deviceRepository.UpsertAsync(
                new KnownDevice
                {
                    Serial = device.Serial,
                    Model = device.Info?.Model ?? device.ListingModel?.Replace('_', ' ') ?? existing?.Model,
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

        return device;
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
                        "Device {MaskedSerial} state changed from {OldStatus}/{OldMode} to {NewStatus}/{NewMode}.",
                        SerialMasker.Mask(device.Serial),
                        active.LastStatus,
                        active.LastMode,
                        device.Status,
                        device.Mode);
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
                    "Device connected: {MaskedSerial} ({Status}, Mode={Mode}, Transport={Transport}).",
                    SerialMasker.Mask(device.Serial),
                    device.Status,
                    device.Mode,
                    device.ConnectionType);
            }
        }
    }
}
