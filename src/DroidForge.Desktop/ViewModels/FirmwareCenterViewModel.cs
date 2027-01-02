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
    private readonly ISamsungOdinService? _samsungOdinService;
    private readonly IFastbootBatchService? _fastbootBatchService;
    private string? _activeSerial;
    private DeviceMode? _lastObservedMode;
    private bool _disposed;

    public FirmwareCenterViewModel(
        IFirmwareCenterService firmwareService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker filePicker,
        IUiDispatcher dispatcher,
        ISamsungOdinService? samsungOdinService = null,
        IFastbootBatchService? fastbootBatchService = null)
    {
        _firmwareService = firmwareService ?? throw new ArgumentNullException(nameof(firmwareService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _samsungOdinService = samsungOdinService;
        _fastbootBatchService = fastbootBatchService;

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
    public ObservableCollection<DynamicPartitionEntry> DynamicPartitions { get; } = [];

    [ObservableProperty]
    private string _dynamicPartitionSummary = string.Empty;

    [ObservableProperty]
    private string _deviceBannerText = "Connect a device (or inspect local archives offline). Flashing requires Bootloader/Fastbootd mode + Advanced Mode.";

    // -------------------------------------------------------------------------
    // Samsung Odin / Download-Mode Flashing & Non-Bypass Diagnostics (v7.0.0)
    // -------------------------------------------------------------------------

    public ObservableCollection<FirmwareCompatibilityCheck> OdinChecks { get; } = [];

    [ObservableProperty]
    private bool _isSamsungOdinMode;

    [ObservableProperty]
    private SamsungOdinSlotPackage? _odinBlPackage;

    [ObservableProperty]
    private SamsungOdinSlotPackage? _odinApPackage;

    [ObservableProperty]
    private SamsungOdinSlotPackage? _odinCpPackage;

    [ObservableProperty]
    private SamsungOdinSlotPackage? _odinCscPackage;

    [ObservableProperty]
    private SamsungOdinSlotPackage? _odinUserdataPackage;

    [ObservableProperty]
    private SamsungOdinSlotPackage? _odinPitPackage;

    [ObservableProperty]
    private SamsungDeviceDiagnostics? _samsungDiagnostics;

    [ObservableProperty]
    private SamsungDownloadDeviceInfo? _samsungDownloadInfo;

    [ObservableProperty]
    private SamsungOdinValidationReport? _odinValidationReport;

    [ObservableProperty]
    private string _samsungPitOutputText = "Click 'Detect Download Mode' or 'Print PIT' once the Samsung device is in Download Mode.";

    [ObservableProperty]
    private string? _capturedPitRawOutput;

    [ObservableProperty]
    private string _heimdallReadinessBanner = SamsungFirmwareSafetyParser.BuildReadinessGuidance(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsMacOS(),
        OperatingSystem.IsLinux(),
        heimdallAvailable: false,
        downloadDeviceDetected: false);

    [ObservableProperty]
    private bool _odinNoReboot;

    [ObservableProperty]
    private SamsungOdinTransportMode _selectedOdinTransport = SamsungOdinTransportMode.Auto;

    public IReadOnlyList<SamsungOdinTransportMode> OdinTransportModes { get; } = Enum.GetValues<SamsungOdinTransportMode>();

    partial void OnSelectedOdinTransportChanged(SamsungOdinTransportMode value)
    {
        OdinValidationReport = null;
        OdinChecks.Clear();
        SamsungDownloadInfo = null;
        OnPropertyChanged(nameof(SamsungDownloadBanner));
        NotifyCommands();
    }

    [ObservableProperty]
    private string _odinValidationSummary = "Load BL, AP, CP, CSC/HOME_CSC (.tar / .tar.md5) slots and run pre-flash validation.";

    public bool IsStandardFirmwareMode => !IsSamsungOdinMode && !IsBatchProfileMode;
    public bool HasAnyOdinSlot => GetLoadedOdinSlots().Count > 0;
    public bool CanReadSamsungAdb => !IsBusy && HasTargetDevice && _samsungOdinService is not null;
    public bool CanDetectDownloadMode => !IsBusy && _samsungOdinService is not null;
    public bool CanValidateOdin => !IsBusy && HasAnyOdinSlot && _samsungOdinService is not null;
    public bool CanFlashOdin => !IsBusy && IsAdvancedMode && HasAnyOdinSlot && OdinValidationReport?.CanFlash == true && _samsungOdinService is not null;

    public string OdinBlDisplay => FormatOdinSlotDisplay(OdinBlPackage, "BL (Bootloader)");
    public string OdinApDisplay => FormatOdinSlotDisplay(OdinApPackage, "AP (System / Recovery / Boot)");
    public string OdinCpDisplay => FormatOdinSlotDisplay(OdinCpPackage, "CP (Modem / Baseband)");
    public string OdinCscDisplay => FormatOdinSlotDisplay(OdinCscPackage, "CSC / HOME_CSC (Region & Data Policy)");
    public string OdinUserdataDisplay => FormatOdinSlotDisplay(OdinUserdataPackage, "USERDATA (Optional)");
    public string OdinPitDisplay => FormatOdinSlotDisplay(OdinPitPackage, "PIT (Optional Partition Table)");

    public string SamsungDiagnosticsBanner => SamsungDiagnostics is null
        ? "No Samsung ADB diagnostics read yet. Connect in ADB System mode and click 'Read Samsung Info'."
        : $"Model: {SamsungDiagnostics.Model ?? "?"} • CSC: {SamsungDiagnostics.SalesCodeCsc ?? "?"} • BL: {SamsungDiagnostics.BootloaderVersion ?? "?"} • CP: {SamsungDiagnostics.BasebandVersion ?? "?"} • Knox: {SamsungDiagnostics.KnoxSummary}";

    public string SamsungDownloadBanner => SamsungDownloadInfo is null
        ? "Download Mode USB / Heimdall status unchecked."
        : $"{SamsungDownloadInfo.Description} (Heimdall: {(SamsungDownloadInfo.HeimdallAvailable ? SamsungDownloadInfo.HeimdallVersion ?? "Ready" : "Missing")})";

    partial void OnIsSamsungOdinModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStandardFirmwareMode));
        NotifyCommands();
    }

    partial void OnIsBatchProfileModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStandardFirmwareMode));
        NotifyCommands();
    }

    partial void OnOdinBlPackageChanged(SamsungOdinSlotPackage? value) => NotifyOdinSlotChanged();
    partial void OnOdinApPackageChanged(SamsungOdinSlotPackage? value) => NotifyOdinSlotChanged();
    partial void OnOdinCpPackageChanged(SamsungOdinSlotPackage? value) => NotifyOdinSlotChanged();
    partial void OnOdinCscPackageChanged(SamsungOdinSlotPackage? value) => NotifyOdinSlotChanged();
    partial void OnOdinUserdataPackageChanged(SamsungOdinSlotPackage? value) => NotifyOdinSlotChanged();
    partial void OnOdinPitPackageChanged(SamsungOdinSlotPackage? value) => NotifyOdinSlotChanged();

    private void NotifyOdinSlotChanged()
    {
        OdinValidationReport = null;
        OdinChecks.Clear();
        OdinValidationSummary = HasAnyOdinSlot
            ? $"{GetLoadedOdinSlots().Count} Odin slot(s) loaded. Run Validate Odin Package before flashing."
            : "Load BL, AP, CP, CSC/HOME_CSC (.tar / .tar.md5) slots and run pre-flash validation.";
        OnPropertyChanged(nameof(HasAnyOdinSlot));
        OnPropertyChanged(nameof(OdinBlDisplay));
        OnPropertyChanged(nameof(OdinApDisplay));
        OnPropertyChanged(nameof(OdinCpDisplay));
        OnPropertyChanged(nameof(OdinCscDisplay));
        OnPropertyChanged(nameof(OdinUserdataDisplay));
        OnPropertyChanged(nameof(OdinPitDisplay));
        NotifyCommands();
    }

    private IReadOnlyList<SamsungOdinSlotPackage> GetLoadedOdinSlots()
    {
        var list = new List<SamsungOdinSlotPackage>();
        if (OdinBlPackage is not null) list.Add(OdinBlPackage);
        if (OdinApPackage is not null) list.Add(OdinApPackage);
        if (OdinCpPackage is not null) list.Add(OdinCpPackage);
        if (OdinCscPackage is not null) list.Add(OdinCscPackage);
        if (OdinUserdataPackage is not null) list.Add(OdinUserdataPackage);
        if (OdinPitPackage is not null) list.Add(OdinPitPackage);
        return list;
    }

    private static string FormatOdinSlotDisplay(SamsungOdinSlotPackage? pkg, string emptyLabel)
    {
        if (pkg is null) return $"No file loaded ({emptyLabel})";
        var md5Tag = pkg.HasEmbeddedMd5
            ? (pkg.Md5Verified == true ? "MD5 OK" : "MD5 MISMATCH")
            : "Plain TAR";
        var wipeTag = pkg.WipesUserDataByDefault ? " • WIPES DATA" : pkg.Slot == SamsungOdinSlot.HomeCsc ? " • Preserves Data" : string.Empty;
        var swRevTag = pkg.SwRevBinary is not null ? $" • SW REV U{SamsungFirmwareSafetyParser.FormatSwRevChar(pkg.SwRevBinary.Value)}" : string.Empty;
        return $"{Path.GetFileName(pkg.FilePath)} ({Converters.DisplayFormatters.FormatBytes(pkg.FileSizeBytes)}, {pkg.Entries.Count} entries, {md5Tag}{swRevTag}{wipeTag})";
    }

    [RelayCommand]
    public void SetFirmwareMode(string? mode)
    {
        IsSamsungOdinMode = string.Equals(mode, "odin", StringComparison.OrdinalIgnoreCase);
        IsBatchProfileMode = string.Equals(mode, "batch", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    public async Task BrowseOdinSlotAsync(string? slotName)
    {
        if (_samsungOdinService is null || IsBusy || string.IsNullOrWhiteSpace(slotName)) return;
        if (!Enum.TryParse<SamsungOdinSlot>(slotName, ignoreCase: true, out var slot))
        {
            slot = SamsungOdinSlot.Unknown;
        }

        var path = await _filePicker.PickFileForUploadAsync($"Select Samsung Odin {slot} Package (.tar, .tar.md5, .pit)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path)) return;

        await LoadOdinSlotFileAsync(slot, path).ConfigureAwait(true);
    }

    public async Task LoadOdinSlotFileAsync(SamsungOdinSlot slot, string filePath)
    {
        if (_samsungOdinService is null || IsBusy) return;
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyInspectingOdinTitle,
                string.Format(Localization.Strings.BusyInspectingOdinDetailFormat, Path.GetFileName(filePath)));
            var res = await _samsungOdinService.InspectSlotPackageAsync(slot, filePath).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var inspected = res.Value;
                    var effectiveSlot = slot is SamsungOdinSlot.CSC or SamsungOdinSlot.HomeCsc && inspected.Slot == SamsungOdinSlot.HomeCsc
                        ? SamsungOdinSlot.HomeCsc
                        : slot == SamsungOdinSlot.Unknown ? inspected.Slot : slot;

                    switch (effectiveSlot)
                    {
                        case SamsungOdinSlot.BL: OdinBlPackage = inspected; break;
                        case SamsungOdinSlot.AP: OdinApPackage = inspected; break;
                        case SamsungOdinSlot.CP: OdinCpPackage = inspected; break;
                        case SamsungOdinSlot.CSC:
                        case SamsungOdinSlot.HomeCsc: OdinCscPackage = inspected; break;
                        case SamsungOdinSlot.Userdata: OdinUserdataPackage = inspected; break;
                        case SamsungOdinSlot.Pit: OdinPitPackage = inspected; break;
                        default: OdinApPackage = inspected; break;
                    }

                    SetFeedback(string.Join(" ", inspected.Notes), NotificationTone.Success);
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
    public void ClearOdinSlot(string? slotName)
    {
        if (!Enum.TryParse<SamsungOdinSlot>(slotName, ignoreCase: true, out var slot)) return;
        switch (slot)
        {
            case SamsungOdinSlot.BL: OdinBlPackage = null; break;
            case SamsungOdinSlot.AP: OdinApPackage = null; break;
            case SamsungOdinSlot.CP: OdinCpPackage = null; break;
            case SamsungOdinSlot.CSC:
            case SamsungOdinSlot.HomeCsc: OdinCscPackage = null; break;
            case SamsungOdinSlot.Userdata: OdinUserdataPackage = null; break;
            case SamsungOdinSlot.Pit: OdinPitPackage = null; break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanReadSamsungAdb))]
    public async Task ReadSamsungInfoAsync()
    {
        if (_samsungOdinService is null || string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _samsungOdinService.ReadSamsungDiagnosticsAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SamsungDiagnostics = res.Value;
                    OnPropertyChanged(nameof(SamsungDiagnosticsBanner));
                    SetFeedback(SamsungDiagnosticsBanner, NotificationTone.Info);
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

    [RelayCommand(CanExecute = nameof(CanReadSamsungAdb))]
    public async Task RebootToDownloadModeAsync()
    {
        if (_samsungOdinService is null || string.IsNullOrWhiteSpace(_activeSerial) || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _samsungOdinService.RebootToDownloadModeAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SetFeedback("Rebooting Samsung device to Download Mode (Odin/Loke).", NotificationTone.Success);
                    _workspace.Notify("Reboot to Download Mode triggered.", NotificationTone.Success);
                }
                else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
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

    [RelayCommand(CanExecute = nameof(CanDetectDownloadMode))]
    public async Task DetectDownloadModeAsync()
    {
        if (_samsungOdinService is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _samsungOdinService.DetectDownloadModeDeviceAsync(SelectedOdinTransport).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    SamsungDownloadInfo = res.Value;
                    HeimdallReadinessBanner = SamsungFirmwareSafetyParser.BuildReadinessGuidance(
                        OperatingSystem.IsWindows(),
                        OperatingSystem.IsMacOS(),
                        OperatingSystem.IsLinux(),
                        res.Value.HeimdallAvailable,
                        res.Value.IsDownloadDeviceDetected,
                        res.Value.UsbVidPid);
                    OnPropertyChanged(nameof(SamsungDownloadBanner));
                    SetFeedback(SamsungDownloadBanner, res.Value.IsDownloadDeviceDetected ? NotificationTone.Success : NotificationTone.Info);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Warning);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDetectDownloadMode))]
    public async Task PrintPitAsync()
    {
        if (_samsungOdinService is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _samsungOdinService.ReadPitAsync(outputPitPath: null, SelectedOdinTransport).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    CapturedPitRawOutput = res.Value;
                    var parsedEntries = SamsungFirmwareSafetyParser.ParsePitEntries(res.Value);
                    SamsungPitOutputText = parsedEntries.Count > 0
                        ? $"Parsed {parsedEntries.Count} PIT entries: {string.Join(", ", parsedEntries.Take(12).Select(p => p.PartitionName))}{(parsedEntries.Count > 12 ? " ..." : string.Empty)}\n{res.Value}"
                        : res.Value;
                    OdinValidationReport = null;
                    NotifyCommands();
                    SetFeedback(
                        parsedEntries.Count > 0
                            ? $"Read Samsung PIT partition table ({parsedEntries.Count} partitions parsed). Re-run Validate Odin Package to diff slots."
                            : "Read Samsung PIT partition table successfully.",
                        NotificationTone.Success);
                }
                else
                {
                    CapturedPitRawOutput = null;
                    SamsungPitOutputText = res.Error.Message;
                    SetFeedback(res.Error.Message, NotificationTone.Warning);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanValidateOdin))]
    public async Task ValidateOdinPlanAsync()
    {
        if (_samsungOdinService is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _samsungOdinService.ValidateOdinPlanAsync(
                GetLoadedOdinSlots(),
                SamsungDiagnostics,
                SamsungDownloadInfo,
                CapturedPitRawOutput,
                SelectedOdinTransport).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    OdinValidationReport = res.Value;
                    OdinChecks.Clear();
                    foreach (var c in res.Value.Checks) OdinChecks.Add(c);
                    OdinValidationSummary = res.Value.CanFlash
                        ? $"READY ({res.Value.LoadedSlotCount} slot(s)) — {res.Value.PassCount} passed, {res.Value.WarningCount} advisory warnings, 0 blockers."
                        : $"BLOCKED — {res.Value.BlockCount} critical blocker(s), {res.Value.PassCount} passed.";
                    SetFeedback(OdinValidationSummary, res.Value.CanFlash ? NotificationTone.Success : NotificationTone.Warning);
                    NotifyCommands();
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

    [RelayCommand(CanExecute = nameof(CanFlashOdin))]
    public async Task FlashOdinFirmwareAsync()
    {
        if (_samsungOdinService is null || IsBusy || !HasAnyOdinSlot) return;
        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyFlashingOdinTitle,
                string.Format(Localization.Strings.BusyFlashingOdinDetailFormat, GetLoadedOdinSlots().Count));
            var progress = new Progress<SamsungFlashProgress>(p => _dispatcher.Post(() => busy.ReportProgress(p.Detail, p.Percent)));
            var res = await _samsungOdinService.FlashOdinPackagesAsync(
                GetLoadedOdinSlots(),
                SamsungDiagnostics,
                OdinNoReboot,
                IsAdvancedMode,
                SelectedOdinTransport,
                CapturedPitRawOutput,
                progress).ConfigureAwait(false);
            await DispatchAsync(async () =>
            {
                if (res.IsSuccess)
                {
                    SetFeedback($"Samsung Odin firmware flash completed via {SelectedOdinTransport}.", NotificationTone.Success);
                    _workspace.Notify("Samsung firmware flash completed.", NotificationTone.Success);
                    await LoadHistoryAsync($"odin:{SamsungDiagnostics?.Model ?? "samsung"}").ConfigureAwait(true);
                }
                else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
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
    private string _payloadBaseImagesDirectory = string.Empty;

    [ObservableProperty]
    private string _avbInspectionSummary = string.Empty;

    partial void OnAvbInspectionSummaryChanged(string value) => OnPropertyChanged(nameof(HasAvbInspection));

    public bool HasAvbInspection => !string.IsNullOrWhiteSpace(AvbInspectionSummary);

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
    public bool CanExtractPayloadPartitions => !IsBusy && HasSelectedPackage && (SelectedInspection?.HasPayloadBin == true);
    public bool HasDynamicPartitions => DynamicPartitions.Count > 0 || !string.IsNullOrEmpty(DynamicPartitionSummary);
    public bool CanInspectDynamicPartitions => !IsBusy && HasTargetDevice;
    public bool CanImport => !IsBusy && !string.IsNullOrWhiteSpace(ImportArchivePath) && !string.IsNullOrWhiteSpace(ImportManufacturer) && !string.IsNullOrWhiteSpace(ImportModel);
    public bool CanValidate => !IsBusy && HasSelectedPackage && HasTargetDevice;
    public bool CanFlash => !IsBusy && HasSelectedPackage && HasTargetDevice && IsAdvancedMode && CompatibilityReport?.CanFlash == true;

    partial void OnImportArchivePathChanged(string value) => NotifyCommands();
    partial void OnImportManufacturerChanged(string value) => NotifyCommands();
    partial void OnImportModelChanged(string value) => NotifyCommands();
    partial void OnSelectedInspectionChanged(FirmwareArchiveInspection? value) => NotifyCommands();
    partial void OnIsBusyChanged(bool value) => NotifyCommands();
    partial void OnHasTargetDeviceChanged(bool value) => NotifyCommands();
    partial void OnIsAdvancedModeChanged(bool value) => NotifyCommands();

    partial void OnSelectedPackageChanged(FirmwarePackageRecord? value)
    {
        AuditHistory.Clear();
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

    [RelayCommand]
    public async Task BrowseHashSidecarAsync()
    {
        var picked = await _filePicker.PickFileForUploadAsync("Select SHA-256 / SHA-512 Checksum Sidecar (.sha256, .txt, SHA256SUMS)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
        {
            return;
        }

        try
        {
            var raw = await File.ReadAllTextAsync(picked).ConfigureAwait(true);
            var targetFile = !string.IsNullOrWhiteSpace(ImportArchivePath) ? ImportArchivePath : SelectedPackage?.ArchivePath;
            if (DynamicPartitionAndHashAdvisor.TryExtractChecksumFromManifestText(raw, targetFile, out var alg, out var digest))
            {
                ImportExpectedSha256 = digest;
                SetFeedback($"Loaded {alg} digest from '{Path.GetFileName(picked)}' ({digest[..16]}...).", NotificationTone.Info);
            }
            else
            {
                SetFeedback($"No valid SHA-256 or SHA-512 digest found inside '{Path.GetFileName(picked)}'.", NotificationTone.Warning);
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"Failed to read checksum sidecar: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand]
    public async Task VerifyLocalChecksumAsync()
    {
        var filePath = !string.IsNullOrWhiteSpace(ImportArchivePath) ? ImportArchivePath : SelectedPackage?.ArchivePath;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            SetFeedback("Choose an archive path or select a library package first.", NotificationTone.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(ImportExpectedSha256))
        {
            SetFeedback("Enter or load an expected SHA-256/SHA-512 checksum first.", NotificationTone.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            var result = await DynamicPartitionAndHashAdvisor.VerifyFileAgainstChecksumTextAsync(filePath, ImportExpectedSha256)
                .ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                SetFeedback(result.Summary, result.IsMatch ? NotificationTone.Success : NotificationTone.Error);
                _workspace.Notify(result.Summary, result.IsMatch ? NotificationTone.Success : NotificationTone.Error);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DispatchAsync(() => SetFeedback($"Checksum verification failed: {ex.Message}", NotificationTone.Error)).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand]
    public async Task BrowsePayloadBaseDirectoryAsync()
    {
        var dir = await _filePicker.PickDestinationFolderAsync("Select extracted base .img folder (for incremental SOURCE_COPY OTAs)").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            PayloadBaseImagesDirectory = dir;
            SetFeedback($"Incremental payload base directory set: {dir}", NotificationTone.Info);
        }
    }

    [RelayCommand]
    public void ClearPayloadBaseDirectory()
    {
        PayloadBaseImagesDirectory = string.Empty;
    }

    [RelayCommand]
    public async Task InspectLocalImageAvbAsync()
    {
        var path = !string.IsNullOrWhiteSpace(ImportArchivePath)
            && File.Exists(ImportArchivePath)
            && ImportArchivePath.EndsWith(".img", StringComparison.OrdinalIgnoreCase)
                ? ImportArchivePath
                : await _filePicker.PickFileForUploadAsync("Select vbmeta.img / boot.img / init_boot.img to inspect AVB0").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var report = await AvbVBMetaInspector.InspectFileAsync(path).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                AvbInspectionSummary = report.SecurityWarnings.Count > 0
                    ? $"{report.Summary}\n{string.Join(" | ", report.SecurityWarnings)}"
                    : report.Summary;
                var tone = report.SecurityWarnings.Count > 0 ? NotificationTone.Warning : NotificationTone.Success;
                SetFeedback(report.Summary, tone);
                _workspace.Notify(report.Summary, tone);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DispatchAsync(() =>
            {
                AvbInspectionSummary = string.Empty;
                SetFeedback($"AVB inspection failed: {ex.Message}", NotificationTone.Error);
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanInspectDynamicPartitions))]
    public void InspectDynamicPartitions()
    {
        var dev = _deviceRegistry.SelectedDevice;
        if (dev is null)
        {
            return;
        }

        DynamicPartitions.Clear();
        if (dev.FastbootInfo is { Variables.Count: > 0 } fb)
        {
            var report = DynamicPartitionAndHashAdvisor.ParseFromFastbootVariables(dev.Serial, fb.Variables);
            foreach (var p in report.Partitions)
            {
                DynamicPartitions.Add(p);
            }

            DynamicPartitionSummary = report.Summary;
            SetFeedback(report.Summary, NotificationTone.Info);
        }
        else if (dev.Info is { } info)
        {
            var props = new List<DeviceProperty>();
            if (!string.IsNullOrWhiteSpace(info.ActiveSlot))
            {
                props.Add(new DeviceProperty("current-slot", info.ActiveSlot));
            }
            if (info.Properties.Any(p => string.Equals(p.Key, "ro.boot.dynamic_partitions", StringComparison.Ordinal) && string.Equals(p.Value, "true", StringComparison.OrdinalIgnoreCase)))
            {
                props.Add(new DeviceProperty("super-partition-name", "super"));
            }

            var report = DynamicPartitionAndHashAdvisor.ParseFromFastbootVariables(dev.Serial, props);
            DynamicPartitionSummary = $"{report.Summary} (Boot into Fastbootd to enumerate full logical partition extents.)";
            SetFeedback(DynamicPartitionSummary, NotificationTone.Info);
        }
        else
        {
            DynamicPartitionSummary = "Connect in Fastboot / Fastbootd or ADB System mode to inspect super & A/B slot layout.";
            SetFeedback(DynamicPartitionSummary, NotificationTone.Warning);
        }

        OnPropertyChanged(nameof(HasDynamicPartitions));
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

    [RelayCommand(CanExecute = nameof(CanExtractPayloadPartitions))]
    public async Task ExtractPayloadBootPartitionsAsync()
    {
        if (SelectedPackage is null || SelectedInspection is null || !SelectedInspection.HasPayloadBin || IsBusy)
        {
            return;
        }

        string[] priorityOrder = ["init_boot", "boot", "vendor_boot", "dtbo", "vbmeta", "recovery"];
        var available = SelectedInspection.Partitions.Select(p => p.PartitionName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = priorityOrder.Where(available.Contains).ToList();
        if (targets.Count == 0)
        {
            targets = SelectedInspection.Partitions
                .Where(p => p.IsAllowlistedPartition)
                .Select(p => p.PartitionName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (targets.Count == 0)
        {
            SetFeedback("No extractable allowlisted partitions were listed in the payload.bin manifest.", NotificationTone.Warning);
            return;
        }

        var folder = await _filePicker.PickDestinationFolderAsync($"Select destination folder for payload.bin images ({string.Join(", ", targets)})").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyExtractingPayloadTitle,
                string.Format(Localization.Strings.BusyExtractingPayloadDetailFormat, Path.GetFileName(SelectedPackage.ArchivePath)));
            var progress = new Progress<double>(pct =>
                _dispatcher.Post(() => busy.ReportProgress($"Extracting {string.Join(", ", targets)} ({pct * 100.0:0}%)...", pct * 100.0)));
            var baseDir = string.IsNullOrWhiteSpace(PayloadBaseImagesDirectory) ? null : PayloadBaseImagesDirectory.Trim();
            var res = await _firmwareService.ExtractPayloadPartitionsAsync(SelectedPackage.Id, targets, folder, baseDir, progress).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var msg = $"Extracted {res.Value.ExtractedImagePaths.Count} partition(s) ({string.Join(", ", res.Value.ExtractedImagePaths.Keys)}) to {folder} ({res.Value.VerifiedPartitions.Count} SHA-256 verified).";
                    SetFeedback(msg, NotificationTone.Success);
                    _workspace.Notify(msg, NotificationTone.Success);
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
        OnPropertyChanged(nameof(CanExtractPayloadPartitions));
        OnPropertyChanged(nameof(HasDynamicPartitions));
        OnPropertyChanged(nameof(CanInspectDynamicPartitions));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanValidate));
        OnPropertyChanged(nameof(CanFlash));
        OnPropertyChanged(nameof(CanReadSamsungAdb));
        OnPropertyChanged(nameof(CanDetectDownloadMode));
        OnPropertyChanged(nameof(CanValidateOdin));
        OnPropertyChanged(nameof(CanFlashOdin));
        ImportPackageCommand.NotifyCanExecuteChanged();
        ExtractPayloadBootPartitionsCommand.NotifyCanExecuteChanged();
        InspectDynamicPartitionsCommand.NotifyCanExecuteChanged();
        RunCompatibilityCheckCommand.NotifyCanExecuteChanged();
        FlashSelectedPackageCommand.NotifyCanExecuteChanged();
        ReadSamsungInfoCommand.NotifyCanExecuteChanged();
        RebootToDownloadModeCommand.NotifyCanExecuteChanged();
        DetectDownloadModeCommand.NotifyCanExecuteChanged();
        PrintPitCommand.NotifyCanExecuteChanged();
        ValidateOdinPlanCommand.NotifyCanExecuteChanged();
        FlashOdinFirmwareCommand.NotifyCanExecuteChanged();
        NotifyBatchCommandsChanged();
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
