using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class FirmwareCenterViewModel : FeedbackViewModelBase, IDisposable
{
    private readonly IFirmwareCenterService _firmwareService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _filePicker;
    private readonly IUiDispatcher _dispatcher;
    private string? _activeSerial;
    private DeviceMode? _lastObservedMode;
    private bool _disposed;

    public FirmwareCenterViewModel(
        IFirmwareCenterService firmwareService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker filePicker,
        IUiDispatcher dispatcher)
    {
        _firmwareService = firmwareService ?? throw new ArgumentNullException(nameof(firmwareService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _isAdvancedMode = _workspace.IsAdvancedMode;
        _deviceRegistry.StateChanged += OnRegistryChanged;
        _workspace.ModeChanged += OnModeChanged;
        _workspace.SectionChanged += OnSectionChanged;

        SynchronizeDeviceState();
        _ = LoadLibraryAsync();
    }

    public ObservableCollection<FirmwarePackageRecord> Packages { get; } = [];
    public ObservableCollection<FirmwarePartitionEntry> InspectedPartitions { get; } = [];
    public ObservableCollection<FirmwareCompatibilityCheck> CompatibilityChecks { get; } = [];
    public ObservableCollection<FirmwareHistoryEntry> AuditHistory { get; } = [];

    [ObservableProperty]
    private string _deviceBannerText = "Connect a device (or inspect local archives offline). Flashing requires Bootloader/Fastbootd mode + Advanced Mode.";

    [ObservableProperty]
    private bool _hasTargetDevice;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _importArchivePath = string.Empty;

    [ObservableProperty]
    private string _importManufacturer = string.Empty;

    [ObservableProperty]
    private string _importModel = string.Empty;

    [ObservableProperty]
    private string _importVariant = string.Empty;

    [ObservableProperty]
    private string _importRegion = string.Empty;

    [ObservableProperty]
    private string _importBuildNumber = string.Empty;

    [ObservableProperty]
    private string _importExpectedSha256 = string.Empty;

    [ObservableProperty]
    private FirmwarePackageRecord? _selectedPackage;

    [ObservableProperty]
    private FirmwareArchiveInspection? _selectedInspection;

    [ObservableProperty]
    private FirmwareCompatibilityReport? _compatibilityReport;

    [ObservableProperty]
    private string _compatibilitySummary = "Select a local firmware package and run 11-Point Compatibility Validation.";

    public bool HasSelectedPackage => SelectedPackage is not null;
    public bool HasPackages => Packages.Count > 0;
    public bool CanInspectOrManage => HasSelectedPackage && !IsBusy;
    public bool CanImport => !IsBusy && !string.IsNullOrWhiteSpace(ImportArchivePath) && !string.IsNullOrWhiteSpace(ImportManufacturer) && !string.IsNullOrWhiteSpace(ImportModel);
    public bool CanValidate => !IsBusy && HasSelectedPackage && HasTargetDevice;
    public bool CanFlash => !IsBusy && HasSelectedPackage && HasTargetDevice && IsAdvancedMode && CompatibilityReport?.CanFlash == true;

    partial void OnImportArchivePathChanged(string value) => NotifyCommands();
    partial void OnImportManufacturerChanged(string value) => NotifyCommands();
    partial void OnImportModelChanged(string value) => NotifyCommands();
    partial void OnIsBusyChanged(bool value) => NotifyCommands();
    partial void OnHasTargetDeviceChanged(bool value) => NotifyCommands();
    partial void OnIsAdvancedModeChanged(bool value) => NotifyCommands();

    partial void OnSelectedPackageChanged(FirmwarePackageRecord? value)
    {
        InspectedPartitions.Clear();
        CompatibilityChecks.Clear();
        SelectedInspection = null;
        CompatibilityReport = null;
        CompatibilitySummary = value is null
            ? "Select a local firmware package to inspect partitions and run 11-point validation."
            : $"{value.Manufacturer} {value.Model} • Build {value.BuildNumber} • SHA-256: {value.Sha256[..Math.Min(16, value.Sha256.Length)]}...";
        NotifyCommands();
        if (value is not null)
        {
            _ = LoadHistoryAsync(value.Id);
        }
    }

    partial void OnCompatibilityReportChanged(FirmwareCompatibilityReport? value)
    {
        CompatibilityChecks.Clear();
        if (value is not null)
        {
            foreach (var c in value.Checks) CompatibilityChecks.Add(c);
            CompatibilitySummary = value.CanFlash
                ? $"READY — {value.PassCount}/11 passed, {value.WarningCount} advisory warnings, 0 blockers."
                : $"BLOCKED — {value.BlockCount} critical blocker(s), {value.PassCount}/11 passed. Flashing is disabled.";
        }
        NotifyCommands();
    }

    [RelayCommand]
    public async Task BrowseArchiveAsync()
    {
        var picked = await _filePicker.PickFileForUploadAsync("Select Local Firmware Archive (.zip or .img)").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            ImportArchivePath = picked;
        }
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    public async Task ImportPackageAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var req = new FirmwareImportRequest(
                ImportArchivePath,
                ImportManufacturer,
                ImportModel,
                ImportVariant,
                ImportRegion,
                ImportBuildNumber,
                ImportExpectedSha256);

            var res = await _firmwareService.ImportPackageAsync(req).ConfigureAwait(false);
            await DispatchAsync(async () =>
            {
                if (res.IsSuccess)
                {
                    SetFeedback($"Imported {res.Value.Record.Manufacturer} {res.Value.Record.Model} (SHA-256 verified, {res.Value.Inspection.Partitions.Count} partition(s)).", NotificationTone.Success);
                    _workspace.Notify(FeedbackMessage, NotificationTone.Success);
                    await LoadLibraryAsync(res.Value.Record.Id).ConfigureAwait(true);
                    SelectedInspection = res.Value.Inspection;
                    InspectedPartitions.Clear();
                    foreach (var p in res.Value.Inspection.Partitions) InspectedPartitions.Add(p);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand]
    public async Task InspectSelectedPackageAsync()
    {
        if (SelectedPackage is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _firmwareService.InspectAndVerifyPackageAsync(SelectedPackage.Id).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SelectedInspection = res.Value;
                    InspectedPartitions.Clear();
                    foreach (var p in res.Value.Partitions) InspectedPartitions.Add(p);
                    SetFeedback($"Archive SHA-256 verified ({res.Value.Kind}, {res.Value.Partitions.Count} partition(s)).", NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanValidate))]
    public async Task RunCompatibilityCheckAsync()
    {
        if (SelectedPackage is null || string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _firmwareService.ValidateCompatibilityAsync(_activeSerial, SelectedPackage.Id).ConfigureAwait(false);
            await DispatchAsync(async () =>
            {
                if (res.IsSuccess)
                {
                    CompatibilityReport = res.Value;
                    SetFeedback(CompatibilitySummary, res.Value.CanFlash ? NotificationTone.Success : NotificationTone.Warning);
                    await LoadHistoryAsync(SelectedPackage.Id).ConfigureAwait(true);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanFlash))]
    public async Task FlashSelectedPackageAsync()
    {
        if (SelectedPackage is null || string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyFlashingFirmwareTitle,
                string.Format(Localization.Strings.BusyFlashingFirmwareDetailFormat, Path.GetFileName(SelectedPackage.ArchivePath)));
            var res = await _firmwareService.FlashVerifiedPackageAsync(_activeSerial, SelectedPackage.Id, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(async () =>
            {
                // Always invalidate prior validation after a flash attempt — never allow retry without fresh 11-point revalidation & confirmation
                CompatibilityReport = null;
                SetFeedback(
                    res.IsSuccess
                        ? "Audited Fastboot flash completed. Re-run validation before any further operations."
                        : $"Flash did NOT complete ({res.Error.Code}): {res.Error.Message} — Verify bootloader state and re-run 11-point validation before retrying.",
                    res.IsSuccess ? NotificationTone.Success : NotificationTone.Error);
                _workspace.Notify(FeedbackMessage, res.IsSuccess ? NotificationTone.Success : NotificationTone.Error);
                await LoadHistoryAsync(SelectedPackage.Id).ConfigureAwait(true);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand]
    public async Task RemoveSelectedPackageAsync()
    {
        if (SelectedPackage is null || IsBusy) return;
        var res = await _firmwareService.DeletePackageAsync(SelectedPackage.Id).ConfigureAwait(false);
        await DispatchAsync(async () =>
        {
            if (res.IsSuccess)
            {
                SetFeedback("Firmware record removed from library (local archive file left untouched on disk).", NotificationTone.Info);
                await LoadLibraryAsync().ConfigureAwait(true);
            }
            else
            {
                SetFeedback(res.Error.Message, NotificationTone.Error);
            }
        }).ConfigureAwait(false);
    }

    private async Task LoadLibraryAsync(string? selectId = null)
    {
        var res = await _firmwareService.ListPackagesAsync().ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            await DispatchAsync(() => SetFeedback(res.Error.Message, NotificationTone.Error)).ConfigureAwait(false);
            return;
        }

        await DispatchAsync(() =>
        {
            var prev = selectId ?? SelectedPackage?.Id;
            Packages.Clear();
            foreach (var p in res.Value) Packages.Add(p);
            SelectedPackage = prev is not null
                ? Packages.FirstOrDefault(p => p.Id == prev) ?? Packages.FirstOrDefault()
                : Packages.FirstOrDefault();
            OnPropertyChanged(nameof(HasPackages));
            NotifyCommands();
        }).ConfigureAwait(false);
    }

    private async Task LoadHistoryAsync(string packageId)
    {
        var res = await _firmwareService.GetHistoryAsync(packageId).ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            await DispatchAsync(() => SetFeedback(res.Error.Message, NotificationTone.Warning)).ConfigureAwait(false);
            return;
        }

        await DispatchAsync(() =>
        {
            AuditHistory.Clear();
            foreach (var h in res.Value) AuditHistory.Add(h);
        }).ConfigureAwait(false);
    }

    private void OnRegistryChanged(object? sender, EventArgs e) => _dispatcher.Post(SynchronizeDeviceState);
    private void OnModeChanged(object? sender, EventArgs e) => _dispatcher.Post(() => IsAdvancedMode = _workspace.IsAdvancedMode);
    private void OnSectionChanged(object? sender, NavigationSectionId section)
    {
        if (section == NavigationSectionId.FirmwareCenter)
        {
            _dispatcher.Post(() =>
            {
                SynchronizeDeviceState();
                _ = LoadLibraryAsync();
            });
        }
    }

    private void SynchronizeDeviceState()
    {
        var d = _deviceRegistry.SelectedDevice;
        var ok = d is not null && d.Status == DeviceStatus.Online;
        var nextSerial = ok ? d!.Serial : null;
        var nextMode = ok ? d!.Mode : (DeviceMode?)null;
        var targetChanged = !string.Equals(_activeSerial, nextSerial, StringComparison.Ordinal)
            || _lastObservedMode != nextMode;

        _activeSerial = nextSerial;
        _lastObservedMode = nextMode;
        HasTargetDevice = ok;

        if (targetChanged)
        {
            CompatibilityChecks.Clear();
            CompatibilityReport = null;
            CompatibilitySummary = SelectedPackage is null
                ? "Select a local firmware package and run 11-Point Compatibility Validation."
                : "Target device changed. Re-run 11-Point Compatibility Validation before flashing.";
        }

        DeviceBannerText = ok
            ? $"Target Device: {d!.DisplayName} • Mode: {d.Mode} ({d.Engine}) • Bootloader: {d.FastbootInfo?.LockState.ToString() ?? "Read in Fastboot"}"
            : "No online device selected. You can still import, hash, and inspect local firmware archives offline.";
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(HasSelectedPackage));
        OnPropertyChanged(nameof(CanInspectOrManage));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanValidate));
        OnPropertyChanged(nameof(CanFlash));
        ImportPackageCommand.NotifyCanExecuteChanged();
        RunCompatibilityCheckCommand.NotifyCanExecuteChanged();
        FlashSelectedPackageCommand.NotifyCanExecuteChanged();
    }

    private Task DispatchAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() => { try { action(); tcs.TrySetResult(); } catch (Exception ex) { tcs.TrySetException(ex); } });
        return tcs.Task;
    }

    private Task DispatchAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(async () => { try { await action().ConfigureAwait(true); tcs.TrySetResult(); } catch (Exception ex) { tcs.TrySetException(ex); } });
        return tcs.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deviceRegistry.StateChanged -= OnRegistryChanged;
        _workspace.ModeChanged -= OnModeChanged;
        _workspace.SectionChanged -= OnSectionChanged;
    }
}
