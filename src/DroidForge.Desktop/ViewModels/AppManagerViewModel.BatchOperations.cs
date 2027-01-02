using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;

namespace DroidForge.Desktop.ViewModels;

public sealed record BatchAppAuditFinding(
    string PackageName,
    string Severity,
    int TargetSdk,
    string InstallerDisplay,
    IReadOnlyList<string> FlaggedReasons)
{
    public string SummaryLine => $"[{Severity}] {PackageName} (targetSdk={TargetSdk}, installer={InstallerDisplay}): {string.Join("; ", FlaggedReasons)}";
}

public sealed partial class AppManagerViewModel
{
    private static readonly string[] HighRiskPermissions =
    [
        "android.permission.CAMERA",
        "android.permission.RECORD_AUDIO",
        "android.permission.ACCESS_FINE_LOCATION",
        "android.permission.READ_SMS",
        "android.permission.READ_CONTACTS",
        "android.permission.READ_CALL_LOG",
        "android.permission.REQUEST_INSTALL_PACKAGES",
    ];

    private readonly List<Guid> _lastBatchUndoIds = [];

    public ObservableCollection<BatchAppAuditFinding> BatchAuditFindings { get; } = [];

    [ObservableProperty]
    private string _batchAuditSummary = string.Empty;

    [ObservableProperty]
    private bool _hasBatchAuditSummary;

    [ObservableProperty]
    private bool _hasLastBatchUndo;

    public bool CanRollbackLastBatch => IsDeviceAvailable && !IsOperationRunning && HasLastBatchUndo && _fleetExecutionService is not null;

    private void NotifyBatchOperationsChanged()
    {
        OnPropertyChanged(nameof(CanRollbackLastBatch));
        EnableBatchSelectedCommand.NotifyCanExecuteChanged();
        AuditBatchSelectedCommand.NotifyCanExecuteChanged();
        RollbackLastBatchCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanBatchDebloat))]
    public async Task EnableBatchSelectedAsync()
    {
        var serial = _activeSerial;
        var selectedItems = _allPackages
            .Where(p => p.IsSelectedForBatch && p.IsDisabled)
            .ToArray();

        if (!CanBatchDebloat || string.IsNullOrWhiteSpace(serial))
        {
            return;
        }

        if (selectedItems.Length == 0)
        {
            SetFeedback("Check one or more currently disabled packages to re-enable them in batch.", success: false, warning: true, error: false);
            return;
        }

        if (_confirmationService is null)
        {
            SetFeedback("Confirmation service unavailable; refusing unconfirmed batch enable.", success: false, warning: false, error: true);
            return;
        }

        var confirmed = await _confirmationService.ConfirmAsync(new ConfirmationRequest
        {
            Title = "Confirm Batch Package Re-Enable",
            Message = $"Re-enable {selectedItems.Length} selected disabled package(s) on '--user 0'?",
            Risk = RiskLevel.Low,
            DataLossPossible = false,
            ConfirmButtonText = $"Enable {selectedItems.Length} App(s)",
            DeviceSerial = serial,
            Details = selectedItems.Take(12).Select(i => i.PackageName).ToArray(),
        }).ConfigureAwait(true);

        if (!confirmed)
        {
            return;
        }

        IsOperationRunning = true;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyEnablingBatchAppsTitle,
            string.Format(Strings.BusyEnablingBatchAppsDetailFormat, selectedItems.Length),
            0);
        try
        {
            var enabledCount = 0;
            var failedCount = 0;
            var allowSystem = IsAdvancedMode;
            for (var i = 0; i < selectedItems.Length; i++)
            {
                var item = selectedItems[i];
                busy.ReportProgress($"Enabling {item.PackageName} ({i + 1}/{selectedItems.Length})...", ((i + 1) * 100.0) / selectedItems.Length);
                if (item.IsSystemApp && !allowSystem)
                {
                    failedCount++;
                    continue;
                }

                var (_, res) = await _appManagerService.SetPackageEnabledAsync(
                    serial,
                    item.Summary,
                    enabled: true,
                    allowSystemModification: allowSystem).ConfigureAwait(true);
                if (res.IsSuccess) enabledCount++; else failedCount++;
            }

            ClearBatchSelection();
            await RefreshPackagesAsync().ConfigureAwait(true);
            SetFeedback(
                $"Batch re-enable finished: {enabledCount} enabled, {failedCount} skipped/failed.",
                success: failedCount == 0,
                warning: failedCount > 0,
                error: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanBatchDebloat))]
    public async Task AuditBatchSelectedAsync()
    {
        const int maxAuditCount = 25;
        var serial = _activeSerial;
        var allSelected = _allPackages
            .Where(p => p.IsSelectedForBatch)
            .ToArray();
        var selectedItems = allSelected
            .Take(maxAuditCount)
            .ToArray();
        var wasTruncated = allSelected.Length > selectedItems.Length;

        if (!CanBatchDebloat || string.IsNullOrWhiteSpace(serial) || selectedItems.Length == 0)
        {
            return;
        }

        IsOperationRunning = true;
        BatchAuditFindings.Clear();
        HasBatchAuditSummary = false;
        using var busy = _workspace.BeginBusyOperation(
            Strings.BusyAuditingBatchAppsTitle,
            string.Format(Strings.BusyAuditingBatchAppsDetailFormat, selectedItems.Length),
            0);
        try
        {
            var highRiskCount = 0;
            for (var i = 0; i < selectedItems.Length; i++)
            {
                var item = selectedItems[i];
                busy.ReportProgress($"Auditing {item.PackageName} ({i + 1}/{selectedItems.Length})...", ((i + 1) * 100.0) / selectedItems.Length);
                var detRes = await _appManagerService.GetPackageDetailsAsync(serial, item.Summary.PackageName).ConfigureAwait(true);
                if (!detRes.IsSuccess)
                {
                    continue;
                }

                var d = detRes.Value;
                var reasons = new List<string>();
                if (d.TargetSdk is > 0 and < 24)
                {
                    reasons.Add($"Legacy targetSdk={d.TargetSdk} (< API 24)");
                }

                if (string.IsNullOrWhiteSpace(d.InstallerPackage)
                    || (!d.InstallerPackage.Contains("vending", StringComparison.OrdinalIgnoreCase)
                        && !d.InstallerPackage.Contains("android", StringComparison.OrdinalIgnoreCase)
                        && !d.InstallerPackage.Contains("samsung", StringComparison.OrdinalIgnoreCase)))
                {
                    reasons.Add($"Non-store installer: {d.InstallerPackage ?? "sideloaded"}");
                }

                var grantedSensitive = d.GrantedPermissions
                    .Where(p => HighRiskPermissions.Contains(p, StringComparer.OrdinalIgnoreCase))
                    .Select(p => p["android.permission.".Length..])
                    .ToArray();

                if (grantedSensitive.Length > 0)
                {
                    reasons.Add($"Sensitive grants: {string.Join(", ", grantedSensitive)}");
                }

                if (d.IsDebuggable)
                {
                    reasons.Add("DEBUGGABLE manifest flag");
                }

                if (reasons.Count == 0)
                {
                    reasons.Add("No elevated security risks detected");
                }

                var severity = (grantedSensitive.Length >= 2 || d.TargetSdk is > 0 and < 24 || d.IsDebuggable)
                    ? "HIGH"
                    : reasons[0].StartsWith("No elevated", StringComparison.Ordinal) ? "OK" : "ADVISORY";

                if (severity == "HIGH")
                {
                    highRiskCount++;
                }

                BatchAuditFindings.Add(new BatchAppAuditFinding(
                    item.PackageName,
                    severity,
                    d.TargetSdk ?? 0,
                    d.InstallerPackage ?? "sideloaded",
                    reasons));
            }

            BatchAuditSummary = wasTruncated
                ? $"Audited {BatchAuditFindings.Count} of {allSelected.Length} selected package(s) (capped at {maxAuditCount}): {highRiskCount} high-attention, {BatchAuditFindings.Count(f => f.Severity == "ADVISORY")} advisory."
                : $"Audited {BatchAuditFindings.Count} package(s): {highRiskCount} high-attention, {BatchAuditFindings.Count(f => f.Severity == "ADVISORY")} advisory.";
            HasBatchAuditSummary = BatchAuditFindings.Count > 0;
            SetFeedback(BatchAuditSummary, success: highRiskCount == 0 && !wasTruncated, warning: highRiskCount > 0 || wasTruncated, error: false);
        }
        finally
        {
            IsOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRollbackLastBatch))]
    public async Task RollbackLastBatchAsync()
    {
        if (_fleetExecutionService is null || _lastBatchUndoIds.Count == 0 || _confirmationService is null)
        {
            return;
        }

        var confirmed = await _confirmationService.ConfirmAsync(new ConfirmationRequest
        {
            Title = "Rollback Last App Manager Batch?",
            Message = $"Revert {_lastBatchUndoIds.Count} recorded Undo Journal action(s) from your most recent App Manager batch disable?",
            Risk = RiskLevel.Medium,
            DataLossPossible = false,
            ConfirmButtonText = "Rollback Batch",
            DeviceSerial = _activeSerial,
        }).ConfigureAwait(true);

        if (!confirmed)
        {
            return;
        }

        IsOperationRunning = true;
        try
        {
            var reverted = 0;
            var failed = 0;
            for (var i = _lastBatchUndoIds.Count - 1; i >= 0; i--)
            {
                var res = await _fleetExecutionService.RollbackUndoRecordAsync(_lastBatchUndoIds[i]).ConfigureAwait(true);
                if (res.IsSuccess) reverted++; else failed++;
            }

            _lastBatchUndoIds.Clear();
            HasLastBatchUndo = false;
            await RefreshPackagesAsync().ConfigureAwait(true);
            SetFeedback($"Batch rollback complete: {reverted} reverted, {failed} failed.", success: failed == 0, warning: failed > 0, error: false);
        }
        finally
        {
            IsOperationRunning = false;
            NotifyBatchOperationsChanged();
        }
    }

    [RelayCommand]
    public async Task CopyBatchAuditAsync()
    {
        if (_clipboardService is null || BatchAuditFindings.Count == 0)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine(BatchAuditSummary);
        foreach (var finding in BatchAuditFindings)
        {
            sb.AppendLine(finding.SummaryLine);
        }

        await _clipboardService.SetTextAsync(sb.ToString()).ConfigureAwait(true);
        SetFeedback("Copied batch security audit report to clipboard.", success: true, warning: false, error: false);
    }

    [RelayCommand]
    public void DismissBatchAudit()
    {
        HasBatchAuditSummary = false;
        BatchAuditSummary = string.Empty;
        BatchAuditFindings.Clear();
    }

    private async Task RecordLatestBatchUndoIdsAsync(Guid batchId, int expectedCount)
    {
        if (_fleetExecutionService is null || batchId == Guid.Empty)
        {
            return;
        }

        try
        {
            var limit = Math.Max(200, expectedCount * 2);
            var recent = await _fleetExecutionService.GetRecentUndoRecordsAsync(limit: limit).ConfigureAwait(true);
            _lastBatchUndoIds.Clear();
            foreach (var r in recent)
            {
                if (!r.IsRolledBack && r.BatchId == batchId)
                {
                    _lastBatchUndoIds.Add(r.Id);
                }
            }

            HasLastBatchUndo = _lastBatchUndoIds.Count > 0;
            NotifyBatchOperationsChanged();
        }
        catch
        {
        }
    }
}
