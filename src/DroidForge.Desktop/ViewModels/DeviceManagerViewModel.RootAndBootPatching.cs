using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Core.Results;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class DeviceManagerViewModel
{
    // -------------------------------------------------------------------------
    // Root Access, Magisk / KernelSU Modules & Live Partition Extraction (v7.0.0)
    // -------------------------------------------------------------------------

    [ObservableProperty]
    private bool _isBusyRootAction;

    [ObservableProperty]
    private bool _isRootSuPresent;

    [ObservableProperty]
    private bool _isRootVerified;

    [ObservableProperty]
    private string _rootProviderBadge = "Unverified";

    [ObservableProperty]
    private string _rootSelinuxBadge = "Unknown";

    [ObservableProperty]
    private string _rootStatusSummary = "Click 'Probe Root' (non-intrusive) or 'Verify Root Access' (su -c id).";

    [ObservableProperty]
    private RootPartitionTarget _selectedRootPartition = RootPartitionTarget.InitBoot;

    [ObservableProperty]
    private string _lastRootDumpSummary = string.Empty;

    [ObservableProperty]
    private string _bootPatchGuidanceSummary = "Stage a stock boot/init_boot .img (or Samsung AP_*.tar.md5), push to /sdcard/Download, patch in Magisk/KernelSU, then pull & stage.";

    [ObservableProperty]
    private BootImageInspection? _stagedStockBootImage;

    [ObservableProperty]
    private BootImageInspection? _pulledPatchedBootImage;

    [ObservableProperty]
    private OdinTarPackagedImage? _packagedPatchedOdinTar;

    [ObservableProperty]
    private string _bootPatchStepSummary = string.Empty;

    [ObservableProperty]
    private RootSecurityDiagnostics? _securityDiagnostics;

    [ObservableProperty]
    private string _rootZygiskBadge = "Zygisk: Unchecked";

    [ObservableProperty]
    private string _rootAvbBadge = "AVB: Unchecked";

    [ObservableProperty]
    private string _rootBootSlotBadge = "Slot: Unknown";

    [ObservableProperty]
    private string _rootSecuritySummary = string.Empty;

    public ObservableCollection<RootModuleInfo> RootModules { get; } = [];

    public ObservableCollection<string> RootDenyListEntries { get; } = [];

    public IReadOnlyList<RootPartitionTarget> RootPartitionTargets { get; } = Enum.GetValues<RootPartitionTarget>();

    public bool HasRootModules => RootModules.Count > 0;

    public bool HasSecurityDiagnostics => SecurityDiagnostics is not null;

    public bool HasRootDenyListEntries => RootDenyListEntries.Count > 0;

    public bool CanProbeRoot => CanRunAdbDeviceActions && _rootAccessService is not null && !IsBusyRootAction;

    public bool CanVerifyRoot => CanRunAdbDeviceActions && _rootAccessService is not null && !IsBusyRootAction;

    public bool CanInspectRootSecurity => CanRunAdbDeviceActions && _rootAccessService is not null && !IsBusyRootAction;

    public bool CanManageRootModules => CanRunAdbDeviceActions && _rootAccessService is not null && IsRootVerified && IsAdvancedMode && !IsBusyRootAction;

    public bool CanRefreshRootModules => CanRunAdbDeviceActions && _rootAccessService is not null && IsRootVerified && !IsBusyRootAction;

    public bool CanExtractRootPartition => CanRunAdbDeviceActions && _rootAccessService is not null && IsRootVerified && IsAdvancedMode && !IsBusyRootAction;

    public bool HasBootPatchStaging => _bootPatchStagingService is not null && CanRunAdbDeviceActions;

    public bool CanPrepareStockBoot => HasBootPatchStaging && _filePicker is not null && !IsBusyRootAction;

    public bool CanPushStockBoot => HasBootPatchStaging && !IsBusyRootAction && StagedStockBootImage is not null;

    public bool CanPullPatchedBoot => HasBootPatchStaging && _filePicker is not null && !IsBusyRootAction;

    public bool CanPackagePatchedForOdin => HasBootPatchStaging && !IsBusyRootAction && PulledPatchedBootImage is not null;

    public bool CanStagePatchedInFirmware => HasBootPatchStaging && !IsBusyRootAction && PulledPatchedBootImage is not null;

    public string StagedStockBootDisplay => StagedStockBootImage is null
        ? "No stock boot/init_boot image staged yet."
        : $"{StagedStockBootImage.FileName} • {StagedStockBootImage.FormatKind} • SHA-256: {StagedStockBootImage.Sha256[..16]}...";

    public string PulledPatchedBootDisplay => PulledPatchedBootImage is null
        ? "No patched image pulled yet."
        : $"{PulledPatchedBootImage.FileName} • {PulledPatchedBootImage.FormatKind}{(PulledPatchedBootImage.LooksPatchedByRootManager ? $" • Marker: {PulledPatchedBootImage.PatchMarker}" : string.Empty)} • SHA-256: {PulledPatchedBootImage.Sha256[..16]}...";

    partial void OnIsBusyRootActionChanged(bool value) => NotifyRootCommandsChanged();
    partial void OnIsRootVerifiedChanged(bool value) => NotifyRootCommandsChanged();

    private void NotifyRootCommandsChanged()
    {
        OnPropertyChanged(nameof(HasRootModules));
        OnPropertyChanged(nameof(HasSecurityDiagnostics));
        OnPropertyChanged(nameof(HasRootDenyListEntries));
        OnPropertyChanged(nameof(CanProbeRoot));
        OnPropertyChanged(nameof(CanVerifyRoot));
        OnPropertyChanged(nameof(CanInspectRootSecurity));
        OnPropertyChanged(nameof(CanRefreshRootModules));
        OnPropertyChanged(nameof(CanManageRootModules));
        OnPropertyChanged(nameof(CanExtractRootPartition));
        OnPropertyChanged(nameof(HasBootPatchStaging));
        OnPropertyChanged(nameof(CanPrepareStockBoot));
        OnPropertyChanged(nameof(CanPushStockBoot));
        OnPropertyChanged(nameof(CanPullPatchedBoot));
        OnPropertyChanged(nameof(CanPackagePatchedForOdin));
        OnPropertyChanged(nameof(CanStagePatchedInFirmware));
        OnPropertyChanged(nameof(StagedStockBootDisplay));
        OnPropertyChanged(nameof(PulledPatchedBootDisplay));
        ProbeRootCommand.NotifyCanExecuteChanged();
        VerifyRootAccessCommand.NotifyCanExecuteChanged();
        InspectRootSecurityAndAvbCommand.NotifyCanExecuteChanged();
        RefreshRootModulesCommand.NotifyCanExecuteChanged();
        InstallRootModuleZipCommand.NotifyCanExecuteChanged();
        ExtractRootPartitionCommand.NotifyCanExecuteChanged();
        PrepareStockBootForPatchingCommand.NotifyCanExecuteChanged();
        PushStockBootToPhoneCommand.NotifyCanExecuteChanged();
        PullPatchedBootFromPhoneCommand.NotifyCanExecuteChanged();
        PackagePatchedBootForOdinCommand.NotifyCanExecuteChanged();
        StagePatchedBootInFirmwareCenterCommand.NotifyCanExecuteChanged();
    }

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(_deviceRegistry.SelectedDevice?.Serial, caps.DeviceSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(() => ApplyRootCapabilitiesSnapshot(caps));
        }
    }

    private void ApplyRootCapabilitiesSnapshot(RootCapabilities? caps)
    {
        if (caps is null)
        {
            IsRootSuPresent = false;
            IsRootVerified = false;
            RootProviderBadge = "Unverified";
            RootSelinuxBadge = "Unknown";
            RootStatusSummary = "Click 'Probe Root' (non-intrusive) or 'Verify Root Access' (su -c id).";
            RootModules.Clear();
            SecurityDiagnostics = null;
            RootDenyListEntries.Clear();
            RootZygiskBadge = "Zygisk: Unchecked";
            RootAvbBadge = "AVB: Unchecked";
            RootBootSlotBadge = "Slot: Unknown";
            RootSecuritySummary = string.Empty;
            OnPropertyChanged(nameof(HasRootModules));
            RefreshBootPatchGuidance();
            NotifyRootCommandsChanged();
            return;
        }

        IsRootSuPresent = caps.IsSuBinaryPresent;
        IsRootVerified = caps.IsRootGranted;
        RootProviderBadge = caps.ProviderBadge;
        RootSelinuxBadge = caps.SelinuxMode ?? "Unknown";
        RootStatusSummary = caps.StatusSummary;
        RefreshBootPatchGuidance();
        NotifyRootCommandsChanged();
    }

    private void RefreshBootPatchGuidance()
    {
        if (_bootPatchStagingService is null)
        {
            return;
        }

        BootPatchGuidanceSummary = _bootPatchStagingService.GetGuidanceForSelectedDevice().FlashGuidanceSummary;
    }

    [RelayCommand(CanExecute = nameof(CanProbeRoot))]
    public async Task ProbeRootAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _rootAccessService.ProbeCapabilitiesAsync(selected.Serial).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                ApplyRootCapabilitiesSnapshot(res.Value);
                _workspace.Notify(res.Value.StatusSummary, res.Value.IsSuBinaryPresent ? NotificationTone.Info : NotificationTone.Warning);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyRoot))]
    public async Task VerifyRootAccessAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyVerifyingRootTitle,
            string.Format(Strings.BusyVerifyingRootDetailFormat, selected.DisplayName));
        try
        {
            var res = await _rootAccessService.VerifyRootAccessAsync(selected.Serial).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                ApplyRootCapabilitiesSnapshot(res.Value);
                _workspace.Notify(res.Value.StatusSummary, res.Value.IsRootGranted ? NotificationTone.Success : NotificationTone.Warning);
                if (res.Value.IsRootGranted)
                {
                    await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
                }
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInspectRootSecurity))]
    public async Task InspectRootSecurityAndAvbAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyInspectingRootSecurityTitle,
            string.Format(Strings.BusyInspectingRootSecurityDetailFormat, selected.DisplayName));
        try
        {
            var res = await _rootAccessService.InspectSecurityAndBootDiagnosticsAsync(selected.Serial).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                var diag = res.Value;
                SecurityDiagnostics = diag;
                RootZygiskBadge = diag.ZygiskEnabled switch
                {
                    true => diag.DenyListEnforced == true ? "Zygisk ON • DenyList ON" : "Zygisk ON",
                    false => "Zygisk OFF",
                    null => diag.UsedRootPrivileges ? "Zygisk N/A" : "Zygisk (Need Root)",
                };
                RootAvbBadge = string.IsNullOrWhiteSpace(diag.VerifiedBootState)
                    ? "AVB: Unknown"
                    : $"AVB: {diag.VerifiedBootState}";
                RootBootSlotBadge = diag.SupportsAbSlots
                    ? $"Slot {diag.ActiveSlotSuffix ?? diag.BootCtlCurrentSlotSummary ?? "A/B"}"
                    : "A-Only Layout";
                RootSecuritySummary = diag.Summary;

                RootDenyListEntries.Clear();
                foreach (var entry in diag.DenyListEntries)
                {
                    RootDenyListEntries.Add(entry);
                }

                NotifyRootCommandsChanged();
                _workspace.Notify(diag.Summary, NotificationTone.Info);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Warning);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefreshRootModules))]
    public async Task RefreshRootModulesAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null) return;

        IsBusyRootAction = true;
        try
        {
            await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    private async Task RefreshRootModulesCoreAsync(string serial)
    {
        if (_rootAccessService is null) return;
        var res = await _rootAccessService.ListModulesAsync(serial).ConfigureAwait(true);
        if (res.IsSuccess)
        {
            RootModules.Clear();
            foreach (var m in res.Value)
            {
                RootModules.Add(m);
            }
            OnPropertyChanged(nameof(HasRootModules));
        }
        else
        {
            _workspace.Notify(res.Error.Message, NotificationTone.Warning);
        }
    }

    [RelayCommand]
    public async Task ToggleRootModuleEnabledAsync(RootModuleInfo? module)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null || module is null || !CanManageRootModules) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _rootAccessService.SetModuleEnabledAsync(selected.Serial, module.Id, !module.IsEnabled, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                _workspace.Notify($"Module '{module.Name}' {(!module.IsEnabled ? "enabled" : "disabled")} (reboot to apply).", NotificationTone.Success);
                await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand]
    public async Task ToggleRootModuleRemoveAsync(RootModuleInfo? module)
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || selected is null || module is null || !CanManageRootModules) return;

        IsBusyRootAction = true;
        try
        {
            var res = await _rootAccessService.SetModulePendingRemoveAsync(selected.Serial, module.Id, !module.PendingRemove, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                _workspace.Notify($"Module '{module.Name}' removal marker updated (reboot to apply).", NotificationTone.Success);
                await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageRootModules))]
    public async Task InstallRootModuleZipAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || _filePicker is null || selected is null) return;

        var zipPath = await _filePicker.PickFileForUploadAsync("Select Magisk / KernelSU Module (.zip)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(zipPath)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyInstallingRootModuleTitle,
            string.Format(Strings.BusyInstallingRootModuleDetailFormat, Path.GetFileName(zipPath)));
        try
        {
            var res = await _rootAccessService.InstallModuleZipAsync(selected.Serial, zipPath, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                _workspace.Notify(res.Value, NotificationTone.Success);
                await RefreshRootModulesCoreAsync(selected.Serial).ConfigureAwait(true);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExtractRootPartition))]
    public async Task ExtractRootPartitionAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_rootAccessService is null || _filePicker is null || selected is null) return;

        var folder = await _filePicker.PickDestinationFolderAsync($"Save {SelectedRootPartition} Partition Image").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyExtractingPartitionTitle,
            string.Format(Strings.BusyExtractingPartitionDetailFormat, SelectedRootPartition, selected.DisplayName));
        try
        {
            var res = await _rootAccessService.ExtractPartitionImageAsync(selected.Serial, SelectedRootPartition, folder, _workspace.IsAdvancedMode).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                var dump = res.Value;
                LastRootDumpSummary = $"{dump.PartitionName} ({DisplayFormatters.FormatBytes(dump.SizeBytes)}) -> {dump.LocalOutputPath} • SHA-256: {dump.Sha256[..16]}...";
                if (File.Exists(dump.LocalOutputPath))
                {
                    StagedStockBootImage = await BootImageInspector.InspectBootImageAsync(dump.LocalOutputPath).ConfigureAwait(true);
                }
                _workspace.Notify($"Extracted {dump.PartitionName} image (SHA-256 verified on host).", NotificationTone.Success);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPrepareStockBoot))]
    public async Task PrepareStockBootForPatchingAsync()
    {
        if (_bootPatchStagingService is null || _filePicker is null) return;

        var sourceFile = await _filePicker.PickFileForUploadAsync("Select stock .img, OTA .zip/payload.bin, or Samsung AP_*.tar.md5").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(sourceFile)) return;

        var workDir = Path.GetDirectoryName(sourceFile);
        if (sourceFile.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
            || sourceFile.EndsWith(".tar.md5", StringComparison.OrdinalIgnoreCase)
            || sourceFile.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || sourceFile.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            var pickedDir = await _filePicker.PickDestinationFolderAsync("Select Staging Folder for Extracted Boot Image").ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(pickedDir))
            {
                return;
            }

            workDir = pickedDir;
        }

        if (string.IsNullOrWhiteSpace(workDir)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyStagingBootTitle,
            string.Format(Strings.BusyStagingBootDetailFormat, Path.GetFileName(sourceFile)));
        try
        {
            var res = await _bootPatchStagingService.PrepareStockBootImageAsync(sourceFile, workDir).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                StagedStockBootImage = res.Value;
                RefreshBootPatchGuidance();
                BootPatchStepSummary = $"Step 1 OK: Staged '{res.Value.FileName}' ({res.Value.TargetPartitionName}). Push to phone /sdcard/Download next.";
                _workspace.Notify(BootPatchStepSummary, NotificationTone.Success);
            }
            else
            {
                BootPatchStepSummary = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPushStockBoot))]
    public async Task PushStockBootToPhoneAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_bootPatchStagingService is null || selected is null || StagedStockBootImage is null) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyPushingBootTitle,
            string.Format(Strings.BusyPushingBootDetailFormat, StagedStockBootImage.FileName));
        try
        {
            var res = await _bootPatchStagingService.PushImageToDeviceDownloadAsync(selected.Serial, StagedStockBootImage.FilePath).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                BootPatchStepSummary = $"Step 2 OK: Pushed to {res.Value}. Open Magisk/KernelSU on phone -> Install -> Select and Patch a File -> pick '{StagedStockBootImage.FileName}'.";
                _workspace.Notify("Stock boot image pushed to /sdcard/Download.", NotificationTone.Success);
            }
            else
            {
                BootPatchStepSummary = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPullPatchedBoot))]
    public async Task PullPatchedBootFromPhoneAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_bootPatchStagingService is null || _filePicker is null || selected is null) return;

        var destFolder = await _filePicker.PickDestinationFolderAsync("Select Folder to Save Patched Boot Image").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destFolder)) return;

        IsBusyRootAction = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyPullingPatchedBootTitle,
            string.Format(Strings.BusyPullingPatchedBootDetailFormat, selected.DisplayName));
        try
        {
            var res = await _bootPatchStagingService.PullLatestPatchedImageAsync(selected.Serial, destFolder).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                PulledPatchedBootImage = res.Value;
                BootPatchStepSummary = $"Step 3 OK: Pulled '{res.Value.FileName}' ({res.Value.FormatKind}, SHA-256 {res.Value.Sha256[..12]}...). Wrap as Odin .tar.md5 or stage in Firmware Center.";
                _workspace.Notify($"Pulled & verified {res.Value.FileName}.", NotificationTone.Success);
            }
            else
            {
                BootPatchStepSummary = res.Error.Message;
                _workspace.Notify(res.Error.Message, NotificationTone.Warning);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanPackagePatchedForOdin))]
    public async Task PackagePatchedBootForOdinAsync()
    {
        if (_bootPatchStagingService is null || PulledPatchedBootImage is null) return;

        var outDir = Path.GetDirectoryName(PulledPatchedBootImage.FilePath);
        if (string.IsNullOrWhiteSpace(outDir)) return;

        var expectedTarPath = Path.Combine(outDir, $"AP_PATCHED_{Path.GetFileNameWithoutExtension(PulledPatchedBootImage.FilePath)}.tar.md5");
        if (File.Exists(expectedTarPath) && _confirmationService is not null)
        {
            var overwriteConfirmed = await _confirmationService.ConfirmAsync(new ConfirmationRequest
            {
                Title = "Overwrite Existing Odin Package?",
                Message = $"A patched Odin package already exists at '{Path.GetFileName(expectedTarPath)}'. Overwrite it?",
                Risk = RiskLevel.Medium,
                DataLossPossible = true,
                ConfirmButtonText = "Overwrite Package",
            }).ConfigureAwait(true);
            if (!overwriteConfirmed)
            {
                BootPatchStepSummary = "Packaging cancelled — existing AP_PATCHED package preserved.";
                return;
            }
        }

        IsBusyRootAction = true;
        try
        {
            var res = await _bootPatchStagingService.PackageForSamsungOdinTarAsync(PulledPatchedBootImage.FilePath, outDir).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                PackagedPatchedOdinTar = res.Value;
                BootPatchStepSummary = $"Odin Package Ready: {Path.GetFileName(res.Value.OutputTarPath)} ({DisplayFormatters.FormatBytes(res.Value.TarSizeBytes)}, MD5 {res.Value.Md5Hex[..12]}...). Load in Firmware Center -> Samsung Odin AP slot.";
                _workspace.Notify("Created AP_PATCHED .tar.md5 for Odin/Heimdall.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStagePatchedInFirmware))]
    public async Task StagePatchedBootInFirmwareCenterAsync()
    {
        var selected = _deviceRegistry.SelectedDevice;
        if (_bootPatchStagingService is null || PulledPatchedBootImage is null) return;

        IsBusyRootAction = true;
        try
        {
            var targetPartition = ResolveBootPatchStagePartition();
            var res = await _bootPatchStagingService.StageImageInFirmwareLibraryAsync(
                PulledPatchedBootImage.FilePath,
                selected?.Info?.Manufacturer,
                selected?.Info?.Model ?? selected?.ListingModel,
                targetPartition).ConfigureAwait(true);
            if (res.IsSuccess)
            {
                BootPatchStepSummary = $"Staged '{res.Value.Model}' ({Path.GetFileName(res.Value.ArchivePath)}) in Firmware Center library. Run 11-point validation before flashing.";
                _workspace.Notify("Patched image imported into Firmware Center library.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyRootAction = false;
        }
    }

    private string ResolveBootPatchStagePartition()
    {
        var pulledName = PulledPatchedBootImage?.FileName ?? string.Empty;
        var lowered = pulledName.ToLowerInvariant();
        if (lowered.Contains("vendor_boot", StringComparison.Ordinal)) return "vendor_boot";
        if (lowered.Contains("init_boot", StringComparison.Ordinal)) return "init_boot";
        if (lowered.Contains("recovery", StringComparison.Ordinal)) return "recovery";

        if (!string.IsNullOrWhiteSpace(StagedStockBootImage?.TargetPartitionName))
        {
            return StagedStockBootImage.TargetPartitionName;
        }

        var recommended = _bootPatchStagingService?.GetGuidanceForSelectedDevice().RecommendedPartition ?? string.Empty;
        if (recommended.StartsWith("init_boot", StringComparison.OrdinalIgnoreCase)) return "init_boot";
        if (recommended.StartsWith("vendor_boot", StringComparison.OrdinalIgnoreCase)) return "vendor_boot";
        return "boot";
    }
}
