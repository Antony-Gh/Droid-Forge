using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Application.Services;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;
using DroidForge.Modules;

namespace DroidForge.Desktop.ViewModels;

/// <summary>
/// Observable presentation item for a single persistent <see cref="TransferJob"/>.
/// Accurately distinguishes all 6 transfer states, honest progress (never reporting 100% prior to
/// verified completion), observed-only transfer speed, and exact integrity semantics.
/// </summary>
public sealed partial class TransferJobItemViewModel : ViewModelBase
{
    private readonly Func<Guid, Task> _cancelAction;
    private readonly Func<Guid, Task> _retryAction;
    private readonly Func<Guid, Task>? _pauseAction;
    private readonly Func<Guid, Task>? _resumeAction;

    // Observed progress sampling for honest speed calculation (never fabricated).
    private long _lastSpeedSampleBytes;
    private DateTimeOffset? _lastSpeedSampleTime;
    private double _smoothedBytesPerSec;

    [ObservableProperty]
    private TransferJob _job;

    [ObservableProperty]
    private string _deviceDisplay = string.Empty;

    [ObservableProperty]
    private string _fileName = string.Empty;

    [ObservableProperty]
    private string _sourcePath = string.Empty;

    [ObservableProperty]
    private string _destinationPath = string.Empty;

    [ObservableProperty]
    private TransferJobState _state;

    [ObservableProperty]
    private string _stateLabel = "Queued";

    [ObservableProperty]
    private bool _isQueued;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isCompleted;

    [ObservableProperty]
    private bool _isFailed;

    [ObservableProperty]
    private bool _isCancelled;

    [ObservableProperty]
    private bool _isInterrupted;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private double _displayProgressValue;

    [ObservableProperty]
    private bool _hasDeterminateProgress;

    [ObservableProperty]
    private bool _showIndeterminateProgress;

    [ObservableProperty]
    private string _progressPercentDisplay = string.Empty;

    [ObservableProperty]
    private string _bytesDisplay = string.Empty;

    [ObservableProperty]
    private string _speedDisplay = string.Empty;

    [ObservableProperty]
    private string _etaDisplay = string.Empty;

    [ObservableProperty]
    private TransferIntegrityStatus _integrityStatus;

    [ObservableProperty]
    private string _integrityBadgeText = string.Empty;

    [ObservableProperty]
    private bool _isIntegritySizeVerified;

    [ObservableProperty]
    private bool _isIntegrityHashCalculated;

    [ObservableProperty]
    private bool _isIntegrityHashVerified;

    [ObservableProperty]
    private bool _isIntegrityVerificationFailed;

    [ObservableProperty]
    private string _localSha256 = string.Empty;

    [ObservableProperty]
    private string _shortSha256Display = string.Empty;

    [ObservableProperty]
    private string _createdAtDisplay = string.Empty;

    [ObservableProperty]
    private string _completedAtDisplay = string.Empty;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private string _partialFileState = string.Empty;

    [ObservableProperty]
    private string _conflictPolicyDisplay = string.Empty;

    public TransferJobItemViewModel(
        TransferJob job,
        string deviceDisplay,
        Func<Guid, Task> cancelAction,
        Func<Guid, Task> retryAction,
        DateTimeOffset? observedAt = null,
        Func<Guid, Task>? pauseAction = null,
        Func<Guid, Task>? resumeAction = null)
    {
        _job = job ?? throw new ArgumentNullException(nameof(job));
        _cancelAction = cancelAction ?? throw new ArgumentNullException(nameof(cancelAction));
        _retryAction = retryAction ?? throw new ArgumentNullException(nameof(retryAction));
        _pauseAction = pauseAction;
        _resumeAction = resumeAction;

        JobId = job.Id;
        ShortId = job.Id.ToString("N")[..8];
        DeviceSerial = job.DeviceSerial;
        Direction = job.Direction;
        DirectionGlyph = job.Direction == TransferDirection.Upload ? "↑" : "↓";
        DirectionLabel = job.Direction == TransferDirection.Upload ? "Upload" : "Download";

        ApplyUpdate(job, deviceDisplay, observedAt);
    }

    public Guid JobId { get; }

    public string ShortId { get; }

    public string DeviceSerial { get; }

    public TransferDirection Direction { get; }

    public string DirectionGlyph { get; }

    public string DirectionLabel { get; }

    public bool HasSpeed => !string.IsNullOrWhiteSpace(SpeedDisplay);

    public bool HasEta => !string.IsNullOrWhiteSpace(EtaDisplay);

    public double CurrentBytesPerSecond => IsRunning ? _smoothedBytesPerSec : 0.0;

    public bool HasProgressPercent => !string.IsNullOrWhiteSpace(ProgressPercentDisplay);

    public bool HasIntegrityBadge => !string.IsNullOrWhiteSpace(IntegrityBadgeText);

    public bool HasLocalSha256 => !string.IsNullOrWhiteSpace(LocalSha256);

    public bool HasCompletedAt => !string.IsNullOrWhiteSpace(CompletedAtDisplay);

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasPartialFileState => !string.IsNullOrWhiteSpace(PartialFileState);

    public bool CanCancel => State is TransferJobState.Queued or TransferJobState.Running or TransferJobState.Paused;

    public bool CanRetry => State is TransferJobState.Failed or TransferJobState.Cancelled or TransferJobState.Interrupted;

    public bool CanPause => _pauseAction is not null && State is TransferJobState.Queued or TransferJobState.Running;

    public bool CanResume => _resumeAction is not null && State == TransferJobState.Paused;

    public void ApplyUpdate(TransferJob job, string deviceDisplay, DateTimeOffset? observedAt = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        DeviceDisplay = deviceDisplay;
        SourcePath = job.SourcePath;
        DestinationPath = job.DestinationPath;
        FileName = ResolveDisplayFileName(job);

        State = job.State;
        IsQueued = job.State == TransferJobState.Queued;
        IsRunning = job.State == TransferJobState.Running;
        IsCompleted = job.State == TransferJobState.Completed;
        IsFailed = job.State == TransferJobState.Failed;
        IsCancelled = job.State == TransferJobState.Cancelled;
        IsInterrupted = job.State == TransferJobState.Interrupted;
        IsPaused = job.State == TransferJobState.Paused;

        StateLabel = job.State switch
        {
            TransferJobState.Queued => "Queued",
            TransferJobState.Running => "Running",
            TransferJobState.Completed => "Completed",
            TransferJobState.Failed => "Failed",
            TransferJobState.Cancelled => "Cancelled",
            TransferJobState.Interrupted => "Interrupted",
            TransferJobState.Paused => "Paused",
            _ => job.State.ToString(),
        };

        // Honest progress calculation: NEVER report 100% while Running (bytes may still be flushing/hashing/verifying).
        if (job.State == TransferJobState.Completed)
        {
            var isSkipped = job.PartialFileState?.Contains("Skipped", StringComparison.OrdinalIgnoreCase) == true;
            HasDeterminateProgress = !isSkipped;
            ShowIndeterminateProgress = false;
            DisplayProgressValue = isSkipped ? 0.0 : 100.0;
            ProgressPercentDisplay = isSkipped ? "Skipped" : "100%";
        }
        else if (job.State == TransferJobState.Running)
        {
            if (job.TotalBytes is > 0)
            {
                var rawPct = (double)job.TransferredBytes * 100.0 / job.TotalBytes.Value;
                var clampedPct = Math.Clamp(rawPct, 0.0, 99.0);
                HasDeterminateProgress = true;
                ShowIndeterminateProgress = false;
                DisplayProgressValue = clampedPct;
                ProgressPercentDisplay = rawPct >= 100.0
                    ? "Verifying (99%)"
                    : string.Create(CultureInfo.InvariantCulture, $"{clampedPct:0}%");
            }
            else
            {
                HasDeterminateProgress = false;
                ShowIndeterminateProgress = true;
                DisplayProgressValue = 0.0;
                ProgressPercentDisplay = string.Empty;
            }
        }
        else
        {
            HasDeterminateProgress = false;
            ShowIndeterminateProgress = false;
            DisplayProgressValue = 0.0;
            ProgressPercentDisplay = job.TotalBytes is > 0 && job.TransferredBytes > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp((double)job.TransferredBytes * 100.0 / job.TotalBytes.Value, 0.0, 99.0):0}%")
                : string.Empty;
        }

        BytesDisplay = FormatBytesProgress(job);
        UpdateObservedSpeed(job, observedAt ?? job.UpdatedAt ?? DateTimeOffset.UtcNow);

        // Honest integrity status presentation: strictly separates SizeVerified, HashCalculated (local), and HashVerified (independent).
        IntegrityStatus = job.IntegrityStatus;
        IsIntegritySizeVerified = job.IntegrityStatus == TransferIntegrityStatus.SizeVerified;
        IsIntegrityHashCalculated = job.IntegrityStatus == TransferIntegrityStatus.HashCalculated;
        IsIntegrityHashVerified = job.IntegrityStatus == TransferIntegrityStatus.HashVerified;
        IsIntegrityVerificationFailed = job.IntegrityStatus == TransferIntegrityStatus.VerificationFailed;

        IntegrityBadgeText = job.IntegrityStatus switch
        {
            TransferIntegrityStatus.SizeVerified => "Size Verified",
            TransferIntegrityStatus.HashCalculated => "SHA-256 Calculated (Local)",
            TransferIntegrityStatus.HashVerified => "SHA-256 Verified",
            TransferIntegrityStatus.VerificationFailed => "Verification Failed",
            _ => string.Empty,
        };

        LocalSha256 = job.LocalSha256 ?? string.Empty;
        ShortSha256Display = string.IsNullOrWhiteSpace(job.LocalSha256)
            ? string.Empty
            : job.LocalSha256.Length > 16
                ? $"SHA-256: {job.LocalSha256[..16]}…"
                : $"SHA-256: {job.LocalSha256}";

        CreatedAtDisplay = DisplayFormatters.FormatTimestamp(job.CreatedAt);
        CompletedAtDisplay = job.CompletedAt.HasValue ? DisplayFormatters.FormatTimestamp(job.CompletedAt) : string.Empty;
        ErrorMessage = job.ErrorMessage ?? string.Empty;
        PartialFileState = job.PartialFileState ?? string.Empty;
        ConflictPolicyDisplay = job.ConflictPolicy switch
        {
            TransferConflictPolicy.Skip => "Skip",
            TransferConflictPolicy.Rename => "Rename",
            TransferConflictPolicy.OverwriteWithConfirmation => "Overwrite (confirm)",
            _ => job.ConflictPolicy.ToString(),
        };

        OnPropertyChanged(nameof(HasSpeed));
        OnPropertyChanged(nameof(HasEta));
        OnPropertyChanged(nameof(HasProgressPercent));
        OnPropertyChanged(nameof(HasIntegrityBadge));
        OnPropertyChanged(nameof(HasLocalSha256));
        OnPropertyChanged(nameof(HasCompletedAt));
        OnPropertyChanged(nameof(HasErrorMessage));
        OnPropertyChanged(nameof(HasPartialFileState));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        CancelCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private Task CancelAsync() => _cancelAction(JobId);

    [RelayCommand(CanExecute = nameof(CanRetry))]
    private Task RetryAsync() => _retryAction(JobId);

    [RelayCommand(CanExecute = nameof(CanPause))]
    private Task PauseAsync() => _pauseAction is not null ? _pauseAction(JobId) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanResume))]
    private Task ResumeAsync() => _resumeAction is not null ? _resumeAction(JobId) : Task.CompletedTask;

    private void UpdateObservedSpeed(TransferJob job, DateTimeOffset sampleTime)
    {
        if (job.State != TransferJobState.Running)
        {
            _lastSpeedSampleTime = null;
            _lastSpeedSampleBytes = 0;
            _smoothedBytesPerSec = 0;
            SpeedDisplay = string.Empty;
            EtaDisplay = string.Empty;
            return;
        }

        if (_lastSpeedSampleTime is null || job.TransferredBytes < _lastSpeedSampleBytes)
        {
            _lastSpeedSampleTime = sampleTime;
            _lastSpeedSampleBytes = job.TransferredBytes;
            _smoothedBytesPerSec = 0;
            SpeedDisplay = string.Empty;
            EtaDisplay = string.Empty;
            return;
        }

        var elapsedSec = (sampleTime - _lastSpeedSampleTime.Value).TotalSeconds;
        var deltaBytes = job.TransferredBytes - _lastSpeedSampleBytes;
        if (job.TotalBytes is > 0 && job.TransferredBytes >= job.TotalBytes.Value)
        {
            // During final post-transfer SHA-256 verification ("Verifying (99%)"), active byte streaming is done.
            _smoothedBytesPerSec = 0;
            SpeedDisplay = string.Empty;
            EtaDisplay = string.Empty;
            _lastSpeedSampleTime = sampleTime;
            _lastSpeedSampleBytes = job.TransferredBytes;
            return;
        }

        if (elapsedSec >= 0.25 && deltaBytes > 0)
        {
            var instant = deltaBytes / elapsedSec;
            _smoothedBytesPerSec = _smoothedBytesPerSec > 0
                ? (_smoothedBytesPerSec * 0.65) + (instant * 0.35)
                : instant;
            SpeedDisplay = FormatSpeedMbps((long)Math.Round(_smoothedBytesPerSec));
            if (job.TotalBytes is > 0 && job.TotalBytes.Value > job.TransferredBytes && _smoothedBytesPerSec >= 512)
            {
                var remainingSeconds = (job.TotalBytes.Value - job.TransferredBytes) / _smoothedBytesPerSec;
                EtaDisplay = FormatEta(remainingSeconds);
            }
            else
            {
                EtaDisplay = string.Empty;
            }

            _lastSpeedSampleTime = sampleTime;
            _lastSpeedSampleBytes = job.TransferredBytes;
        }
        else if (elapsedSec >= 2.0 && deltaBytes == 0)
        {
            // Clear stale throughput & ETA when a transfer stalls with no byte movement.
            _smoothedBytesPerSec = 0;
            SpeedDisplay = string.Empty;
            EtaDisplay = string.Empty;
            _lastSpeedSampleTime = sampleTime;
        }
    }

    internal static string FormatSpeedMbps(long bytesPerSec)
    {
        if (bytesPerSec >= 1_048_576)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1_048_576.0:0.0} MB/s");
        }

        if (bytesPerSec >= 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1024.0:0} KB/s");
        }

        return $"{bytesPerSec} B/s";
    }

    internal static string FormatEta(double seconds)
    {
        var clamped = Math.Max(0, (long)Math.Ceiling(seconds));
        if (clamped < 60)
        {
            return $"ETA {clamped}s";
        }

        var mins = clamped / 60;
        var secs = clamped % 60;
        if (mins < 60)
        {
            return $"ETA {mins}m {secs:00}s";
        }

        var hrs = mins / 60;
        mins %= 60;
        return $"ETA {hrs}h {mins:00}m";
    }

    private static string FormatBytesProgress(TransferJob job)
    {
        if (job.TotalBytes is > 0)
        {
            return $"{DisplayFormatters.FormatBytes(job.TransferredBytes)} / {DisplayFormatters.FormatBytes(job.TotalBytes.Value)}";
        }

        if (job.TotalBytes == 0)
        {
            return "0 B / 0 B";
        }

        if (job.TransferredBytes > 0)
        {
            return $"{DisplayFormatters.FormatBytes(job.TransferredBytes)} transferred";
        }

        return job.State == TransferJobState.Queued ? "Waiting in device queue" : "Size unavailable";
    }

    private static string ResolveDisplayFileName(TransferJob job)
    {
        if (job.Direction == TransferDirection.Download && RemotePath.TryCreate(job.SourcePath, out var remote))
        {
            return remote.Value.FileName;
        }

        var name = Path.GetFileName(job.SourcePath);
        return string.IsNullOrWhiteSpace(name) ? job.SourcePath : name;
    }
}

/// <summary>
/// Presentation-layer ViewModel for DroidForge's persistent transfer queue panel.
/// Consumes <see cref="ITransferQueueService"/> directly without creating a second queue or touching SQLite.
/// Prevents duplicate subscriptions on navigation, marshals updates onto the Avalonia UI thread,
/// bounds rendered collection size, and exposes only service-supported actions.
/// </summary>
public sealed partial class TransferQueueViewModel : ViewModelBase, IDisposable
{
    public const int MaxDisplayedJobs = 200;

    private readonly ITransferQueueService _transferQueueService;
    private readonly IDeviceRegistry _deviceRegistry;
    private readonly IWorkspaceContext _workspace;
    private readonly IUiDispatcher _dispatcher;
    private readonly Dictionary<Guid, TransferJobItemViewModel> _itemsById = new();
    private readonly Dictionary<Guid, TransferBatchGroupViewModel> _groupByJobId = new();
    private readonly HashSet<string> _collapsedGroupKeys = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _pendingJobActions = new();

    private bool _isSubscribed;
    private bool _disposed;

    [ObservableProperty]
    private bool _showSelectedDeviceOnly;

    [ObservableProperty]
    private bool _groupByDestinationFolder = true;

    [ObservableProperty]
    private int _activeCount;

    [ObservableProperty]
    private int _queuedCount;

    [ObservableProperty]
    private int _runningCount;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private int _attentionCount;

    [ObservableProperty]
    private int _pausedCount;

    [ObservableProperty]
    private string _activeThroughputDisplay = string.Empty;

    [ObservableProperty]
    private string _queueSummaryText = "Idle — no transfers";

    [ObservableProperty]
    private string _queueErrorMessage = string.Empty;

    [ObservableProperty]
    private bool _isExpanded = true;

    public TransferQueueViewModel(
        ITransferQueueService transferQueueService,
        IDeviceRegistry deviceRegistry,
        IWorkspaceContext workspace,
        IUiDispatcher dispatcher)
    {
        _transferQueueService = transferQueueService ?? throw new ArgumentNullException(nameof(transferQueueService));
        _deviceRegistry = deviceRegistry ?? throw new ArgumentNullException(nameof(deviceRegistry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        EnsureSubscribed();
        RefreshFromService();
    }

    public ObservableCollection<TransferJobItemViewModel> VisibleJobs { get; } = [];

    public ObservableCollection<TransferBatchGroupViewModel> VisibleGroups { get; } = [];

    public bool HasJobs => VisibleJobs.Count > 0;

    public bool ShowJobsBody => IsExpanded && HasJobs;

    public bool ShowGroupedJobs => ShowJobsBody && GroupByDestinationFolder;

    public bool ShowFlatJobs => ShowJobsBody && !GroupByDestinationFolder;

    public bool HasQueueError => !string.IsNullOrWhiteSpace(QueueErrorMessage);

    public bool HasTerminalJobs => _itemsById.Values.Any(i => i.Job.IsTerminal);

    public bool HasPendingQueuedJobs => QueuedCount > 0;

    public bool HasRunningJobs => RunningCount > 0;

    public bool HasAttentionJobs => AttentionCount > 0;

    public bool HasPausedJobs => PausedCount > 0;

    public bool HasPauseableJobs => RunningCount + QueuedCount > 0;

    public bool HasActiveThroughput => !string.IsNullOrWhiteSpace(ActiveThroughputDisplay);

    public bool HasCompletedJobs => CompletedCount > 0;

    public string ExpandToggleLabel => IsExpanded ? "Collapse" : "Expand";

    public string ExpandToggleGlyph => IsExpanded ? "▾" : "▸";

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandToggleLabel));
        OnPropertyChanged(nameof(ExpandToggleGlyph));
        OnPropertyChanged(nameof(ShowJobsBody));
        OnPropertyChanged(nameof(ShowGroupedJobs));
        OnPropertyChanged(nameof(ShowFlatJobs));
    }

    partial void OnGroupByDestinationFolderChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowGroupedJobs));
        OnPropertyChanged(nameof(ShowFlatJobs));
    }

    partial void OnRunningCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasRunningJobs));
        OnPropertyChanged(nameof(HasPauseableJobs));
        PauseAllCommand.NotifyCanExecuteChanged();
    }

    partial void OnAttentionCountChanged(int value) => OnPropertyChanged(nameof(HasAttentionJobs));

    partial void OnPausedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPausedJobs));
        ResumeAllCommand.NotifyCanExecuteChanged();
    }

    partial void OnActiveThroughputDisplayChanged(string value) => OnPropertyChanged(nameof(HasActiveThroughput));

    partial void OnCompletedCountChanged(int value) => OnPropertyChanged(nameof(HasCompletedJobs));

    [RelayCommand]
    public void ToggleExpanded() => IsExpanded = !IsExpanded;

    /// <summary>
    /// Idempotent activation hook called when the File Manager page opens or reopens:
    /// guarantees a single active subscription and refreshes persisted queue state from the service.
    /// </summary>
    public void Activate()
    {
        if (_disposed)
        {
            return;
        }

        EnsureSubscribed();
        RefreshFromService();
    }

    partial void OnShowSelectedDeviceOnlyChanged(bool value) => RebuildVisibleJobs();

    partial void OnQueueErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasQueueError));

    partial void OnQueuedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPendingQueuedJobs));
        OnPropertyChanged(nameof(HasPauseableJobs));
        StartQueuedJobsCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasPendingQueuedJobs))]
    public void StartQueuedJobs()
    {
        try
        {
            QueueErrorMessage = string.Empty;
            _transferQueueService.StartQueuedJobs();
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not start queued transfers: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasPauseableJobs))]
    public async Task PauseAllAsync()
    {
        try
        {
            QueueErrorMessage = string.Empty;
            await _transferQueueService.PauseAllAsync().ConfigureAwait(true);
            RefreshFromService();
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not pause transfers: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasPausedJobs))]
    public async Task ResumeAllAsync()
    {
        try
        {
            QueueErrorMessage = string.Empty;
            await _transferQueueService.ResumeAllAsync().ConfigureAwait(true);
            RefreshFromService();
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not resume transfers: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasTerminalJobs))]
    public async Task ClearTerminalJobsAsync()
    {
        try
        {
            QueueErrorMessage = string.Empty;
            await _transferQueueService.ClearTerminalJobsAsync().ConfigureAwait(true);
            RefreshFromService();
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not clear completed transfer history: {ex.Message}";
        }
    }

    [RelayCommand]
    public void DismissQueueError() => QueueErrorMessage = string.Empty;

    public async Task CancelJobAsync(Guid jobId)
    {
        if (!_pendingJobActions.Add(jobId))
        {
            return;
        }

        try
        {
            QueueErrorMessage = string.Empty;
            await _transferQueueService.CancelJobAsync(jobId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not cancel transfer: {ex.Message}";
        }
        finally
        {
            _pendingJobActions.Remove(jobId);
        }
    }

    public async Task PauseJobAsync(Guid jobId)
    {
        if (!_pendingJobActions.Add(jobId))
        {
            return;
        }

        try
        {
            QueueErrorMessage = string.Empty;
            await _transferQueueService.PauseJobAsync(jobId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not pause transfer: {ex.Message}";
        }
        finally
        {
            _pendingJobActions.Remove(jobId);
        }
    }

    public async Task ResumeJobAsync(Guid jobId)
    {
        if (!_pendingJobActions.Add(jobId))
        {
            return;
        }

        try
        {
            QueueErrorMessage = string.Empty;
            var res = await _transferQueueService.ResumeJobAsync(jobId).ConfigureAwait(true);
            if (!res.IsSuccess)
            {
                QueueErrorMessage = res.Error.Message;
            }
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not resume transfer: {ex.Message}";
        }
        finally
        {
            _pendingJobActions.Remove(jobId);
        }
    }

    public async Task RetryJobAsync(Guid jobId)
    {
        if (!_pendingJobActions.Add(jobId))
        {
            return;
        }

        try
        {
            QueueErrorMessage = string.Empty;
            var res = await _transferQueueService.RetryJobAsync(jobId).ConfigureAwait(true);
            if (!res.IsSuccess)
            {
                QueueErrorMessage = res.Error.Message;
            }
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not retry transfer: {ex.Message}";
        }
        finally
        {
            _pendingJobActions.Remove(jobId);
        }
    }

    public void RefreshFromService()
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<TransferJob> snapshot;
        try
        {
            snapshot = _transferQueueService.Jobs;
        }
        catch (Exception ex)
        {
            QueueErrorMessage = $"Could not read transfer queue state: {ex.Message}";
            return;
        }

        var presentIds = new HashSet<Guid>();
        foreach (var job in snapshot)
        {
            presentIds.Add(job.Id);
            UpsertItemCore(job);
        }

        var removed = _itemsById.Keys.Where(id => !presentIds.Contains(id)).ToArray();
        foreach (var id in removed)
        {
            _itemsById.Remove(id);
        }

        RebuildVisibleJobs();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_isSubscribed)
        {
            _isSubscribed = false;
            _transferQueueService.JobUpdated -= OnJobUpdated;
            _deviceRegistry.StateChanged -= OnDeviceOrPrivacyChanged;
            _workspace.PrivacyChanged -= OnDeviceOrPrivacyChanged;
            _workspace.SectionChanged -= OnSectionChanged;
        }
    }

    private void EnsureSubscribed()
    {
        if (_isSubscribed || _disposed)
        {
            return;
        }

        _isSubscribed = true;
        _transferQueueService.JobUpdated += OnJobUpdated;
        _deviceRegistry.StateChanged += OnDeviceOrPrivacyChanged;
        _workspace.PrivacyChanged += OnDeviceOrPrivacyChanged;
        _workspace.SectionChanged += OnSectionChanged;
    }

    private void OnJobUpdated(object? sender, TransferJob job)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var isNew = !_itemsById.ContainsKey(job.Id);
            var previousState = !isNew ? _itemsById[job.Id].State : (TransferJobState?)null;

            UpsertItemCore(job);

            // Re-sort visible list only when a job is newly added or changes lifecycle state (avoids flicker on byte ticks).
            if (isNew || previousState != job.State)
            {
                RebuildVisibleJobs();
            }
            else
            {
                if (_groupByJobId.TryGetValue(job.Id, out var group))
                {
                    group.RefreshMetrics();
                }

                UpdateCounters();
            }
        });
    }

    private void OnDeviceOrPrivacyChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            foreach (var item in _itemsById.Values)
            {
                item.DeviceDisplay = ResolveDeviceDisplay(item.DeviceSerial);
            }

            foreach (var group in VisibleGroups)
            {
                group.DeviceDisplay = ResolveDeviceDisplay(group.DeviceSerial);
            }

            if (ShowSelectedDeviceOnly)
            {
                RebuildVisibleJobs();
            }
        });
    }

    private void OnSectionChanged(object? sender, NavigationSectionId section)
    {
        if (_disposed || section != NavigationSectionId.FileManager)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                Activate();
            }
        });
    }

    private void UpsertItemCore(TransferJob job)
    {
        var deviceDisplay = ResolveDeviceDisplay(job.DeviceSerial);
        if (_itemsById.TryGetValue(job.Id, out var existing))
        {
            existing.ApplyUpdate(job, deviceDisplay);
        }
        else
        {
            _itemsById[job.Id] = new TransferJobItemViewModel(
                job,
                deviceDisplay,
                CancelJobAsync,
                RetryJobAsync,
                pauseAction: PauseJobAsync,
                resumeAction: ResumeJobAsync);
        }
    }

    private void RebuildVisibleJobs()
    {
        var selectedSerial = ShowSelectedDeviceOnly ? _deviceRegistry.SelectedDevice?.Serial : null;

        var ordered = _itemsById.Values
            .Where(item => !ShowSelectedDeviceOnly
                || (!string.IsNullOrWhiteSpace(selectedSerial)
                    && string.Equals(item.DeviceSerial, selectedSerial, StringComparison.Ordinal)))
            .OrderBy(item => GetSortPriority(item.State))
            .ThenByDescending(item => item.Job.UpdatedAt ?? item.Job.CreatedAt)
            .Take(MaxDisplayedJobs)
            .ToArray();

        VisibleJobs.Clear();
        foreach (var item in ordered)
        {
            VisibleJobs.Add(item);
        }

        _groupByJobId.Clear();
        VisibleGroups.Clear();

        var grouped = ordered
            .GroupBy(item =>
            {
                var folderPath = ResolveBatchFolderPath(item.Job);
                return (item.DeviceSerial, item.Direction, FolderPath: folderPath, Key: $"{item.DeviceSerial}|{(int)item.Direction}|{folderPath}");
            })
            .Select(g => new
            {
                g.Key,
                Items = g.ToArray(),
                MinPriority = g.Min(i => GetSortPriority(i.State)),
                LatestAt = g.Max(i => i.Job.UpdatedAt ?? i.Job.CreatedAt),
            })
            .OrderBy(g => g.MinPriority)
            .ThenByDescending(g => g.LatestAt);

        foreach (var entry in grouped)
        {
            var isExpanded = !_collapsedGroupKeys.Contains(entry.Key.Key);
            var deviceDisplay = entry.Items[0].DeviceDisplay;
            var groupVm = new TransferBatchGroupViewModel(
                entry.Key.Key,
                entry.Key.DeviceSerial,
                deviceDisplay,
                entry.Key.Direction,
                entry.Key.FolderPath,
                entry.Items,
                isExpanded,
                CancelJobAsync,
                RetryJobAsync,
                OnGroupExpandedChanged);

            VisibleGroups.Add(groupVm);
            foreach (var item in entry.Items)
            {
                _groupByJobId[item.JobId] = groupVm;
            }
        }

        UpdateCounters();
    }

    private void OnGroupExpandedChanged(string groupKey, bool isExpanded)
    {
        if (isExpanded)
        {
            _collapsedGroupKeys.Remove(groupKey);
        }
        else
        {
            _collapsedGroupKeys.Add(groupKey);
        }
    }

    private static string ResolveBatchFolderPath(TransferJob job)
    {
        if (string.IsNullOrWhiteSpace(job.DestinationPath))
        {
            return "(Unknown folder)";
        }

        if (job.Direction == TransferDirection.Upload)
        {
            var normalized = job.DestinationPath.Replace('\\', '/').TrimEnd('/');
            var slash = normalized.LastIndexOf('/');
            return slash > 0 ? normalized[..slash] : "/";
        }

        var dir = Path.GetDirectoryName(job.DestinationPath);
        return string.IsNullOrWhiteSpace(dir) ? job.DestinationPath : dir;
    }

    private void UpdateCounters()
    {
        var selectedSerial = ShowSelectedDeviceOnly ? _deviceRegistry.SelectedDevice?.Serial : null;
        var scoped = _itemsById.Values
            .Where(item => !ShowSelectedDeviceOnly
                || (!string.IsNullOrWhiteSpace(selectedSerial)
                    && string.Equals(item.DeviceSerial, selectedSerial, StringComparison.Ordinal)))
            .ToArray();
        var running = 0;
        var queued = 0;
        var paused = 0;
        var completed = 0;
        var attention = 0;
        double aggregateBps = 0.0;
        long totalRemainingBytes = 0;

        foreach (var item in scoped)
        {
            switch (item.State)
            {
                case TransferJobState.Running:
                    running++;
                    aggregateBps += item.CurrentBytesPerSecond;
                    if (item.Job.TotalBytes is > 0 && item.Job.TotalBytes.Value > item.Job.TransferredBytes)
                    {
                        totalRemainingBytes += item.Job.TotalBytes.Value - item.Job.TransferredBytes;
                    }
                    break;
                case TransferJobState.Queued:
                    queued++;
                    if (item.Job.TotalBytes is > 0)
                    {
                        totalRemainingBytes += item.Job.TotalBytes.Value;
                    }
                    break;
                case TransferJobState.Paused:
                    paused++;
                    break;
                case TransferJobState.Completed:
                    completed++;
                    break;
                case TransferJobState.Failed:
                case TransferJobState.Interrupted:
                    attention++;
                    break;
            }
        }

        RunningCount = running;
        QueuedCount = queued;
        PausedCount = paused;
        ActiveCount = running + queued;
        CompletedCount = completed;
        AttentionCount = attention;

        if (aggregateBps >= 512)
        {
            var speedText = TransferJobItemViewModel.FormatSpeedMbps((long)Math.Round(aggregateBps));
            ActiveThroughputDisplay = totalRemainingBytes > 0
                ? $"{speedText} • {TransferJobItemViewModel.FormatEta(totalRemainingBytes / aggregateBps)}"
                : speedText;
        }
        else
        {
            ActiveThroughputDisplay = string.Empty;
        }

        QueueSummaryText = scoped.Length == 0
            ? "Idle — no transfers"
            : $"{running} running • {queued} queued • {completed} completed"
              + (paused > 0 ? $" • {paused} paused" : string.Empty)
              + (attention > 0 ? $" • {attention} need attention" : string.Empty);

        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(ShowJobsBody));
        OnPropertyChanged(nameof(ShowGroupedJobs));
        OnPropertyChanged(nameof(ShowFlatJobs));
        OnPropertyChanged(nameof(HasTerminalJobs));
        ClearTerminalJobsCommand.NotifyCanExecuteChanged();
    }

    private string ResolveDeviceDisplay(string serial)
    {
        var masked = _workspace.MaskSerialNumbers ? SerialMasker.Mask(serial) : serial;
        var device = _deviceRegistry.Devices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.Ordinal));
        return device is not null ? $"{device.DisplayName} ({masked})" : masked;
    }

    private static int GetSortPriority(TransferJobState state) => state switch
    {
        TransferJobState.Running => 0,
        TransferJobState.Queued => 1,
        TransferJobState.Paused => 2,
        TransferJobState.Interrupted => 3,
        TransferJobState.Failed => 4,
        TransferJobState.Cancelled => 5,
        TransferJobState.Completed => 6,
        _ => 7,
    };
}

/// <summary>
/// Collapsible folder-level batch container grouping related <see cref="TransferJobItemViewModel"/> entries
/// sharing the same device, transfer direction, and destination folder.
/// </summary>
public sealed partial class TransferBatchGroupViewModel : ViewModelBase
{
    private readonly Func<Guid, Task> _cancelAction;
    private readonly Func<Guid, Task> _retryAction;
    private readonly Action<string, bool> _expandedChanged;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _deviceDisplay;

    [ObservableProperty]
    private int _runningCount;

    [ObservableProperty]
    private int _queuedCount;

    [ObservableProperty]
    private int _pausedCount;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private int _attentionCount;

    [ObservableProperty]
    private int _cancelledCount;

    [ObservableProperty]
    private double _aggregateProgressValue;

    [ObservableProperty]
    private bool _hasDeterminateProgress;

    [ObservableProperty]
    private string _progressSummaryText = string.Empty;

    [ObservableProperty]
    private string _batchStatusText = string.Empty;

    public TransferBatchGroupViewModel(
        string groupKey,
        string deviceSerial,
        string deviceDisplay,
        TransferDirection direction,
        string folderPath,
        IReadOnlyList<TransferJobItemViewModel> items,
        bool isExpanded,
        Func<Guid, Task> cancelAction,
        Func<Guid, Task> retryAction,
        Action<string, bool> expandedChanged)
    {
        GroupKey = groupKey;
        DeviceSerial = deviceSerial;
        _deviceDisplay = deviceDisplay;
        Direction = direction;
        DirectionGlyph = direction == TransferDirection.Upload ? "↑" : "↓";
        DirectionLabel = direction == TransferDirection.Upload ? "Upload" : "Download";
        FolderPath = folderPath;
        FolderName = ResolveFolderName(folderPath);
        Items = new ObservableCollection<TransferJobItemViewModel>(items);
        _isExpanded = isExpanded;
        _cancelAction = cancelAction;
        _retryAction = retryAction;
        _expandedChanged = expandedChanged;

        RefreshMetrics();
    }

    public string GroupKey { get; }

    public string DeviceSerial { get; }

    public TransferDirection Direction { get; }

    public string DirectionGlyph { get; }

    public string DirectionLabel { get; }

    public string FolderPath { get; }

    public string FolderName { get; }

    public ObservableCollection<TransferJobItemViewModel> Items { get; }

    public int ItemsCount => Items.Count;

    public string FileCountBadgeText => ItemsCount == 1 ? "1 file" : $"{ItemsCount} files";

    public string ExpandToggleGlyph => IsExpanded ? "▾" : "▸";

    public bool HasRunningJobs => RunningCount > 0;

    public bool HasPausedJobs => PausedCount > 0;

    public bool HasAttentionJobs => AttentionCount > 0;

    public bool HasCompletedJobs => CompletedCount > 0;

    public bool CanCancelBatch => RunningCount + QueuedCount + PausedCount > 0;

    public bool CanRetryBatch => AttentionCount > 0 || CancelledCount > 0;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandToggleGlyph));
        _expandedChanged(GroupKey, value);
    }

    [RelayCommand]
    public void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand(CanExecute = nameof(CanCancelBatch))]
    public async Task CancelBatchAsync()
    {
        var ids = Items.Where(i => i.CanCancel).Select(i => i.JobId).ToArray();
        foreach (var id in ids)
        {
            await _cancelAction(id).ConfigureAwait(true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetryBatch))]
    public async Task RetryBatchAsync()
    {
        var ids = Items.Where(i => i.CanRetry).Select(i => i.JobId).ToArray();
        foreach (var id in ids)
        {
            await _retryAction(id).ConfigureAwait(true);
        }
    }

    public void RefreshMetrics()
    {
        var running = 0;
        var queued = 0;
        var paused = 0;
        var completed = 0;
        var attention = 0;
        var cancelled = 0;
        long totalBytes = 0;
        long transferredBytes = 0;
        var allHaveKnownSizes = Items.Count > 0;

        foreach (var item in Items)
        {
            switch (item.State)
            {
                case TransferJobState.Running:
                    running++;
                    break;
                case TransferJobState.Queued:
                    queued++;
                    break;
                case TransferJobState.Paused:
                    paused++;
                    break;
                case TransferJobState.Completed:
                    completed++;
                    break;
                case TransferJobState.Failed:
                case TransferJobState.Interrupted:
                    attention++;
                    break;
                case TransferJobState.Cancelled:
                    cancelled++;
                    break;
            }

            if (item.Job.TotalBytes is > 0)
            {
                totalBytes += item.Job.TotalBytes.Value;
                var itemTransferred = item.State == TransferJobState.Completed
                    ? Math.Max(item.Job.TransferredBytes, item.Job.TotalBytes.Value)
                    : Math.Min(item.Job.TransferredBytes, item.Job.TotalBytes.Value);
                transferredBytes += itemTransferred;
            }
            else
            {
                allHaveKnownSizes = false;
                transferredBytes += item.Job.TransferredBytes;
            }
        }

        RunningCount = running;
        QueuedCount = queued;
        PausedCount = paused;
        CompletedCount = completed;
        AttentionCount = attention;
        CancelledCount = cancelled;

        if (Items.Count > 0 && completed == Items.Count)
        {
            AggregateProgressValue = 100.0;
            HasDeterminateProgress = true;
        }
        else if (allHaveKnownSizes && totalBytes > 0)
        {
            AggregateProgressValue = Math.Clamp((transferredBytes * 100.0) / totalBytes, 0.0, 99.5);
            HasDeterminateProgress = true;
        }
        else if (Items.Count > 0 && (completed > 0 || running > 0))
        {
            AggregateProgressValue = Math.Clamp((completed * 100.0) / Items.Count, 0.0, 99.5);
            HasDeterminateProgress = true;
        }
        else
        {
            AggregateProgressValue = 0.0;
            HasDeterminateProgress = false;
        }

        ProgressSummaryText = totalBytes > 0
            ? $"{completed}/{Items.Count} done • {DisplayFormatters.FormatBytes(transferredBytes)} / {DisplayFormatters.FormatBytes(totalBytes)}"
            : transferredBytes > 0
                ? $"{completed}/{Items.Count} done • {DisplayFormatters.FormatBytes(transferredBytes)}"
                : $"{completed}/{Items.Count} done";

        var parts = new List<string>(5);
        if (running > 0) parts.Add($"{running} running");
        if (queued > 0) parts.Add($"{queued} queued");
        if (paused > 0) parts.Add($"{paused} paused");
        if (attention > 0) parts.Add($"{attention} attention");
        if (cancelled > 0) parts.Add($"{cancelled} cancelled");
        BatchStatusText = parts.Count > 0 ? string.Join(" • ", parts) : "Completed";

        OnPropertyChanged(nameof(HasRunningJobs));
        OnPropertyChanged(nameof(HasPausedJobs));
        OnPropertyChanged(nameof(HasAttentionJobs));
        OnPropertyChanged(nameof(HasCompletedJobs));
        OnPropertyChanged(nameof(CanCancelBatch));
        OnPropertyChanged(nameof(CanRetryBatch));
        CancelBatchCommand.NotifyCanExecuteChanged();
        RetryBatchCommand.NotifyCanExecuteChanged();
    }

    private static string ResolveFolderName(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || folderPath == "/")
        {
            return folderPath;
        }

        var trimmed = folderPath.TrimEnd('/', '\\');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }
}
