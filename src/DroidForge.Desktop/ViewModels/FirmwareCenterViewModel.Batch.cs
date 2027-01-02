using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Enums;
using DroidForge.Core.Models;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.ViewModels;

public sealed partial class FastbootBatchStepViewModel : ViewModelBase
{
    private readonly Action _onToggled;

    public FastbootBatchStepViewModel(FastbootBatchStep step, Action onToggled)
    {
        Step = step;
        _isEnabled = step.IsEnabled;
        _onToggled = onToggled;
    }

    public FastbootBatchStep Step { get; }

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value) => _onToggled();

    public string StepTitle => Step.Kind switch
    {
        FastbootBatchStepKind.RebootBootloader => $"#{Step.Order} Reboot Bootloader",
        FastbootBatchStepKind.FlashUpdateZip => $"#{Step.Order} fastboot update {Step.ImageRelativePath}",
        _ => $"#{Step.Order} fastboot flash {Step.PartitionName} ({Step.ImageRelativePath})",
    };

    public string StepBadge => Step.IsAllowlisted
        ? (string.IsNullOrWhiteSpace(Step.ExpectedSha256) ? "Allowlisted" : $"SHA-256: {Step.ExpectedSha256[..12]}...")
        : "Blocked (Non-Allowlisted)";

    public string NotesDisplay => Step.Notes ?? string.Empty;

    public FastbootBatchStep ToStep() => Step with { IsEnabled = IsEnabled };
}

public sealed partial class FirmwareCenterViewModel
{
    public ObservableCollection<FastbootBatchStepViewModel> BatchSteps { get; } = [];
    public ObservableCollection<FastbootBatchIssue> BatchIssues { get; } = [];
    public ObservableCollection<FastbootBatchStepResult> BatchStepResults { get; } = [];

    [ObservableProperty]
    private bool _isBatchProfileMode;

    [ObservableProperty]
    private string _batchDirectoryPath = string.Empty;

    [ObservableProperty]
    private FastbootBatchProfile? _loadedBatchProfile;

    [ObservableProperty]
    private bool _preserveUserdataOnBatchScript;

    [ObservableProperty]
    private string _batchProfileSummary = "Choose an extracted factory image folder (with flash-all.bat/.sh or .img files) or load a saved JSON profile.";

    public bool HasLoadedBatchProfile => LoadedBatchProfile is not null;

    public bool HasBatchIssues => BatchIssues.Count > 0;

    public bool HasBatchStepResults => BatchStepResults.Count > 0;

    public bool CanInspectBatchDirectory => !IsBusy && _fastbootBatchService is not null && !string.IsNullOrWhiteSpace(BatchDirectoryPath);

    public bool CanSaveBatchProfile => !IsBusy && _fastbootBatchService is not null && LoadedBatchProfile is not null;

    public bool CanExecuteBatchProfile
    {
        get
        {
            if (IsBusy || _fastbootBatchService is null || LoadedBatchProfile is null || !HasTargetDevice || !IsAdvancedMode)
            {
                return false;
            }

            return BatchSteps.Any(s => s.IsEnabled)
                && !BatchIssues.Any(i => i.IsBlocking);
        }
    }

    partial void OnBatchDirectoryPathChanged(string value) => NotifyCommands();

    private void NotifyBatchCommandsChanged()
    {
        OnPropertyChanged(nameof(HasLoadedBatchProfile));
        OnPropertyChanged(nameof(HasBatchIssues));
        OnPropertyChanged(nameof(HasBatchStepResults));
        OnPropertyChanged(nameof(CanInspectBatchDirectory));
        OnPropertyChanged(nameof(CanSaveBatchProfile));
        OnPropertyChanged(nameof(CanExecuteBatchProfile));
        InspectBatchDirectoryCommand.NotifyCanExecuteChanged();
        SaveBatchProfileJsonCommand.NotifyCanExecuteChanged();
        ExecuteBatchProfileCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public async Task BrowseBatchDirectoryAsync()
    {
        if (IsBusy || _fastbootBatchService is null)
        {
            return;
        }

        var dir = await _filePicker.PickDestinationFolderAsync("Select Stock Factory / flash-all Directory").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        BatchDirectoryPath = dir;
        await InspectBatchDirectoryAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanInspectBatchDirectory))]
    public async Task InspectBatchDirectoryAsync()
    {
        if (IsBusy || _fastbootBatchService is null || string.IsNullOrWhiteSpace(BatchDirectoryPath))
        {
            return;
        }

        IsBusy = true;
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Strings.BusyInspectingBatchTitle,
                string.Format(Strings.BusyInspectingBatchDetailFormat, Path.GetFileName(BatchDirectoryPath)));
            var stripWipe = IsAdvancedMode && PreserveUserdataOnBatchScript;
            var res = stripWipe
                ? await _fastbootBatchService.InspectDirectoryAsync(BatchDirectoryPath.Trim(), stripUserdataWipeFlag: true).ConfigureAwait(false)
                : await _fastbootBatchService.InspectDirectoryAsync(BatchDirectoryPath.Trim()).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    ApplyBatchProfile(res.Value);
                    var blockers = res.Value.Issues.Count(i => i.IsBlocking);
                    var msg = blockers > 0
                        ? $"Inspected '{res.Value.Name}' ({res.Value.Steps.Count} steps, {blockers} blocking issue(s))."
                        : $"Ready: '{res.Value.Name}' ({res.Value.Steps.Count} allowlisted step(s)).";
                    SetFeedback(msg, blockers > 0 ? NotificationTone.Warning : NotificationTone.Success);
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

    [RelayCommand]
    public async Task LoadBatchProfileJsonAsync()
    {
        if (IsBusy || _fastbootBatchService is null)
        {
            return;
        }

        var path = await _filePicker.PickFileForUploadAsync("Load Saved Fastboot Batch Profile (.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(true);
            var res = _fastbootBatchService.DeserializeProfileJson(json);
            if (res.IsSuccess)
            {
                BatchDirectoryPath = res.Value.RootDirectory;
                ApplyBatchProfile(res.Value);
                SetFeedback($"Loaded Fastboot batch profile '{res.Value.Name}'.", NotificationTone.Success);
            }
            else
            {
                SetFeedback(res.Error.Message, NotificationTone.Error);
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"Failed to read batch profile JSON: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveBatchProfile))]
    public async Task SaveBatchProfileJsonAsync()
    {
        if (_fastbootBatchService is null || LoadedBatchProfile is null)
        {
            return;
        }

        var updated = BuildUpdatedBatchProfile();
        var suggested = $"fastboot-batch_{updated.BuildNumber ?? "profile"}.json";
        var destPath = await _filePicker.PickSaveFileAsync(
            "Save Fastboot Batch Profile (.json)",
            suggested,
            "json",
            "JSON Profile (*.json)").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(destPath))
        {
            return;
        }

        try
        {
            var json = _fastbootBatchService.SerializeProfileJson(updated);
            await AtomicFileWriter.WriteAllTextAsync(destPath, json).ConfigureAwait(true);
            SetFeedback($"Saved Fastboot batch profile to '{destPath}'.", NotificationTone.Success);
        }
        catch (Exception ex)
        {
            SetFeedback($"Failed to save batch profile: {ex.Message}", NotificationTone.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteBatchProfile))]
    public async Task ExecuteBatchProfileAsync()
    {
        if (_fastbootBatchService is null || LoadedBatchProfile is null || string.IsNullOrWhiteSpace(_activeSerial) || IsBusy)
        {
            return;
        }

        var profileToRun = BuildUpdatedBatchProfile();
        IsBusy = true;
        BatchStepResults.Clear();
        NotifyBatchCommandsChanged();
        try
        {
            using var busy = _workspace.BeginBusyOperation(
                Strings.BusyExecutingBatchTitle,
                string.Format(Strings.BusyExecutingBatchDetailFormat, profileToRun.Name));
            var progress = new Progress<string>(status =>
                _dispatcher.Post(() => busy.ReportProgress(status)));

            var res = await _fastbootBatchService.ExecuteBatchAsync(_activeSerial, profileToRun, IsAdvancedMode, progress)
                .ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (res.IsSuccess)
                {
                    foreach (var stepResult in res.Value.StepResults)
                    {
                        BatchStepResults.Add(stepResult);
                    }

                    SetFeedback(res.Value.Summary, NotificationTone.Success);
                    _workspace.Notify(res.Value.Summary, NotificationTone.Success);
                }
                else
                {
                    SetFeedback(res.Error.Message, NotificationTone.Error);
                    _workspace.Notify(res.Error.Message, NotificationTone.Error);
                }

                NotifyBatchCommandsChanged();
            }).ConfigureAwait(false);
        }
        finally
        {
            _dispatcher.Post(() => IsBusy = false);
        }
    }

    private void ApplyBatchProfile(FastbootBatchProfile profile)
    {
        LoadedBatchProfile = profile;
        BatchSteps.Clear();
        BatchIssues.Clear();
        BatchStepResults.Clear();

        foreach (var step in profile.Steps)
        {
            BatchSteps.Add(new FastbootBatchStepViewModel(step, NotifyBatchCommandsChanged));
        }

        foreach (var issue in profile.Issues)
        {
            BatchIssues.Add(issue);
        }

        var boardPart = string.IsNullOrWhiteSpace(profile.TargetBoard) ? "Unspecified board" : $"Board: {profile.TargetBoard}";
        var blPart = string.IsNullOrWhiteSpace(profile.RequiredBootloaderVersion) ? string.Empty : $" • Bootloader >= {profile.RequiredBootloaderVersion}";
        var blockerCount = profile.Issues.Count(i => i.IsBlocking);
        BatchProfileSummary = $"{profile.Name} • {boardPart}{blPart} • {profile.Steps.Count} step(s) • {blockerCount} blocker(s)";
        NotifyBatchCommandsChanged();
    }

    private FastbootBatchProfile BuildUpdatedBatchProfile() =>
        LoadedBatchProfile! with { Steps = BatchSteps.Select(s => s.ToStep()).ToArray() };
}
