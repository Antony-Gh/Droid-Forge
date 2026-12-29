using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class AppManagerViewModel
{
    public ObservableCollection<AdbSyncEntry> RootSharedPrefFiles { get; } = [];

    public ObservableCollection<AdbSyncEntry> RootDatabaseFiles { get; } = [];

    public ObservableCollection<RootSharedPrefEntry> RootSharedPrefEntries { get; } = [];

    public ObservableCollection<RootSqliteTableInfo> RootSqliteSchemaObjects { get; } = [];

    [ObservableProperty]
    private bool _isRootSuPresent;

    [ObservableProperty]
    private bool _isRootVerified;

    [ObservableProperty]
    private string _rootPrivateStatusBanner = "Verify root access and enable Advanced Mode to inspect /data/user/0 or back up private app data.";

    [ObservableProperty]
    private AdbSyncEntry? _selectedRootSharedPrefFile;

    [ObservableProperty]
    private AdbSyncEntry? _selectedRootDatabaseFile;

    [ObservableProperty]
    private string _rootSqliteSummary = "Select a SQLite database from /data/user/0/<pkg>/databases to preview header & schema.";

    [ObservableProperty]
    private string? _rootSharedPrefNote;

    public bool ShowRootAppInspectorCard => _rootAccessService is not null && IsDeviceAvailable;
    public bool CanVerifyRootForAppManager => _rootAccessService is not null && IsDeviceAvailable && !IsOperationRunning && !IsRootVerified;
    public bool CanUseRootPrivateAppActions => _rootAccessService is not null && IsDeviceAvailable && IsAdvancedMode && IsRootVerified && SelectedPackage is not null && !IsOperationRunning;
    public bool CanRestoreRootPrivateBackup => _rootAccessService is not null && IsDeviceAvailable && IsAdvancedMode && IsRootVerified && !IsOperationRunning;
    public bool HasRootSharedPrefFiles => RootSharedPrefFiles.Count > 0;
    public bool HasRootDatabaseFiles => RootDatabaseFiles.Count > 0;
    public bool HasRootSharedPrefEntries => RootSharedPrefEntries.Count > 0;
    public bool HasRootSqliteSchemaObjects => RootSqliteSchemaObjects.Count > 0;

    private void OnRootCapabilitiesChanged(object? sender, RootCapabilities caps)
    {
        if (string.Equals(caps.DeviceSerial, _activeSerial, StringComparison.Ordinal))
        {
            _dispatcher.Post(SynchronizeRootCapabilitiesState);
        }
    }

    private void SynchronizeRootCapabilitiesState()
    {
        var caps = !string.IsNullOrWhiteSpace(_activeSerial)
            ? _rootAccessService?.GetCachedCapabilities(_activeSerial)
            : null;
        IsRootSuPresent = caps?.IsSuBinaryPresent == true;
        IsRootVerified = caps?.IsRootGranted == true;
        RootPrivateStatusBanner = caps is null
            ? "Root capabilities unchecked. Click 'Verify Root' (or probe in Device Manager) and enable Advanced Mode for /data/user/0 inspection."
            : IsRootVerified
                ? IsAdvancedMode
                    ? $"Root ready ({caps.StatusSummary}). Select 'Inspect /data/user/0' or 'Backup APK + /data'."
                    : $"Root verified ({caps.ProviderBadge}), but Advanced Mode is required to inspect or back up /data/user/0."
                : $"{caps.StatusSummary}. Verify root access and enable Advanced Mode to inspect /data/user/0.";

        OnPropertyChanged(nameof(ShowRootAppInspectorCard));
        OnPropertyChanged(nameof(CanVerifyRootForAppManager));
        OnPropertyChanged(nameof(CanUseRootPrivateAppActions));
        OnPropertyChanged(nameof(CanRestoreRootPrivateBackup));
        VerifyRootForAppManagerCommand.NotifyCanExecuteChanged();
        LoadSelectedAppPrivateFilesCommand.NotifyCanExecuteChanged();
        BackupSelectedAppWithRootDataCommand.NotifyCanExecuteChanged();
        RestoreAppWithRootDataCommand.NotifyCanExecuteChanged();
    }

    private void ClearRootPrivatePreviewCollections()
    {
        RootSharedPrefFiles.Clear();
        RootDatabaseFiles.Clear();
        RootSharedPrefEntries.Clear();
        RootSqliteSchemaObjects.Clear();
        SelectedRootSharedPrefFile = null;
        SelectedRootDatabaseFile = null;
        RootSharedPrefNote = null;
        RootSqliteSummary = "Select a SQLite database from /data/user/0/<pkg>/databases to preview header & schema.";
        OnPropertyChanged(nameof(HasRootSharedPrefFiles));
        OnPropertyChanged(nameof(HasRootDatabaseFiles));
        OnPropertyChanged(nameof(HasRootSharedPrefEntries));
        OnPropertyChanged(nameof(HasRootSqliteSchemaObjects));
    }

    partial void OnSelectedRootSharedPrefFileChanged(AdbSyncEntry? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(_activeSerial) && IsRootVerified && IsAdvancedMode && !IsOperationRunning)
        {
            _ = LoadSharedPrefPreviewAsync(value);
        }
    }

    partial void OnSelectedRootDatabaseFileChanged(AdbSyncEntry? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(_activeSerial) && IsRootVerified && IsAdvancedMode && !IsOperationRunning)
        {
            _ = LoadSqlitePreviewAsync(value);
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyRootForAppManager))]
    public async Task VerifyRootForAppManagerAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || IsOperationRunning)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyVerifyingRootTitle,
                string.Format(Localization.Strings.BusyVerifyingRootDetailFormat, DeviceTitle));
            var res = await _rootAccessService.VerifyRootAccessAsync(_activeSerial).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                SynchronizeRootCapabilitiesState();
                if (res.IsSuccess)
                {
                    SetFeedback($"Root verified: {res.Value.StatusSummary}", success: true, warning: false, error: false);
                }
                else
                {
                    SetFeedback(res.Error.Message, success: false, warning: true, error: false);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseRootPrivateAppActions))]
    public async Task LoadSelectedAppPrivateFilesAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || SelectedPackage is null || IsOperationRunning)
        {
            return;
        }

        var serial = _activeSerial;
        var packageName = SelectedPackage.PackageName;
        IsOperationRunning = true;
        try
        {
            ClearRootPrivatePreviewCollections();
            var listRes = await _rootAccessService.InspectAppPrivateFilesAsync(serial, packageName, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (!listRes.IsSuccess)
                {
                    RootPrivateStatusBanner = listRes.Error.Message;
                    SetFeedback(listRes.Error.Message, success: false, warning: false, error: true);
                    return;
                }

                foreach (var p in listRes.Value.SharedPrefFiles) RootSharedPrefFiles.Add(p);
                foreach (var d in listRes.Value.DatabaseFiles) RootDatabaseFiles.Add(d);
                OnPropertyChanged(nameof(HasRootSharedPrefFiles));
                OnPropertyChanged(nameof(HasRootDatabaseFiles));

                RootPrivateStatusBanner = $"Read-only listing for {listRes.Value.RootPath}: {RootSharedPrefFiles.Count} SharedPreferences file(s), {RootDatabaseFiles.Count} database(s).";
                SetFeedback(RootPrivateStatusBanner, success: true, warning: false, error: false);
            }).ConfigureAwait(false);

            if (listRes.IsSuccess)
            {
                if (listRes.Value.SharedPrefFiles.Count > 0)
                {
                    await DispatchAsync(() => SelectedRootSharedPrefFile = RootSharedPrefFiles[0]).ConfigureAwait(false);
                    await LoadSharedPrefPreviewCoreAsync(serial, listRes.Value.SharedPrefFiles[0]).ConfigureAwait(false);
                }

                if (listRes.Value.DatabaseFiles.Count > 0)
                {
                    await DispatchAsync(() => SelectedRootDatabaseFile = RootDatabaseFiles[0]).ConfigureAwait(false);
                    await LoadSqlitePreviewCoreAsync(serial, listRes.Value.DatabaseFiles[0]).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    private async Task LoadSharedPrefPreviewAsync(AdbSyncEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        await LoadSharedPrefPreviewCoreAsync(_activeSerial, entry).ConfigureAwait(false);
    }

    private async Task LoadSharedPrefPreviewCoreAsync(string serial, AdbSyncEntry entry)
    {
        if (_rootAccessService is null || !RemotePath.TryCreate(entry.FullPath, out var parsed) || parsed is not { } remotePath)
        {
            return;
        }

        var res = await _rootAccessService.ReadAppSharedPrefsFileAsync(serial, remotePath, IsAdvancedMode).ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            RootSharedPrefEntries.Clear();
            if (!res.IsSuccess)
            {
                RootSharedPrefNote = res.Error.Message;
                OnPropertyChanged(nameof(HasRootSharedPrefEntries));
                return;
            }

            foreach (var item in res.Value.Entries)
            {
                RootSharedPrefEntries.Add(item);
            }

            RootSharedPrefNote = res.Value.Note;
            OnPropertyChanged(nameof(HasRootSharedPrefEntries));
        }).ConfigureAwait(false);
    }

    private async Task LoadSqlitePreviewAsync(AdbSyncEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_activeSerial))
        {
            return;
        }

        await LoadSqlitePreviewCoreAsync(_activeSerial, entry).ConfigureAwait(false);
    }

    private async Task LoadSqlitePreviewCoreAsync(string serial, AdbSyncEntry entry)
    {
        if (_rootAccessService is null || !RemotePath.TryCreate(entry.FullPath, out var parsed) || parsed is not { } remotePath)
        {
            return;
        }

        var res = await _rootAccessService.ReadAppSqlitePreviewAsync(serial, remotePath, IsAdvancedMode).ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            RootSqliteSchemaObjects.Clear();
            if (!res.IsSuccess)
            {
                RootSqliteSummary = res.Error.Message;
                OnPropertyChanged(nameof(HasRootSqliteSchemaObjects));
                return;
            }

            var db = res.Value;
            foreach (var obj in db.SchemaObjects)
            {
                RootSqliteSchemaObjects.Add(obj);
            }

            var walLabel = db.IsWalMode ? "WAL" : "Rollback";
            RootSqliteSummary = $"{db.FileName} • PageSize {db.PageSize} B • {db.Encoding} • {walLabel} • user_version={db.UserVersion} • {db.SchemaObjects.Count} object(s){(!string.IsNullOrWhiteSpace(db.Note) ? $" — {db.Note}" : string.Empty)}";
            OnPropertyChanged(nameof(HasRootSqliteSchemaObjects));
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanUseRootPrivateAppActions))]
    public async Task BackupSelectedAppWithRootDataAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || SelectedPackage is null || IsOperationRunning)
        {
            return;
        }

        var destination = await _hostFilePicker.PickDestinationFolderAsync($"Select destination folder for '{SelectedPackage.PackageName}' root backup").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyRootAppBackupTitle,
                string.Format(Localization.Strings.BusyRootAppBackupDetailFormat, SelectedPackage.PackageName));
            var res = await _rootAccessService.BackupAppAndPrivateDataAsync(_activeSerial, SelectedPackage.PackageName, destination, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var msg = $"Backed up {res.Value.PackageName} (UID {res.Value.SourceUid}, {DisplayFormatters.FormatBytes(res.Value.TotalBytes)}) to {res.Value.OutputDirectory}.";
                    RootPrivateStatusBanner = msg;
                    SetFeedback(msg, success: true, warning: false, error: false);
                }
                else
                {
                    SetFeedback(res.Error.Message, success: false, warning: false, error: true);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRestoreRootPrivateBackup))]
    public async Task RestoreAppWithRootDataAsync()
    {
        if (_rootAccessService is null || string.IsNullOrWhiteSpace(_activeSerial) || IsOperationRunning)
        {
            return;
        }

        var folder = await _hostFilePicker.PickDestinationFolderAsync("Select Root App Backup Directory (root-app-manifest.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Localization.Strings.BusyRootAppRestoreTitle,
                string.Format(Localization.Strings.BusyRootAppRestoreDetailFormat, Path.GetFileName(folder)));
            var res = await _rootAccessService.RestoreAppAndPrivateDataAsync(_activeSerial, folder, restoreApk: true, IsAdvancedMode).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    var msg = $"Restored {res.Value.PackageName}: {res.Value.OwnershipSummary}; {res.Value.SelinuxRestoreStatus}.";
                    RootPrivateStatusBanner = msg;
                    SetFeedback(msg, success: true, warning: false, error: false);
                }
                else
                {
                    SetFeedback(res.Error.Message, success: false, warning: false, error: true);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsOperationRunning = false);
        }
    }
}
