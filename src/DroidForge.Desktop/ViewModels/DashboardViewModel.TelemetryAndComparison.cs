using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Navigation;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

public sealed record DashboardTelemetryTile(
    string RawSerial,
    string DisplayName,
    string SerialDisplay,
    string BatterySummary,
    string ThermalSummary,
    string StorageSummary,
    string TelemetrySource);

public sealed partial class DashboardViewModel
{
    private readonly Dictionary<string, CompanionDeviceTelemetry> _companionTelemetryCache = new(StringComparer.Ordinal);
    private IReadOnlyList<DeviceDiffRow> _allComparisonRows = [];

    [ObservableProperty]
    private bool _isRefreshingTelemetry;

    [ObservableProperty]
    private DeviceCardViewModel? _compareLeftDevice;

    [ObservableProperty]
    private DeviceCardViewModel? _compareRightDevice;

    [ObservableProperty]
    private bool _showComparisonDifferencesOnly;

    [ObservableProperty]
    private string _comparisonSummaryText = string.Empty;

    public ObservableCollection<DashboardTelemetryTile> LiveTelemetryTiles { get; } = [];

    public ObservableCollection<DeviceDiffRow> ComparisonRows { get; } = [];

    public bool HasLiveTelemetryTiles => LiveTelemetryTiles.Count > 0;

    public bool HasMultipleDevicesForComparison => DeviceCards.Count >= 2;

    public bool HasComparisonRows => ComparisonRows.Count > 0;

    public bool CanRefreshTelemetry => AuthorizedCount > 0 && !IsRefreshingTelemetry;

    partial void OnShowComparisonDifferencesOnlyChanged(bool value) => RebuildFilteredComparisonRows();
    partial void OnIsRefreshingTelemetryChanged(bool value) => RefreshDashboardTelemetryCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void OpenFileManager() => _workspace.NavigateTo(NavigationSectionId.FileManager);

    [RelayCommand]
    private void OpenAppManager() => _workspace.NavigateTo(NavigationSectionId.AppManager);

    [RelayCommand]
    private void OpenFirmwareCenter() => _workspace.NavigateTo(NavigationSectionId.FirmwareCenter);

    [RelayCommand]
    private void OpenDeviceMirrorTarget(string? rawSerial)
    {
        if (!string.IsNullOrWhiteSpace(rawSerial))
        {
            _deviceRegistry.SelectDevice(rawSerial);
        }

        _workspace.NavigateTo(NavigationSectionId.DeviceManager);
    }

    [RelayCommand(CanExecute = nameof(CanRefreshTelemetry))]
    public async Task RefreshDashboardTelemetryAsync()
    {
        if (IsRefreshingTelemetry)
        {
            return;
        }

        IsRefreshingTelemetry = true;
        try
        {
            var onlineAdb = _deviceRegistry.Devices
                .Where(d => d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System)
                .ToList();

            if (_companionSessionService is not null)
            {
                foreach (var dev in onlineAdb)
                {
                    try
                    {
                        var sessRes = await _companionSessionService.OpenVerifiedSessionAsync(dev.Serial).ConfigureAwait(true);
                        if (!sessRes.IsSuccess)
                        {
                            continue;
                        }

                        await using var session = sessRes.Value;
                        var telRes = await session.GetTelemetryAsync().ConfigureAwait(true);
                        if (telRes.IsSuccess)
                        {
                            _companionTelemetryCache[dev.Serial] = telRes.Value;
                        }
                    }
                    catch
                    {
                        // Non-fatal fallback to ADB device properties already shown in tiles.
                    }
                }
            }

            SynchronizeTelemetryTiles();
        }
        finally
        {
            IsRefreshingTelemetry = false;
        }
    }

    [RelayCommand]
    public void CompareDevices()
    {
        if (CompareLeftDevice is null || CompareRightDevice is null)
        {
            ComparisonRows.Clear();
            _allComparisonRows = [];
            ComparisonSummaryText = string.Empty;
            OnPropertyChanged(nameof(HasComparisonRows));
            return;
        }

        var report = DeviceDiffAdvisor.Compare(
            CompareLeftDevice.Device,
            CompareRightDevice.Device,
            _workspace.MaskSerialNumbers);
        _allComparisonRows = report.Rows;
        ComparisonSummaryText = report.Summary;
        RebuildFilteredComparisonRows();
    }

    private void SynchronizeTelemetryAndComparison()
    {
        SynchronizeTelemetryTiles();
        OnPropertyChanged(nameof(HasMultipleDevicesForComparison));
        OnPropertyChanged(nameof(CanRefreshTelemetry));
        RefreshDashboardTelemetryCommand.NotifyCanExecuteChanged();

        if (DeviceCards.Count >= 2)
        {
            CompareLeftDevice = DeviceCards.FirstOrDefault(c => c.Device.Serial == CompareLeftDevice?.Device.Serial) ?? DeviceCards[0];
            CompareRightDevice = DeviceCards.FirstOrDefault(c => c.Device.Serial == CompareRightDevice?.Device.Serial && c.Device.Serial != CompareLeftDevice.Device.Serial)
                ?? DeviceCards.FirstOrDefault(c => c.Device.Serial != CompareLeftDevice.Device.Serial)
                ?? DeviceCards[1];
            CompareDevices();
        }
        else
        {
            CompareLeftDevice = null;
            CompareRightDevice = null;
            _allComparisonRows = [];
            ComparisonRows.Clear();
            ComparisonSummaryText = string.Empty;
            OnPropertyChanged(nameof(HasComparisonRows));
        }
    }

    private void SynchronizeTelemetryTiles()
    {
        LiveTelemetryTiles.Clear();
        var mask = _workspace.MaskSerialNumbers;

        foreach (var dev in _deviceRegistry.Devices.Where(d => d.Status == DeviceStatus.Online))
        {
            if (_companionTelemetryCache.TryGetValue(dev.Serial, out var tel))
            {
                var tempPart = tel.BatteryTemperatureCelsius is { } t ? $" • {t:0.0} °C" : string.Empty;
                var freePart = tel.StorageTotalBytes > 0
                    ? $"{DisplayFormatters.FormatBytes(tel.StorageAvailableBytes)} free / {DisplayFormatters.FormatBytes(tel.StorageTotalBytes)}"
                    : (dev.Info?.Storage is { } st ? $"{DisplayFormatters.FormatBytes(st.AvailableBytes)} free" : "Unavailable");
                LiveTelemetryTiles.Add(new DashboardTelemetryTile(
                    dev.Serial,
                    dev.DisplayName,
                    mask ? SerialMasker.Mask(dev.Serial) : dev.Serial,
                    $"{tel.BatteryLevelPercent}% ({tel.BatteryStatus}, {tel.PluggedSource}{tempPart})",
                    tel.ThermalStatusLabel,
                    freePart,
                    "DFCP/1 Live"));
            }
            else
            {
                var batt = dev.Info?.Battery?.Percent is { } pct
                    ? $"{pct}% ({dev.Info.Battery.Status})"
                    : dev.Engine == DeviceEngine.Fastboot ? "Bootloader" : "Unavailable";
                var therm = dev.Info?.Battery?.TemperatureCelsius is { } temp ? $"{temp:0.0} °C" : "Nominal / ADB";
                var store = dev.Info?.Storage is { TotalBytes: > 0 } st
                    ? $"{DisplayFormatters.FormatBytes(st.AvailableBytes)} free / {DisplayFormatters.FormatBytes(st.TotalBytes)}"
                    : "Unavailable";

                LiveTelemetryTiles.Add(new DashboardTelemetryTile(
                    dev.Serial,
                    dev.DisplayName,
                    mask ? SerialMasker.Mask(dev.Serial) : dev.Serial,
                    batt,
                    therm,
                    store,
                    dev.Engine == DeviceEngine.Fastboot ? "Fastboot" : "ADB Poll"));
            }
        }

        OnPropertyChanged(nameof(HasLiveTelemetryTiles));
    }

    private void RebuildFilteredComparisonRows()
    {
        ComparisonRows.Clear();
        foreach (var row in _allComparisonRows)
        {
            if (ShowComparisonDifferencesOnly && !row.IsDifferent)
            {
                continue;
            }

            ComparisonRows.Add(row);
        }

        OnPropertyChanged(nameof(HasComparisonRows));
    }
}
