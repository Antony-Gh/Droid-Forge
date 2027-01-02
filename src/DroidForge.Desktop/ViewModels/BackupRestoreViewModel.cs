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

public sealed partial class BackupPresetItemViewModel : ObservableObject
{
    public BackupPresetItemViewModel(BackupSourceTarget target, bool isSelected)
    {
        Target = target;
        _isSelected = isSelected;
    }

    public BackupSourceTarget Target { get; }
    public string Label => Target.Label;
    public string RemotePath => Target.RemotePath;
    public string Description => Target.Description;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class BackupArchiveItemViewModel : ObservableObject
{
    public BackupArchiveItemViewModel(BackupRecord record)
    {
        Record = record;
    }

    public BackupRecord Record { get; }
    public string Id => Record.Id;
    public string Title => string.IsNullOrWhiteSpace(Record.DeviceModel) ? Record.DeviceSerial : Record.DeviceModel;
    public string Subtitle => $"{Record.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm} • {Record.FileCount} files • {FormatBytes(Record.TotalBytes)}";
    public string ShortHash => Record.ManifestSha256.Length >= 12 ? Record.ManifestSha256[..12] : Record.ManifestSha256;
    public string BackupPath => Record.BackupPath;

    [ObservableProperty]
    private string _verificationBadge = "Unchecked";

    [ObservableProperty]
    private bool _isVerifiedOk;

    [ObservableProperty]
    private bool _isVerifiedFailed;

    public static string FormatBytes(long bytes) =>
        Converters.DisplayFormatters.FormatBytes(bytes);
}

public sealed partial class RestorePreviewItemViewModel : ObservableObject
{
    public RestorePreviewItemViewModel(BackupRestorePreviewItem item)
    {
        Item = item;
        _isSelected = !item.AlreadyExistsOnDevice;
    }

    public BackupRestorePreviewItem Item { get; }
    public string RelativePath => Item.RelativePath;
    public string RemoteDestinationPath => Item.RemoteDestinationPath;
    public string SizeText => BackupArchiveItemViewModel.FormatBytes(Item.SizeBytes);
    public string StatusBadge => Item.AlreadyExistsOnDevice ? "Exists" : "New";
    public bool AlreadyExistsOnDevice => Item.AlreadyExistsOnDevice;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class BackupRestoreViewModel : FeedbackViewModelBase, IDisposable
{
    private readonly IBackupService _backupService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IHostFilePicker _filePicker;
    private readonly IHostFileOpener _fileOpener;
    private readonly IUiDispatcher _dispatcher;
    private readonly IPimSyncService? _pimSyncService;
    private readonly IRootAccessService? _rootAccessService;
    private CancellationTokenSource? _activeCts;
    private IBusyOperationScope? _busyOverlayScope;
    private bool _disposed;
    private string? _activeSerial;

    public BackupRestoreViewModel(
        IBackupService backupService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IHostFilePicker filePicker,
        IHostFileOpener fileOpener,
        IUiDispatcher dispatcher,
        IPimSyncService? pimSyncService = null,
        IRootAccessService? rootAccessService = null)
    {
        _backupService = backupService ?? throw new ArgumentNullException(nameof(backupService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
        _fileOpener = fileOpener ?? throw new ArgumentNullException(nameof(fileOpener));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _pimSyncService = pimSyncService;
        _rootAccessService = rootAccessService;

        foreach (var preset in _backupService.DefaultPresets)
        {
            var isDefault = preset.Id is "dcim" or "pictures" or "documents" or "downloads";
            Presets.Add(new BackupPresetItemViewModel(preset, isDefault));
        }

        _destinationDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "DroidForge Backups");

        _deviceRegistry.StateChanged += OnRegistryChanged;
        _workspace.ModeChanged += OnWorkspaceModeChanged;
        _workspace.SectionChanged += OnSectionChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged += OnRootCapabilitiesChanged;
        }

        SynchronizeDeviceState();
        _ = LoadBackupsAsync();
    }

    public ObservableCollection<BackupPresetItemViewModel> Presets { get; } = [];
    public ObservableCollection<BackupArchiveItemViewModel> Backups { get; } = [];
    public ObservableCollection<RestorePreviewItemViewModel> RestoreItems { get; } = [];
    public ObservableCollection<string> VerificationIssues { get; } = [];

    [ObservableProperty]
    private bool _isDeviceAvailable;

    [ObservableProperty]
    private string _deviceBannerText = "Connect an authorized Android device in ADB System mode to back up or restore shared storage.";

    [ObservableProperty]
    private string _destinationDirectory;

    [ObservableProperty]
    private string _customRemotePath = string.Empty;

    [ObservableProperty]
    private bool _encryptArchive;

    [ObservableProperty]
    private string _backupPassphrase = string.Empty;

    [ObservableProperty]
    private bool _useIncrementalBaseline;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyPhase = string.Empty;

    [ObservableProperty]
    private string _busyDetail = string.Empty;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private BackupArchiveItemViewModel? _selectedBackup;

    [ObservableProperty]
    private BackupVerificationResult? _lastVerification;

    [ObservableProperty]
    private string _verificationHeadline = "Select an archive and click Verify Integrity to validate every file's SHA-256 checksum.";

    [ObservableProperty]
    private bool _hasRestorePreview;

    [ObservableProperty]
    private string _restoreSummaryText = string.Empty;

    [ObservableProperty]
    private bool _overwriteExistingOnRestore;

    [ObservableProperty]
    private string _rootBackupPackageId = string.Empty;

    [ObservableProperty]
    private bool _rootRestoreIncludeApk = true;

    [ObservableProperty]
    private bool _isRootVerified;

    [ObservableProperty]
    private string _rootAppStatusText = "Requires Verified Root + Advanced Mode to back up or restore private /data/user/0 app data.";

    public bool HasSelectedBackup => SelectedBackup is not null;
    public bool HasBackups => Backups.Count > 0;
    public bool CanCreateBackup => IsDeviceAvailable && !IsBusy;
    public bool CanRunRootAppBackup => IsDeviceAvailable && !IsBusy && IsRootVerified && _workspace.IsAdvancedMode && !string.IsNullOrWhiteSpace(RootBackupPackageId);
    public bool CanRunRootAppRestore => IsDeviceAvailable && !IsBusy && IsRootVerified && _workspace.IsAdvancedMode;

    partial void OnRootBackupPackageIdChanged(string value) => NotifyCommandStates();
    partial void OnIsRootVerifiedChanged(bool value) => NotifyCommandStates();

    [RelayCommand(CanExecute = nameof(CanCreateBackup))]
    public async Task ExportUsbPimAsync()
    {
        if (_pimSyncService is null || string.IsNullOrWhiteSpace(_activeSerial))
        {
            SetFeedback("USB PIM export service is unavailable.", isError: true);
            return;
        }

        var suggested = $"droidforge-pim-{DateTime.Now:yyyyMMdd_HHmmss}.json";
        var destPath = await _filePicker.PickSaveFileAsync(
            "Export USB Personal Data (Contacts / SMS / Call Logs)",
            suggested,
            "json",
            "JSON Export (*.json)").ConfigureAwait(true);

        if (string.IsNullOrWhiteSpace(destPath))
        {
            return;
        }

        var cts = ReplaceCts();
        BeginBusy("Exporting USB PIM", "Querying Contacts, SMS, and Call Logs via ADB content provider...", 40);
        NotifyCommandStates();

        try
        {
            var res = await _pimSyncService.ExportUsbPimBundleWithCsvAsync(
                _activeSerial,
                destPath,
                includeContacts: true,
                includeSms: true,
                includeCallLogs: true,
                maskSerialInOutput: _workspace.MaskSerialNumbers,
                cancellationToken: cts.Token).ConfigureAwait(true);

            if (res.IsSuccess)
            {
                var csvSuffix = res.Value.CsvPaths is { Count: > 0 } csvs
                    ? $" (+ {csvs.Count} CSV spreadsheet(s))"
                    : string.Empty;
                SetFeedback(
                    $"Exported {res.Value.ContactCount} contact(s), {res.Value.SmsCount} SMS, {res.Value.CallLogCount} call log(s) to '{res.Value.JsonPath}'{csvSuffix} (SHA-256: {res.Value.Sha256Hex[..12]}...).",
                    isError: false);
            }
            else if (res.Error.Code == ErrorCode.Cancelled)
            {
                SetFeedback("USB PIM export cancelled.", isError: false);
            }
            else if (res.Error.Code != ErrorCode.ConfirmationDeclined)
            {
                SetFeedback(res.Error.Message, isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            SetFeedback("USB PIM export cancelled.", isError: false);
        }
        finally
        {
            ProgressPercent = 100;
            EndBusy();
            NotifyCommandStates();
        }
    }
    public bool CanPreviewRestore => IsDeviceAvailable && HasSelectedBackup && !IsBusy;
    public bool CanExecuteRestore => IsDeviceAvailable && HasSelectedBackup && HasRestorePreview && !IsBusy;
    public bool CanVerifyOrManage => HasSelectedBackup && !IsBusy;

    partial void OnSelectedBackupChanged(BackupArchiveItemViewModel? value)
    {
        RestoreItems.Clear();
        HasRestorePreview = false;
        RestoreSummaryText = string.Empty;
        VerificationIssues.Clear();
        LastVerification = null;
        VerificationHeadline = value is null
            ? "Select an archive to verify integrity or preview restoration."
            : $"Archive ready: {value.Title} ({value.Record.FileCount} files, SHA-256 {value.ShortHash}...)";
        NotifyCommandStates();
    }

    partial void OnIsBusyChanged(bool value) => NotifyCommandStates();
    partial void OnIsDeviceAvailableChanged(bool value) => NotifyCommandStates();
    partial void OnHasRestorePreviewChanged(bool value) => NotifyCommandStates();

    [RelayCommand]
    public async Task BrowseDestinationFolderAsync()
    {
        var picked = await _filePicker.PickDestinationFolderAsync("Choose Backup Destination Folder").ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            DestinationDirectory = picked;
        }
    }

    [RelayCommand]
    public async Task RefreshBackupsAsync() => await LoadBackupsAsync().ConfigureAwait(true);

    [RelayCommand(CanExecute = nameof(CanCreateBackup))]
    public async Task StartBackupAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        var selectedPaths = Presets.Where(p => p.IsSelected).Select(p => p.RemotePath).ToList();
        if (!string.IsNullOrWhiteSpace(CustomRemotePath))
        {
            selectedPaths.Add(CustomRemotePath.Trim());
        }

        if (selectedPaths.Count == 0)
        {
            SetFeedback("Select at least one preset folder or enter a custom /sdcard path.", isError: true);
            return;
        }

        var pass = EncryptArchive && !string.IsNullOrEmpty(BackupPassphrase)
            ? BackupPassphrase
            : null;
        if (EncryptArchive && string.IsNullOrEmpty(pass))
        {
            SetFeedback("Enter a passphrase before creating an AES-256-GCM encrypted backup.", isError: true);
            return;
        }

        BeginBusy(
            "Preparing backup...",
            UseIncrementalBaseline && SelectedBackup is not null
                ? $"Comparing against baseline '{SelectedBackup.Title}'..."
                : (EncryptArchive ? "Encrypting (AES-256-GCM) & scanning folders" : "Scanning selected folders"));
        var cts = ReplaceCts();
        var progress = new Progress<BackupProgressInfo>(ReportProgress);

        try
        {
            var res = UseIncrementalBaseline && SelectedBackup is not null
                ? await _backupService.CreateIncrementalBackupAsync(
                    _activeSerial,
                    DestinationDirectory,
                    selectedPaths,
                    SelectedBackup.Id,
                    pass,
                    progress,
                    cts.Token).ConfigureAwait(false)
                : await _backupService.CreateBackupAsync(
                    _activeSerial,
                    DestinationDirectory,
                    selectedPaths,
                    pass,
                    progress,
                    cts.Token).ConfigureAwait(false);

            await DispatchAsync(async () =>
            {
                if (res.IsSuccess)
                {
                    var incLabel = UseIncrementalBaseline && SelectedBackup is not null ? " incremental diff" : string.Empty;
                    SetFeedback($"Backup{incLabel} completed{(pass is not null ? " (AES-256-GCM encrypted)" : string.Empty)}: {res.Value.FileCount} file(s) ({BackupArchiveItemViewModel.FormatBytes(res.Value.TotalBytes)}) verified with SHA-256.", isError: false);
                    _workspace.Notify($"Backup created ({res.Value.FileCount} files).", NotificationTone.Success);
                    await LoadBackupsAsync(selectId: res.Value.Id).ConfigureAwait(true);
                }
                else
                {
                    SetFeedback(res.Error.Message, isError: true);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyOrManage))]
    public async Task VerifySelectedBackupAsync()
    {
        if (SelectedBackup is null)
        {
            return;
        }

        var target = SelectedBackup;
        BeginBusy("Verifying SHA-256 checksums...", target.BackupPath);
        var cts = ReplaceCts();
        var progress = new Progress<BackupProgressInfo>(ReportProgress);

        try
        {
            var pass = string.IsNullOrEmpty(BackupPassphrase) ? null : BackupPassphrase;
            var res = await _backupService.VerifyBackupAsync(target.Id, pass, progress, cts.Token).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (!res.IsSuccess)
                {
                    SetFeedback(res.Error.Message, isError: true);
                    return;
                }

                var v = res.Value;
                LastVerification = v;
                VerificationIssues.Clear();
                foreach (var issue in v.Issues)
                {
                    VerificationIssues.Add(issue);
                }

                target.IsVerifiedOk = v.IsValid;
                target.IsVerifiedFailed = !v.IsValid;
                target.VerificationBadge = !v.IsValid
                    ? (v.IsIncomplete ? "Incomplete" : "Issues Found")
                    : (v.CiphertextVerifiedOnly ? "Ciphertext Only" : "Verified");
                VerificationHeadline = !v.IsValid
                    ? $"Verification Failed — {v.MissingFiles} missing, {v.CorruptedFiles} corrupted, {v.UnexpectedFiles} extra."
                    : v.CiphertextVerifiedOnly
                        ? $"Ciphertext Verified Only — {v.CheckedFileCount} file(s) matched ciphertext SHA-256; enter passphrase and re-verify for plaintext/GCM validation."
                        : $"Integrity Verified — {v.CheckedFileCount} file(s) matched manifest SHA-256 with zero errors.";

                SetFeedback(VerificationHeadline, isError: !v.IsValid);
            }).ConfigureAwait(false);
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand(CanExecute = nameof(CanPreviewRestore))]
    public async Task PreviewRestoreAsync()
    {
        if (SelectedBackup is null || string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        var target = SelectedBackup;
        BeginBusy("Building restore preview...", "Checking target files on device");
        var cts = ReplaceCts();

        try
        {
            var res = await _backupService.PreviewRestoreAsync(_activeSerial, target.Id, cts.Token).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (!res.IsSuccess)
                {
                    SetFeedback(res.Error.Message, isError: true);
                    return;
                }

                RestoreItems.Clear();
                foreach (var item in res.Value.Items)
                {
                    RestoreItems.Add(new RestorePreviewItemViewModel(item));
                }

                HasRestorePreview = RestoreItems.Count > 0;
                RestoreSummaryText = $"{res.Value.Items.Count} file(s) in archive: {res.Value.NewCount} new, {res.Value.ExistingCount} already on device ({BackupArchiveItemViewModel.FormatBytes(res.Value.TotalBytes)}).";
                SetFeedback("Restore preview ready. Choose files below and click Restore Selected.", isError: false);
            }).ConfigureAwait(false);
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand]
    public void SelectAllRestoreItems()
    {
        foreach (var item in RestoreItems) item.IsSelected = true;
    }

    [RelayCommand]
    public void SelectNewRestoreItemsOnly()
    {
        foreach (var item in RestoreItems) item.IsSelected = !item.AlreadyExistsOnDevice;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRestore))]
    public async Task ExecuteRestoreAsync()
    {
        if (SelectedBackup is null || string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        var chosen = RestoreItems.Where(i => i.IsSelected).Select(i => i.RelativePath).ToList();
        if (chosen.Count == 0)
        {
            SetFeedback("Select at least one file in the restore preview list.", isError: true);
            return;
        }

        var mode = OverwriteExistingOnRestore ? BackupRestoreConflictMode.OverwriteExisting : BackupRestoreConflictMode.SkipExisting;
        BeginBusy("Restoring selected files...", $"{chosen.Count} file(s)");
        var cts = ReplaceCts();
        var progress = new Progress<BackupProgressInfo>(ReportProgress);

        try
        {
            var pass = string.IsNullOrEmpty(BackupPassphrase) ? null : BackupPassphrase;
            var res = await _backupService.RestoreBackupAsync(_activeSerial, SelectedBackup.Id, chosen, mode, pass, progress, cts.Token).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var s = res.Value;
                    VerificationIssues.Clear();
                    foreach (var warning in s.Warnings)
                    {
                        VerificationIssues.Add(warning);
                    }

                    var verifyDetail = s.SizeOnlyVerifiedFiles > 0
                        ? $" [{s.HashVerifiedFiles} SHA-256 readback verified, {s.SizeOnlyVerifiedFiles} size-only verified >32 MiB]"
                        : $" [{s.HashVerifiedFiles} SHA-256 readback verified]";
                    var warningSuffix = s.Warnings.Count > 0
                        ? $" ({s.Warnings.Count} warning(s) listed below)"
                        : string.Empty;
                    var msg = $"Restore complete: {s.RestoredFiles} restored ({BackupArchiveItemViewModel.FormatBytes(s.RestoredBytes)}){verifyDetail}, {s.SkippedFiles} skipped, {s.FailedFiles} failed{warningSuffix}.";
                    var hasIssues = s.FailedFiles > 0 || s.Warnings.Count > 0;
                    SetFeedback(msg, isError: s.FailedFiles > 0);
                    _workspace.Notify(msg, hasIssues ? NotificationTone.Warning : NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, isError: true);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand]
    public async Task ImportBackupFolderAsync()
    {
        if (IsBusy) return;
        var folder = await _filePicker.PickDestinationFolderAsync("Select Existing DroidForge Backup Folder").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder)) return;

        var res = await _backupService.ImportExistingBackupAsync(folder).ConfigureAwait(false);
        await DispatchAsync(async () =>
        {
            if (res.IsSuccess)
            {
                SetFeedback($"Imported archive '{Path.GetFileName(res.Value.BackupPath)}' ({res.Value.FileCount} files).", isError: false);
                await LoadBackupsAsync(selectId: res.Value.Id).ConfigureAwait(true);
            }
            else
            {
                SetFeedback(res.Error.Message, isError: true);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanVerifyOrManage))]
    public async Task OpenSelectedBackupFolderAsync()
    {
        if (SelectedBackup is not null && Directory.Exists(SelectedBackup.BackupPath))
        {
            await _fileOpener.OpenFolderAsync(SelectedBackup.BackupPath).ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyOrManage))]
    public async Task DeleteSelectedBackupAsync(string? mode)
    {
        if (SelectedBackup is null) return;
        var deleteDisk = string.Equals(mode, "disk", StringComparison.OrdinalIgnoreCase);
        var id = SelectedBackup.Id;

        var res = await _backupService.DeleteBackupAsync(id, deleteFilesOnDisk: deleteDisk).ConfigureAwait(false);
        await DispatchAsync(async () =>
        {
            if (res.IsSuccess)
            {
                SetFeedback(deleteDisk ? "Backup archive deleted from disk and history." : "Backup entry removed from history (files kept on disk).", isError: false);
                await LoadBackupsAsync().ConfigureAwait(true);
            }
            else
            {
                SetFeedback(res.Error.Message, isError: true);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    public void CancelActiveOperation()
    {
        try { _activeCts?.Cancel(); } catch { }
    }

    private async Task LoadBackupsAsync(string? selectId = null)
    {
        var res = await _backupService.ListBackupsAsync().ConfigureAwait(false);
        if (!res.IsSuccess)
        {
            await DispatchAsync(() => SetFeedback(res.Error.Message, isError: true)).ConfigureAwait(false);
            return;
        }

        await DispatchAsync(() =>
        {
            var prevId = selectId ?? SelectedBackup?.Id;
            Backups.Clear();
            foreach (var r in res.Value)
            {
                Backups.Add(new BackupArchiveItemViewModel(r));
            }

            OnPropertyChanged(nameof(HasBackups));
            SelectedBackup = prevId is not null
                ? Backups.FirstOrDefault(b => b.Id == prevId) ?? Backups.FirstOrDefault()
                : Backups.FirstOrDefault();
            NotifyCommandStates();
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanRunRootAppBackup))]
    public async Task BackupAppWithPrivateDataAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        var pkg = RootBackupPackageId.Trim();
        var cts = ReplaceCts();
        BeginBusy(Localization.Strings.BusyRootAppBackupTitle, string.Format(Localization.Strings.BusyRootAppBackupDetailFormat, pkg), null);
        try
        {
            var res = await _rootAccessService.BackupAppAndPrivateDataAsync(
                _activeSerial,
                pkg,
                DestinationDirectory,
                _workspace.IsAdvancedMode,
                cts.Token).ConfigureAwait(false);

            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var b = res.Value;
                    RootAppStatusText = $"Root backup saved: {b.PackageName} ({BackupArchiveItemViewModel.FormatBytes(b.TotalBytes)}, UID {b.SourceUid}) -> {b.OutputDirectory}";
                    SetFeedback(RootAppStatusText, isError: false);
                    _workspace.Notify($"Backed up {b.PackageName} + /data/user/0 cleanly.", NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, isError: true);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunRootAppRestore))]
    public async Task RestoreAppWithPrivateDataAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        var folder = await _filePicker.PickDestinationFolderAsync("Select Root App Backup Folder (root-app-manifest.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        var cts = ReplaceCts();
        BeginBusy(Localization.Strings.BusyRootAppRestoreTitle, string.Format(Localization.Strings.BusyRootAppRestoreDetailFormat, Path.GetFileName(folder)), null);
        try
        {
            var res = await _rootAccessService.RestoreAppAndPrivateDataAsync(
                _activeSerial,
                folder,
                RootRestoreIncludeApk,
                _workspace.IsAdvancedMode,
                cts.Token).ConfigureAwait(false);

            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var r = res.Value;
                    RootAppStatusText = $"Restored {r.PackageName} ({r.OwnershipSummary}; {r.SelinuxRestoreStatus}).";
                    SetFeedback(RootAppStatusText, isError: false);
                    _workspace.Notify($"Restored {r.PackageName} private data + SELinux labels.", NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, isError: true);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            EndBusy();
        }
    }

    private void OnWorkspaceModeChanged(object? sender, EventArgs e) => _dispatcher.Post(SynchronizeDeviceState);

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(caps.DeviceSerial, _activeSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(SynchronizeDeviceState);
        }
    }

    private void OnRegistryChanged(object? sender, EventArgs e) => _dispatcher.Post(SynchronizeDeviceState);

    private void OnSectionChanged(object? sender, NavigationSectionId section)
    {
        if (section == NavigationSectionId.BackupRestore)
        {
            _dispatcher.Post(() =>
            {
                SynchronizeDeviceState();
                _ = LoadBackupsAsync();
            });
        }
    }

    private void SynchronizeDeviceState()
    {
        var device = _deviceRegistry.SelectedDevice;
        var available = device is not null
                        && device.Engine == DeviceEngine.Adb
                        && device.Status == DeviceStatus.Online
                        && device.Mode == DeviceMode.System;

        var nextSerial = available ? device!.Serial : null;
        var targetChanged = !string.Equals(_activeSerial, nextSerial, StringComparison.Ordinal);

        _activeSerial = nextSerial;
        IsDeviceAvailable = available;

        var cachedCaps = (available && nextSerial is not null) ? _rootAccessService?.GetCachedCapabilities(nextSerial) : null;
        IsRootVerified = cachedCaps?.IsRootGranted == true;
        RootAppStatusText = !available
            ? "Connect an authorized device in ADB System mode."
            : !IsRootVerified
                ? "Verify root access in Device Manager to unlock APK + /data/user/0 private backups."
                : !_workspace.IsAdvancedMode
                    ? "Root verified — switch to Advanced Mode to back up or restore private /data/user/0 app data."
                    : $"Root Ready ({cachedCaps!.ProviderBadge}) — private /data/user/0 backup/restore with UID & SELinux restore active.";

        if (targetChanged)
        {
            RestoreItems.Clear();
            HasRestorePreview = false;
            RestoreSummaryText = string.Empty;
        }

        DeviceBannerText = available
            ? $"Active Device: {device!.DisplayName} (Android {device.Info?.AndroidVersion ?? "Unknown"}) • Selective Shared Storage Backup"
            : "Connect an authorized Android device in normal ADB System mode to create or restore backups. Offline archive verification works anytime.";
        NotifyCommandStates();
    }

    private void ReportProgress(BackupProgressInfo info) =>
        _dispatcher.Post(() =>
        {
            BusyPhase = info.Phase;
            BusyDetail = info.TotalFiles > 0
                ? $"{info.ProcessedFiles}/{info.TotalFiles} • {info.CurrentItem}"
                : info.CurrentItem;
            ProgressPercent = info.Percent;
            _busyOverlayScope?.ReportProgress(BusyDetail, info.Percent);
        });

    private void BeginBusy(string phase, string detail, double? progressPercent = 0)
    {
        IsBusy = true;
        BusyPhase = phase;
        BusyDetail = detail;
        ProgressPercent = progressPercent ?? 0;
        Interlocked.Exchange(ref _busyOverlayScope, _workspace.BeginBusyOperation(phase, detail, progressPercent, CancelActiveOperation))?.Dispose();
    }

    private void EndBusy() => _dispatcher.Post(() =>
    {
        IsBusy = false;
        Interlocked.Exchange(ref _busyOverlayScope, null)?.Dispose();
    });

    private void SetFeedback(string message, bool isError) =>
        base.SetFeedback(message, isError ? NotificationTone.Error : NotificationTone.Success);

    private CancellationTokenSource ReplaceCts()
    {
        try { _activeCts?.Cancel(); } catch { }
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        return _activeCts;
    }

    private void NotifyCommandStates()
    {
        OnPropertyChanged(nameof(HasSelectedBackup));
        OnPropertyChanged(nameof(HasBackups));
        OnPropertyChanged(nameof(CanCreateBackup));
        OnPropertyChanged(nameof(CanPreviewRestore));
        OnPropertyChanged(nameof(CanExecuteRestore));
        OnPropertyChanged(nameof(CanVerifyOrManage));
        OnPropertyChanged(nameof(CanRunRootAppBackup));
        OnPropertyChanged(nameof(CanRunRootAppRestore));
        StartBackupCommand.NotifyCanExecuteChanged();
        ExportUsbPimCommand.NotifyCanExecuteChanged();
        BackupAppWithPrivateDataCommand.NotifyCanExecuteChanged();
        RestoreAppWithPrivateDataCommand.NotifyCanExecuteChanged();
        VerifySelectedBackupCommand.NotifyCanExecuteChanged();
        PreviewRestoreCommand.NotifyCanExecuteChanged();
        ExecuteRestoreCommand.NotifyCanExecuteChanged();
        OpenSelectedBackupFolderCommand.NotifyCanExecuteChanged();
        DeleteSelectedBackupCommand.NotifyCanExecuteChanged();
    }

    private Task DispatchAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    private Task DispatchAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(async () =>
        {
            try { await action().ConfigureAwait(true); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deviceRegistry.StateChanged -= OnRegistryChanged;
        _workspace.ModeChanged -= OnWorkspaceModeChanged;
        _workspace.SectionChanged -= OnSectionChanged;
        if (_rootAccessService is not null)
        {
            _rootAccessService.CapabilitiesChanged -= OnRootCapabilitiesChanged;
        }
        try { _activeCts?.Cancel(); } catch { }
        _activeCts?.Dispose();
    }
}
