using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Application.UseCases;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Platform.Abstractions;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class MdnsServiceItemViewModel(
    MdnsWirelessService service,
    Action<MdnsWirelessService> applyEndpoint,
    Func<MdnsWirelessService, Task>? connectEndpoint = null) : ViewModelBase
{
    public MdnsWirelessService Service { get; } = service;

    public string InstanceName => Service.InstanceName;

    public string Endpoint => Service.Endpoint;

    public string KindLabel => Service.Kind switch
    {
        WirelessServiceKind.TlsPairing => "Pairing Service",
        WirelessServiceKind.TlsConnect => "Connect Service",
        _ => Service.ServiceType,
    };

    public bool CanDirectConnect => Service.Kind == WirelessServiceKind.TlsConnect && connectEndpoint is not null;

    [RelayCommand]
    private void UseEndpoint() => applyEndpoint(Service);

    [RelayCommand(CanExecute = nameof(CanDirectConnect))]
    private Task ConnectDirectAsync() => connectEndpoint is not null ? connectEndpoint(Service) : Task.CompletedTask;
}

public sealed partial class ConnectionCenterViewModel : ViewModelBase, IDisposable
{
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IDeviceMaintenanceService _maintenanceService;
    private readonly IDiagnosticsService _diagnosticsService;
    private readonly IDeviceQuirkAdvisor _quirkAdvisor;
    private readonly IPlatformService _platformService;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly IPlatformToolsDownloader? _platformToolsDownloader;
    private readonly IConfirmationService? _confirmationService;
    private readonly ICompanionVerificationService? _companionService;
    private readonly ISettingsService? _settingsService;
    private readonly IAppManagerService? _appManagerService;
    private readonly ILocalApkInspector? _localApkInspector;
    private readonly IHostFilePicker? _filePicker;
    private readonly IEmbeddedMirrorSetupService? _embeddedMirrorSetupService;
    private CancellationTokenSource? _qrPairingCts;
    private CancellationTokenSource? _autoMdnsCts;
    private string? _lastCompanionInspectionKey;
    private string _lastMdnsSignature = string.Empty;
    private string _lastWirelessSignature = string.Empty;
    private string _lastDiagSignature = string.Empty;
    private string _lastQuirksSignature = string.Empty;
    private string _lastLocationsSignature = string.Empty;
    private bool _disposed;

    [ObservableProperty]
    private bool _isBusyTools;

    [ObservableProperty]
    private bool _isQrPairingActive;

    [ObservableProperty]
    private Geometry? _qrCodeGeometry;

    [ObservableProperty]
    private int _qrCanvasSize = 37;

    [ObservableProperty]
    private string _qrPairingServiceLabel = string.Empty;

    [ObservableProperty]
    private string _qrPairingStatusText = "Generate an ephemeral QR code, then scan it from Developer options > Wireless debugging > Pair device with QR code.";

    [ObservableProperty]
    private string _scrcpySummary = "Not checked (optional)";

    [ObservableProperty]
    private string _hostOsSummary = string.Empty;

    [ObservableProperty]
    private string _adbStatus = string.Empty;

    [ObservableProperty]
    private string _adbVersion = string.Empty;

    [ObservableProperty]
    private string _adbPath = string.Empty;

    [ObservableProperty]
    private string _adbSource = string.Empty;

    [ObservableProperty]
    private bool _isAdbAvailable;

    [ObservableProperty]
    private string _fastbootStatus = string.Empty;

    [ObservableProperty]
    private string _fastbootVersion = string.Empty;

    [ObservableProperty]
    private string _fastbootPath = string.Empty;

    [ObservableProperty]
    private string _fastbootSource = string.Empty;

    [ObservableProperty]
    private bool _isFastbootAvailable;

    [ObservableProperty]
    private string _usbMonitorSummary = string.Empty;

    [ObservableProperty]
    private string _mdnsSummary = "Checking...";

    [ObservableProperty]
    private string _pairingEndpointInput = string.Empty;

    [ObservableProperty]
    private string _pairingCodeInput = string.Empty;

    [ObservableProperty]
    private string _connectEndpointInput = string.Empty;

    [ObservableProperty]
    private bool _isWirelessBusy;

    [ObservableProperty]
    private bool _hasMdnsServices;

    [ObservableProperty]
    private bool _hasActiveWirelessDevices;

    [ObservableProperty]
    private bool _autoConnectAfterPair = true;

    [ObservableProperty]
    private bool _autoScanMdnsWhileOpen = true;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _hasQuirkHints;

    [ObservableProperty]
    private bool _isDownloadingPlatformTools;

    [ObservableProperty]
    private bool _isCompanionConfigured;

    [ObservableProperty]
    private string _companionProfileLabel = "Not configured";

    [ObservableProperty]
    private string _companionStatusBadge = "Not Configured";

    [ObservableProperty]
    private string _companionSummaryText = "Optional helper detection is unconfigured. All standard ADB and Fastboot features remain fully available.";

    [ObservableProperty]
    private bool _canInspectCompanion;

    [ObservableProperty]
    private bool _canInstallCompanionApk;

    [ObservableProperty]
    private bool _canAutoSetupCompanion;

    [ObservableProperty]
    private bool _isCompanionBusy;

    [ObservableProperty]
    private bool _hasCompanionDetails;

    [ObservableProperty]
    private string _tcpIpPortInput = "5555";

    [ObservableProperty]
    private string _tcpIpTargetSummary = "No online USB ADB device selected.";

    [ObservableProperty]
    private bool _canEnableTcpIp;

    [ObservableProperty]
    private bool _canRevertToUsb;

    [ObservableProperty]
    private string _tcpIpStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasTcpIpStatus;

    public ConnectionCenterViewModel(
        IDeviceRegistry deviceRegistry,
        IDeviceMaintenanceService maintenanceService,
        IDiagnosticsService diagnosticsService,
        IPlatformService platformService,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher,
        IDeviceQuirkAdvisor? quirkAdvisor = null,
        IPlatformToolsDownloader? platformToolsDownloader = null,
        IConfirmationService? confirmationService = null,
        ICompanionVerificationService? companionService = null,
        ISettingsService? settingsService = null,
        IAppManagerService? appManagerService = null,
        ILocalApkInspector? localApkInspector = null,
        IHostFilePicker? filePicker = null,
        IEmbeddedMirrorSetupService? embeddedMirrorSetupService = null)
    {
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _diagnosticsService = diagnosticsService ?? throw new ArgumentNullException(nameof(diagnosticsService));
        _quirkAdvisor = quirkAdvisor ?? new DeviceQuirkAdvisor();
        _platformService = platformService ?? throw new ArgumentNullException(nameof(platformService));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _platformToolsDownloader = platformToolsDownloader;
        _confirmationService = confirmationService;
        _companionService = companionService;
        _settingsService = settingsService;
        _appManagerService = appManagerService;
        _localApkInspector = localApkInspector;
        _filePicker = filePicker;
        _embeddedMirrorSetupService = embeddedMirrorSetupService;

        HostOsSummary = $"{_platformService.OperatingSystem} — {_platformService.OperatingSystemDescription}";
        TroubleshootingHints = _platformService.GetConnectionTroubleshootingHints();
        PlatformLimitations = _platformService.GetKnownLimitations();

        _deviceRegistry.StateChanged += OnExternalChanged;
        _workspace.ModeChanged += OnExternalChanged;
        _workspace.PrivacyChanged += OnExternalChanged;
        _workspace.SectionChanged += OnWorkspaceSectionChanged;
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged += OnSettingsChanged;
        }

        Synchronize();
        EnsureAutoMdnsMonitorState();
    }

    public IReadOnlyList<string> TroubleshootingHints { get; }

    public IReadOnlyList<string> PlatformLimitations { get; }

    public ObservableCollection<DeviceDiagnostic> Diagnostics { get; } = [];

    public ObservableCollection<DeviceQuirkHint> QuirkHints { get; } = [];

    public ObservableCollection<string> CompanionDetails { get; } = [];

    public ObservableCollection<MdnsServiceItemViewModel> DiscoveredServices { get; } = [];

    public ObservableCollection<DeviceCardViewModel> ActiveWirelessDevices { get; } = [];

    public ObservableCollection<string> SearchedLocations { get; } = [];

    private bool CanRunTools => !IsBusyTools && !IsDownloadingPlatformTools;
    private bool CanRunWireless => !IsWirelessBusy;

    [RelayCommand(CanExecute = nameof(CanRunTools))]
    private async Task RedetectToolsAsync()
    {
        if (IsBusyTools || IsDownloadingPlatformTools) return;
        IsBusyTools = true;
        RedetectToolsCommand.NotifyCanExecuteChanged();
        try
        {
            var (_, outcome) = await _maintenanceService.RedetectToolsAsync().ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify("Platform tools re-evaluated.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyTools = false;
            RedetectToolsCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTools))]
    private async Task DownloadPlatformToolsAsync()
    {
        if (_platformToolsDownloader is null || _confirmationService is null || IsDownloadingPlatformTools || IsBusyTools)
        {
            return;
        }

        IsDownloadingPlatformTools = true;
        DownloadPlatformToolsCommand.NotifyCanExecuteChanged();
        try
        {
            var manifestRes = await _platformToolsDownloader.FetchLatestManifestAsync().ConfigureAwait(true);
            if (!manifestRes.IsSuccess)
            {
                _workspace.Notify(manifestRes.Error.Message, NotificationTone.Error);
                return;
            }

            var manifest = manifestRes.Value;
            var accepted = await _confirmationService.ConfirmAsync(new ConfirmationRequest
            {
                Title = "Accept Android SDK License & Download Platform-Tools",
                Message = $"Download and verify official Google Android SDK Platform-Tools r{manifest.Version} into DroidForge's per-user tools directory?",
                Risk = RiskLevel.Low,
                DataLossPossible = false,
                ConfirmButtonText = "I Agree & Install",
                Details =
                [
                    $"Source: {manifest.DownloadUrl}",
                    $"Expected Size: {manifest.ExpectedSizeBytes:N0} bytes ({manifest.ChecksumAlgorithm.ToUpperInvariant()}: {manifest.ExpectedChecksumHex})",
                    $"Destination: {_platformToolsDownloader.InstallDirectory}",
                    "By clicking 'I Agree & Install', you accept the Google Android Software Development Kit License Agreement (https://developer.android.com/studio/terms).",
                    "No existing tools are modified if cryptographic checksum verification fails.",
                ],
            }).ConfigureAwait(true);

            if (!accepted)
            {
                return;
            }

            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyDownloadingPlatformToolsTitle,
                string.Format(Localization.Strings.BusyDownloadingPlatformToolsDetailFormat, manifest.Version),
                0);
            var progress = new Progress<string>(msg =>
            {
                double? pct = WorkspaceContext.TryExtractProgressPercent(msg, out var parsed) ? parsed : null;
                busy.ReportProgress(msg, pct);
                _workspace.Notify(msg, NotificationTone.Info);
            });
            var res = await _platformToolsDownloader.DownloadAndInstallAsync(
                androidSdkLicenseAccepted: true,
                expectedManifest: manifest,
                progress: progress).ConfigureAwait(true);

            if (!res.IsSuccess)
            {
                _workspace.Notify(res.Error.Message, NotificationTone.Error);
                return;
            }

            await _maintenanceService.RedetectToolsAsync().ConfigureAwait(true);
            _workspace.Notify(
                $"Installed & verified Platform-Tools r{res.Value.Version} (SHA-256: {res.Value.ArchiveSha256Hex[..12]}...).",
                NotificationTone.Success);
        }
        finally
        {
            IsDownloadingPlatformTools = false;
            DownloadPlatformToolsCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTools))]
    private async Task StartAdbServerAsync()
    {
        if (IsBusyTools) return;
        IsBusyTools = true;
        try
        {
            var (_, outcome) = await _maintenanceService.StartAdbServerAsync().ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify("ADB server is running.", NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyTools = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunTools))]
    private async Task RestartAdbServerAsync()
    {
        if (IsBusyTools) return;
        IsBusyTools = true;
        try
        {
            var (_, outcome) = await _maintenanceService.RestartAdbServerAsync().ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify("ADB server restarted and devices refreshed.", NotificationTone.Success);
            }
            else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsBusyTools = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunWireless))]
    private async Task DiscoverWirelessAsync()
    {
        if (IsWirelessBusy) return;
        IsWirelessBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.DiscoverWirelessServicesAsync().ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify($"Discovered {outcome.Value.Count} mDNS Wireless Debugging service(s).", NotificationTone.Info);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Warning);
            }
        }
        finally
        {
            IsWirelessBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunWireless))]
    private async Task PairWirelessAsync()
    {
        if (IsWirelessBusy) return;

        var endpoint = PairingEndpointInput;
        var code = PairingCodeInput;
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(code))
        {
            _workspace.Notify("Enter both the pairing IP:port endpoint and the 6-digit pairing code.", NotificationTone.Warning);
            return;
        }

        IsWirelessBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.PairWirelessDeviceAsync(endpoint, code).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                // Clear ephemeral pairing code once pairing succeeds so secrets do not linger in UI state.
                PairingCodeInput = string.Empty;
                _workspace.Notify(outcome.Value, NotificationTone.Success);
                if (AutoConnectAfterPair)
                {
                    await TryAutoConnectPairedHostAsync(endpoint).ConfigureAwait(true);
                }
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsWirelessBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunWireless))]
    private async Task ConnectWirelessAsync()
    {
        if (IsWirelessBusy) return;
        IsWirelessBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.ConnectWirelessDeviceAsync(ConnectEndpointInput).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify(outcome.Value, NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsWirelessBusy = false;
        }
    }

    [RelayCommand]
    private Task DisconnectTypedEndpointAsync() => DisconnectEndpointCoreAsync(ConnectEndpointInput);

    [RelayCommand]
    private async Task EnableTcpIpModeAsync()
    {
        var usbTarget = ResolveUsbTcpIpTarget();
        if (usbTarget is null)
        {
            _workspace.Notify("Connect and select an online USB ADB System device to switch to TCP/IP mode.", NotificationTone.Warning);
            return;
        }

        if (!int.TryParse(TcpIpPortInput?.Trim(), out var port) || port is < 1024 or > 65535)
        {
            _workspace.Notify("Enter a valid ADB TCP/IP port between 1024 and 65535 (default: 5555).", NotificationTone.Warning);
            return;
        }

        IsWirelessBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.EnableWirelessTcpIpAsync(usbTarget.Serial, port).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                TcpIpStatusText = outcome.Value;
                HasTcpIpStatus = true;
                _workspace.Notify($"ADB TCP/IP enabled on port {port}. Remember to revert to USB or reboot when done.", NotificationTone.Success);
            }
            else if (outcome.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsWirelessBusy = false;
            Synchronize();
        }
    }

    [RelayCommand]
    private async Task RevertAdbToUsbAsync()
    {
        var target = ResolveRevertUsbTarget();
        if (target is null)
        {
            _workspace.Notify("Select or connect an online ADB System device to run 'adb usb'.", NotificationTone.Warning);
            return;
        }

        IsWirelessBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.RevertAdbToUsbAsync(target.Serial).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                TcpIpStatusText = outcome.Value;
                HasTcpIpStatus = true;
                _workspace.Notify(outcome.Value, NotificationTone.Success);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsWirelessBusy = false;
            Synchronize();
        }
    }

    [RelayCommand]
    private void OpenSettings() => _workspace.NavigateTo(Modules.NavigationSectionId.Settings);

    [RelayCommand]
    private async Task AutoSetupCompanionAsync()
    {
        if (_embeddedMirrorSetupService is null)
        {
            await InstallCompanionApkAsync().ConfigureAwait(true);
            return;
        }

        var target = _deviceRegistry.SelectedDevice
            ?? _deviceRegistry.Devices.FirstOrDefault(d =>
                d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System);
        if (target is null || target.Engine != DeviceEngine.Adb || target.Status != DeviceStatus.Online || target.Mode != DeviceMode.System)
        {
            _workspace.Notify("Select an online ADB System device before setting up the companion APK.", NotificationTone.Warning);
            return;
        }

        IsCompanionBusy = true;
        SynchronizeCompanionState();
        try
        {
            var preflightRes = await _embeddedMirrorSetupService.InspectPrerequisitesAsync(target.Serial).ConfigureAwait(true);
            if (!preflightRes.IsSuccess)
            {
                _workspace.Notify(preflightRes.Error.Message, NotificationTone.Error);
                return;
            }

            var preflight = preflightRes.Value;
            if (preflight.Action is EmbeddedMirrorSetupAction.Ready or EmbeddedMirrorSetupAction.FfmpegMissing)
            {
                if (preflight.CompanionStatus is not null)
                {
                    ApplyCompanionVerificationResult(preflight.CompanionStatus);
                }

                _workspace.Notify("DroidForge Companion is already installed and verified.", NotificationTone.Success);
                return;
            }

            if (preflight.Action is EmbeddedMirrorSetupAction.InstallAndPinLocalApk or EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk)
            {
                var apk = preflight.LocalApkCandidate!;
                var details = preflight.LocalApkDetails!;
                var confirmed = _confirmationService is null || await _confirmationService.ConfirmAsync(new ConfirmationRequest
                {
                    Title = preflight.Action == EmbeddedMirrorSetupAction.UpgradeAndPinLocalApk
                        ? "Update & Pin Companion APK?"
                        : "Install & Pin Companion APK?",
                    Message = $"{preflight.Summary} Confirm to install '{Path.GetFileName(apk.FilePath)}' onto '{target.DisplayName}' and pin its SHA-256 signer.",
                    Risk = RiskLevel.Low,
                    DataLossPossible = false,
                    ConfirmButtonText = "Install & Pin",
                    Details =
                    [
                        $"Package: {details.PackageName} (v{details.VersionName ?? "?"} / code {details.VersionCode?.ToString() ?? "?"})",
                        $"APK: {apk.FilePath}",
                        $"Signer SHA-256: {details.Signing?.Sha256Fingerprint ?? "Unavailable"}",
                    ],
                }).ConfigureAwait(true);

                if (!confirmed)
                {
                    return;
                }

                var installRes = await _embeddedMirrorSetupService.InstallAndPinCompanionAsync(target.Serial, apk.FilePath).ConfigureAwait(true);
                if (!installRes.IsSuccess)
                {
                    _workspace.Notify(installRes.Error.Message, NotificationTone.Error);
                    return;
                }

                ApplyCompanionVerificationResult(installRes.Value);
                _workspace.Notify(installRes.Value.Summary, installRes.Value.State == CompanionVerificationState.Verified ? NotificationTone.Success : NotificationTone.Info);
                return;
            }

            if (preflight.Action == EmbeddedMirrorSetupAction.PinAlreadyInstalled)
            {
                var profile = preflight.ProposedProfile;
                var confirmed = _confirmationService is null || await _confirmationService.ConfirmAsync(new ConfirmationRequest
                {
                    Title = "Pin Installed Companion Identity?",
                    Message = $"{preflight.Summary} Confirm to trust and pin this X.509 SHA-256 fingerprint?",
                    Risk = RiskLevel.Low,
                    DataLossPossible = false,
                    ConfirmButtonText = "Pin Signer",
                    Details =
                    [
                        $"Package: {profile?.PackageName ?? "com.droidforge.companion"}",
                        $"Signer SHA-256: {profile?.ExpectedSignerSha256 ?? "Unavailable"}",
                    ],
                }).ConfigureAwait(true);

                if (!confirmed)
                {
                    return;
                }

                var pinRes = await _embeddedMirrorSetupService.PinInstalledCompanionAsync(target.Serial).ConfigureAwait(true);
                if (!pinRes.IsSuccess)
                {
                    _workspace.Notify(pinRes.Error.Message, NotificationTone.Error);
                    return;
                }

                ApplyCompanionVerificationResult(pinRes.Value);
                _workspace.Notify(pinRes.Value.Summary, pinRes.Value.State == CompanionVerificationState.Verified ? NotificationTone.Success : NotificationTone.Info);
                return;
            }

            if (preflight.Action == EmbeddedMirrorSetupAction.PickCompanionApk)
            {
                IsCompanionBusy = false;
                await InstallCompanionApkAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            IsCompanionBusy = false;
            Synchronize();
        }
    }

    [RelayCommand]
    private async Task InstallCompanionApkAsync()
    {
        if (_filePicker is null)
        {
            return;
        }

        var path = await _filePicker.PickFileForUploadAsync("Select Android Companion APK to Install").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(path))
        {
            await InstallCompanionApkFromPathAsync(path).ConfigureAwait(true);
        }
    }

    public async Task InstallCompanionApkFromPathAsync(string apkPath)
    {
        if (_appManagerService is null || string.IsNullOrWhiteSpace(apkPath))
        {
            return;
        }

        var target = _deviceRegistry.SelectedDevice
            ?? _deviceRegistry.Devices.FirstOrDefault(d =>
                d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System);

        if (target is null || target.Engine != DeviceEngine.Adb || target.Status != DeviceStatus.Online || target.Mode != DeviceMode.System)
        {
            _workspace.Notify("Select an online ADB System device before installing a companion APK.", NotificationTone.Warning);
            return;
        }

        IsCompanionBusy = true;
        Synchronize();
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyInstallingCompanionTitle,
                string.Format(Localization.Strings.BusyInspectingApkDetailFormat, Path.GetFileName(apkPath)));
            LocalApkInspection? inspection = null;
            if (_localApkInspector is not null)
            {
                var inspectRes = await _localApkInspector.InspectAsync([apkPath]).ConfigureAwait(true);
                if (!inspectRes.IsSuccess)
                {
                    _workspace.Notify(inspectRes.Error.Message, NotificationTone.Error);
                    return;
                }

                inspection = inspectRes.Value;
            }

            busy.ReportProgress(string.Format(Localization.Strings.BusyInstallingCompanionOntoDeviceFormat, Path.GetFileName(apkPath), target.DisplayName));
            var (_, outcome) = await _appManagerService.InstallApksAsync(target.Serial, [apkPath]).ConfigureAwait(true);
            if (!outcome.IsSuccess)
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
                return;
            }

            _workspace.Notify("Installed companion APK onto device.", NotificationTone.Success);

            if (_settingsService is not null && inspection is not null && !string.IsNullOrWhiteSpace(inspection.PackageName))
            {
                var pinConfirmed = _confirmationService is null || await _confirmationService.ConfirmAsync(new ConfirmationRequest
                {
                    Title = "Pin Installed Companion Identity?",
                    Message = $"Pin '{inspection.PackageName}' and its X.509 signer SHA-256 fingerprint in DroidForge Settings for device '{target.DisplayName}'?",
                    Risk = RiskLevel.Low,
                    DataLossPossible = false,
                    ConfirmButtonText = "Pin Companion Profile",
                    Details =
                    [
                        $"Package: {inspection.PackageName}",
                        string.IsNullOrWhiteSpace(inspection.Signing?.Sha256Fingerprint)
                            ? "Signer SHA-256: Not extracted locally (package ID only)."
                            : $"Signer SHA-256: {inspection.Signing.Sha256Fingerprint}",
                    ],
                }).ConfigureAwait(true);

                if (pinConfirmed)
                {
                    var current = _settingsService.Current;
                    var updated = current with
                    {
                        CompanionProfile = new CompanionHelperProfile
                        {
                            DisplayName = string.IsNullOrWhiteSpace(inspection.DisplayTitle) ? "DroidForge Companion" : inspection.DisplayTitle,
                            PackageName = inspection.PackageName,
                            ExpectedSignerSha256 = inspection.Signing?.Sha256Fingerprint,
                            MinVersionCode = inspection.VersionCode,
                            AllowBaseApkPullFallback = true,
                        },
                    };
                    await _settingsService.UpdateAsync(updated).ConfigureAwait(true);
                }
            }
        }
        finally
        {
            IsCompanionBusy = false;
            Synchronize();
        }

        if (_companionService is not null && _settingsService?.Current.CompanionProfile is { PackageName.Length: > 0 })
        {
            await InspectCompanionAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task InspectCompanionAsync()
    {
        if (_companionService is null)
        {
            return;
        }

        var profile = _settingsService?.Current.CompanionProfile;
        if (profile is null || string.IsNullOrWhiteSpace(profile.PackageName))
        {
            Synchronize();
            _workspace.Notify("No optional companion helper profile is configured in Settings.", NotificationTone.Info);
            return;
        }

        var target = _deviceRegistry.SelectedDevice
            ?? _deviceRegistry.Devices.FirstOrDefault(d =>
                d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System);

        if (target is null || target.Engine != DeviceEngine.Adb || target.Status != DeviceStatus.Online || target.Mode != DeviceMode.System)
        {
            _workspace.Notify("Select an online ADB System device to inspect optional companion status.", NotificationTone.Warning);
            return;
        }

        IsCompanionBusy = true;
        CanInspectCompanion = false;
        try
        {
            var result = await _companionService.InspectCompanionAsync(target.Serial, profile).ConfigureAwait(true);
            CompanionDetails.Clear();
            _lastCompanionInspectionKey = BuildCompanionInspectionKey(target.Serial, profile);

            if (!result.IsSuccess)
            {
                CompanionStatusBadge = "Error";
                CompanionSummaryText = result.Error.Message;
                HasCompanionDetails = false;
                _workspace.Notify(result.Error.Message, NotificationTone.Error);
                return;
            }

            ApplyCompanionVerificationResult(result.Value);
            _lastCompanionInspectionKey = BuildCompanionInspectionKey(target.Serial, profile);
        }
        finally
        {
            IsCompanionBusy = false;
            Synchronize();
        }
    }

    private void ApplyCompanionVerificationResult(CompanionVerificationResult v)
    {
        CompanionDetails.Clear();
        CompanionStatusBadge = v.State switch
        {
            CompanionVerificationState.NotConfigured => "Not Configured",
            CompanionVerificationState.NotInstalled => "Not Installed",
            CompanionVerificationState.Verified => "Verified",
            CompanionVerificationState.PartiallyVerified => "Partially Verified",
            CompanionVerificationState.Mismatch => "Mismatch",
            CompanionVerificationState.Unverifiable => "Unverifiable",
            _ => v.State.ToString(),
        };
        CompanionSummaryText = v.Summary;
        foreach (var detail in v.Details)
        {
            CompanionDetails.Add(detail);
        }

        HasCompanionDetails = CompanionDetails.Count > 0;
    }

    [RelayCommand]
    public void StartQrPairing()
    {
        if (!IsAdbAvailable)
        {
            _workspace.Notify("ADB executable must be available before starting Wireless QR pairing.", NotificationTone.Warning);
            return;
        }

        StopQrPairingCore();
        var payload = WirelessQrPairingPayload.CreateEphemeral();
        var matrix = QrCodeMatrixEncoder.Encode(payload.QrText);
        var pathData = QrCodeMatrixEncoder.ToPathGeometryData(matrix, quietZone: 2);

        QrCanvasSize = matrix.GetLength(0) + 4;
        QrCodeGeometry = Geometry.Parse(pathData);
        QrPairingServiceLabel = payload.ServiceName;
        QrPairingStatusText = "Waiting for phone scan via mDNS (_adb-tls-pairing._tcp)... Expires in 3 minutes.";
        IsQrPairingActive = true;

        var cts = new CancellationTokenSource();
        _qrPairingCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested && DateTimeOffset.UtcNow < payload.ExpiresAt)
                {
                    var (_, discRes) = await _maintenanceService.DiscoverWirelessServicesAsync(token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) break;

                    if (discRes.IsSuccess)
                    {
                        var match = discRes.Value.FirstOrDefault(s =>
                            s.Kind == WirelessServiceKind.TlsPairing
                            && s.InstanceName.Contains(payload.ServiceName, StringComparison.OrdinalIgnoreCase));

                        if (match is not null)
                        {
                            _dispatcher.Post(() => QrPairingStatusText = $"Pairing with {match.Endpoint}...");
                            var (_, pairRes) = await _maintenanceService.PairWirelessDeviceAsync(match.Endpoint, payload.Password, token).ConfigureAwait(false);
                            _dispatcher.Post(() =>
                            {
                                StopQrPairingCore();
                                if (pairRes.IsSuccess)
                                {
                                    QrPairingStatusText = AutoConnectAfterPair
                                        ? $"Paired cleanly with {match.Endpoint}. Searching mDNS connect endpoint..."
                                        : $"Paired cleanly with {match.Endpoint}. Use Connect below or wait for mDNS discovery.";
                                    _workspace.Notify(pairRes.Value, NotificationTone.Success);
                                    if (AutoConnectAfterPair && !_disposed)
                                    {
                                        _ = TryAutoConnectPairedHostFromBackgroundAsync(match.Endpoint);
                                    }
                                }
                                else
                                {
                                    QrPairingStatusText = pairRes.Error.Message;
                                    _workspace.Notify(pairRes.Error.Message, NotificationTone.Error);
                                }
                            });
                            return;
                        }
                    }

                    await Task.Delay(1500, token).ConfigureAwait(false);
                }

                if (!token.IsCancellationRequested)
                {
                    _dispatcher.Post(() =>
                    {
                        StopQrPairingCore();
                        QrPairingStatusText = "QR pairing session expired. Generate a new QR code to try again.";
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    [RelayCommand]
    public void StopQrPairing()
    {
        StopQrPairingCore();
        QrPairingStatusText = "QR pairing stopped. Ephemeral pairing secret discarded.";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopQrPairingCore();
        StopAutoMdnsMonitor();
        _deviceRegistry.StateChanged -= OnExternalChanged;
        _workspace.ModeChanged -= OnExternalChanged;
        _workspace.PrivacyChanged -= OnExternalChanged;
        _workspace.SectionChanged -= OnWorkspaceSectionChanged;
        if (_settingsService is not null)
        {
            _settingsService.SettingsChanged -= OnSettingsChanged;
        }
    }

    partial void OnAutoScanMdnsWhileOpenChanged(bool value) => EnsureAutoMdnsMonitorState();

    private void OnWorkspaceSectionChanged(object? sender, Modules.NavigationSectionId section) =>
        _dispatcher.Post(EnsureAutoMdnsMonitorState);

    private void EnsureAutoMdnsMonitorState()
    {
        if (_disposed || !AutoScanMdnsWhileOpen || _workspace.CurrentSection != Modules.NavigationSectionId.ConnectionCenter)
        {
            StopAutoMdnsMonitor();
            return;
        }

        if (_autoMdnsCts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _autoMdnsCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested && !_disposed)
                {
                    if (IsAdbAvailable && !IsWirelessBusy && !IsQrPairingActive
                        && _workspace.CurrentSection == Modules.NavigationSectionId.ConnectionCenter)
                    {
                        await _maintenanceService.DiscoverWirelessServicesAsync(token).ConfigureAwait(false);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(4.5), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void StopAutoMdnsMonitor()
    {
        var prev = Interlocked.Exchange(ref _autoMdnsCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }
    }

    private async Task TryAutoConnectPairedHostFromBackgroundAsync(string pairedEndpoint)
    {
        var (_, connRes) = await _maintenanceService.TryConnectDiscoveredHostAsync(pairedEndpoint, TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (connRes.IsSuccess)
            {
                QrPairingStatusText = connRes.Value;
                _workspace.Notify(connRes.Value, NotificationTone.Success);
            }
            else if (connRes.Error.Code == ErrorCode.DeviceNotFound)
            {
                QrPairingStatusText = "Paired cleanly. Waiting for device's Wireless Debugging connect port on mDNS — click Connect or Scan LAN (mDNS).";
            }
        });
    }

    private async Task TryAutoConnectPairedHostAsync(string pairedEndpoint)
    {
        var (_, connRes) = await _maintenanceService.TryConnectDiscoveredHostAsync(pairedEndpoint, TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        if (connRes.IsSuccess)
        {
            _workspace.Notify(connRes.Value, NotificationTone.Success);
        }
        else if (connRes.Error.Code != ErrorCode.DeviceNotFound)
        {
            _workspace.Notify(connRes.Error.Message, NotificationTone.Warning);
        }
    }

    private async Task ConnectDiscoveredServiceAsync(MdnsWirelessService service)
    {
        if (IsWirelessBusy || service.Kind != WirelessServiceKind.TlsConnect)
        {
            return;
        }

        ConnectEndpointInput = service.Endpoint;
        await ConnectWirelessAsync().ConfigureAwait(true);
    }

    private void StopQrPairingCore()
    {
        var prev = Interlocked.Exchange(ref _qrPairingCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { } finally { prev.Dispose(); }
        }

        IsQrPairingActive = false;
        QrCodeGeometry = null;
        QrPairingServiceLabel = string.Empty;
    }

    private async Task DisconnectEndpointCoreAsync(string endpoint)
    {
        IsWirelessBusy = true;
        try
        {
            var (_, outcome) = await _maintenanceService.DisconnectWirelessDeviceAsync(endpoint).ConfigureAwait(true);
            if (outcome.IsSuccess)
            {
                _workspace.Notify(outcome.Value, NotificationTone.Info);
            }
            else
            {
                _workspace.Notify(outcome.Error.Message, NotificationTone.Error);
            }
        }
        finally
        {
            IsWirelessBusy = false;
        }
    }

    private void ApplyDiscoveredService(MdnsWirelessService service)
    {
        if (service.Kind == WirelessServiceKind.TlsPairing)
        {
            PairingEndpointInput = service.Endpoint;
        }
        else
        {
            ConnectEndpointInput = service.Endpoint;
        }
    }

    private void OnExternalChanged(object? sender, EventArgs e) => _dispatcher.Post(Synchronize);

    private void OnSettingsChanged(object? sender, AppSettings e) => _dispatcher.Post(Synchronize);

    private void Synchronize()
    {
        var state = _deviceRegistry.ConnectionState;
        var mask = _workspace.MaskSerialNumbers;
        IsAdvancedMode = _workspace.IsAdvancedMode;

        IsAdbAvailable = state.AdbTool.IsAvailable;
        AdbStatus = state.AdbTool.Status.ToString();
        AdbVersion = state.AdbTool.Version is { } av
            ? state.AdbTool.ProtocolVersion is { } pv ? $"{av} (protocol {pv})" : av
            : "Unavailable";
        AdbPath = state.AdbTool.Path ?? "Not resolved";
        AdbSource = state.AdbTool.Source.ToString();

        IsFastbootAvailable = state.FastbootTool.IsAvailable;
        FastbootStatus = state.FastbootTool.Status.ToString();
        FastbootVersion = state.FastbootTool.Version ?? "Unavailable";
        FastbootPath = state.FastbootTool.Path ?? "Not resolved";
        FastbootSource = state.FastbootTool.Source.ToString();

        UsbMonitorSummary = state.UsbMonitorDescription;
        ScrcpySummary = state.ScrcpyTool.IsAvailable
            ? $"scrcpy {state.ScrcpyTool.Version ?? "ready"} ({state.ScrcpyTool.Source})"
            : "Not installed (optional)";
        MdnsSummary = state.IsMdnsSupported switch
        {
            true => $"Ready ({state.MdnsVersion ?? "adb discovery"})",
            false => "Unavailable on host ADB",
            null => "Not checked yet",
        };

        var mdnsSig = string.Join('|', _deviceRegistry.DiscoveredWirelessServices.Select(s => $"{s.InstanceName}:{s.Endpoint}:{(int)s.Kind}"));
        if (!string.Equals(mdnsSig, _lastMdnsSignature, StringComparison.Ordinal))
        {
            _lastMdnsSignature = mdnsSig;
            DiscoveredServices.Clear();
            foreach (var svc in _deviceRegistry.DiscoveredWirelessServices)
            {
                DiscoveredServices.Add(new MdnsServiceItemViewModel(svc, ApplyDiscoveredService, ConnectDiscoveredServiceAsync));
            }
        }

        HasMdnsServices = DiscoveredServices.Count > 0;

        var wirelessDevs = _deviceRegistry.Devices.Where(d => d.ConnectionType is ConnectionType.WirelessTcp or ConnectionType.WirelessTls).ToArray();
        var selectedSerial = _deviceRegistry.SelectedDevice?.Serial;
        var wirelessSig = string.Join('|', wirelessDevs.Select(d => $"{d.Serial}:{(int)d.Status}:{(int)d.Mode}:{d.DisplayName}"))
            + $"|{selectedSerial}|{mask}|{IsAdvancedMode}";
        if (!string.Equals(wirelessSig, _lastWirelessSignature, StringComparison.Ordinal))
        {
            _lastWirelessSignature = wirelessSig;
            ActiveWirelessDevices.Clear();
            foreach (var dev in wirelessDevs)
            {
                var isSel = selectedSerial is not null && string.Equals(selectedSerial, dev.Serial, StringComparison.Ordinal);
                ActiveWirelessDevices.Add(new DeviceCardViewModel(
                    dev,
                    isSel,
                    mask,
                    IsAdvancedMode,
                    _deviceRegistry.SelectDevice,
                    DisconnectEndpointCoreAsync));
            }
        }

        HasActiveWirelessDevices = ActiveWirelessDevices.Count > 0;

        var diagItems = _diagnosticsService.Evaluate(state, _deviceRegistry.Devices, mask);
        var diagSig = string.Join('|', diagItems.Select(d => $"{(int)d.Severity}:{d.Title}:{d.Summary}:{d.Remediation}"));
        if (!string.Equals(diagSig, _lastDiagSignature, StringComparison.Ordinal))
        {
            _lastDiagSignature = diagSig;
            Diagnostics.Clear();
            foreach (var diag in diagItems)
            {
                Diagnostics.Add(diag);
            }
        }

        var quirkTarget = _deviceRegistry.SelectedDevice ?? _deviceRegistry.Devices.FirstOrDefault();
        var quirkItems = _quirkAdvisor.Analyze(quirkTarget);
        var quirkSig = string.Join('|', quirkItems.Select(q => $"{q.Id}:{q.Vendor}:{q.Title}:{q.Severity}:{q.Guidance}"));
        if (!string.Equals(quirkSig, _lastQuirksSignature, StringComparison.Ordinal))
        {
            _lastQuirksSignature = quirkSig;
            QuirkHints.Clear();
            foreach (var hint in quirkItems)
            {
                QuirkHints.Add(hint);
            }
        }

        HasQuirkHints = QuirkHints.Count > 0;

        SynchronizeCompanionState();
        SynchronizeTcpIpState(mask);

        var locSig = string.Join('|', state.AdbTool.SearchedLocations);
        if (!string.Equals(locSig, _lastLocationsSignature, StringComparison.Ordinal))
        {
            _lastLocationsSignature = locSig;
            SearchedLocations.Clear();
            foreach (var loc in state.AdbTool.SearchedLocations)
            {
                SearchedLocations.Add(loc);
            }
        }
    }

    private void SynchronizeCompanionState()
    {
        var profile = _settingsService?.Current.CompanionProfile;
        var configured = profile is not null && !string.IsNullOrWhiteSpace(profile.PackageName);
        IsCompanionConfigured = configured;
        CompanionProfileLabel = configured
            ? (string.IsNullOrWhiteSpace(profile!.DisplayName)
                ? profile.PackageName
                : $"{profile.DisplayName} ({profile.PackageName})")
            : "Not configured (optional)";

        var target = _deviceRegistry.SelectedDevice
            ?? _deviceRegistry.Devices.FirstOrDefault(d =>
                d.Engine == DeviceEngine.Adb && d.Status == DeviceStatus.Online && d.Mode == DeviceMode.System);
        var hasOnlineAdb = target is { Engine: DeviceEngine.Adb, Status: DeviceStatus.Online, Mode: DeviceMode.System };
        CanInspectCompanion = _companionService is not null && configured && hasOnlineAdb && !IsCompanionBusy;
        CanInstallCompanionApk = _appManagerService is not null && _filePicker is not null && hasOnlineAdb && !IsCompanionBusy;
        CanAutoSetupCompanion = _embeddedMirrorSetupService is not null && hasOnlineAdb && !IsCompanionBusy;

        var currentKey = configured && hasOnlineAdb ? BuildCompanionInspectionKey(target!.Serial, profile!) : null;
        if (!string.Equals(_lastCompanionInspectionKey, currentKey, StringComparison.Ordinal))
        {
            _lastCompanionInspectionKey = null;
            CompanionDetails.Clear();
            HasCompanionDetails = false;
            CompanionStatusBadge = configured ? (hasOnlineAdb ? "Ready to Inspect" : "Awaiting Device") : "Not Configured";
            CompanionSummaryText = configured
                ? (hasOnlineAdb
                    ? "Click 'Inspect Companion' to verify whether the optional helper package is installed and inspect its signer identity."
                    : "Connect or select an online ADB System device to inspect optional companion status.")
                : "No optional companion helper profile is configured. All standard ADB and Fastboot features remain available without one.";
        }
    }

    private static string BuildCompanionInspectionKey(string serial, CompanionHelperProfile profile) =>
        $"{serial}|{profile.PackageName}|{profile.ExpectedSignerSha256}|{profile.MinVersionCode}|{profile.AllowBaseApkPullFallback}";

    private AndroidDevice? ResolveUsbTcpIpTarget()
    {
        if (_deviceRegistry.SelectedDevice is { Engine: DeviceEngine.Adb, Status: DeviceStatus.Online, Mode: DeviceMode.System, ConnectionType: ConnectionType.Usb } sel)
        {
            return sel;
        }

        return _deviceRegistry.Devices.FirstOrDefault(d =>
            d.Engine == DeviceEngine.Adb
            && d.Status == DeviceStatus.Online
            && d.Mode == DeviceMode.System
            && d.ConnectionType == ConnectionType.Usb);
    }

    private AndroidDevice? ResolveRevertUsbTarget()
    {
        if (_deviceRegistry.SelectedDevice is { Engine: DeviceEngine.Adb, Status: DeviceStatus.Online, Mode: DeviceMode.System } sel
            && sel.ConnectionType is ConnectionType.WirelessTcp or ConnectionType.Usb)
        {
            return sel;
        }

        return _deviceRegistry.Devices.FirstOrDefault(d =>
            d.Engine == DeviceEngine.Adb
            && d.Status == DeviceStatus.Online
            && d.Mode == DeviceMode.System
            && d.ConnectionType == ConnectionType.WirelessTcp)
            ?? ResolveUsbTcpIpTarget();
    }

    private void SynchronizeTcpIpState(bool mask)
    {
        var usbTarget = ResolveUsbTcpIpTarget();
        var revertTarget = ResolveRevertUsbTarget();

        CanEnableTcpIp = IsAdbAvailable && usbTarget is not null && !IsWirelessBusy;
        CanRevertToUsb = IsAdbAvailable && revertTarget is not null && !IsWirelessBusy;

        if (usbTarget is not null)
        {
            var shownSerial = mask ? DroidForge.Core.ValueObjects.SerialMasker.Mask(usbTarget.Serial) : usbTarget.Serial;
            TcpIpTargetSummary = $"USB target: {usbTarget.DisplayName} ({shownSerial})";
        }
        else if (revertTarget is { ConnectionType: ConnectionType.WirelessTcp })
        {
            var shownSerial = mask ? DroidForge.Core.ValueObjects.SerialMasker.Mask(revertTarget.Serial) : revertTarget.Serial;
            TcpIpTargetSummary = $"Wireless TCP target active: {revertTarget.DisplayName} ({shownSerial})";
        }
        else
        {
            TcpIpTargetSummary = "Connect an online USB ADB device to initialize legacy 'adb tcpip 5555' mode.";
        }
    }
}
