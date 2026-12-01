using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Entities;
using DroidForge.Core.Enums;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Converters;

namespace DroidForge.Desktop.ViewModels;

/// <summary>Presentation wrapper for an <see cref="OperationRecord"/>.</summary>
public sealed partial class OperationItemViewModel : ViewModelBase
{
    private readonly Func<Guid, bool>? _cancelHandler;

    public OperationItemViewModel(
        OperationRecord record,
        bool maskSerial,
        bool isAdvancedMode,
        Func<Guid, bool>? cancelHandler = null)
    {
        Record = record ?? throw new ArgumentNullException(nameof(record));
        _cancelHandler = cancelHandler;

        IdShort = record.Id.ToString("N")[..8];
        Name = record.Name;
        Category = record.Category.ToString();
        Risk = record.Risk.ToString();
        StateLabel = record.State.ToString();

        IsCompleted = record.State == OperationState.Completed;
        IsFailed = record.State == OperationState.Failed;
        IsRunning = !record.IsTerminal;
        CanCancel = !record.IsTerminal && !record.CancellationRequested && cancelHandler is not null;

        TargetDevice = string.IsNullOrWhiteSpace(record.DeviceSerial)
            ? "Host"
            : maskSerial ? SerialMasker.Mask(record.DeviceSerial) : record.DeviceSerial;

        TimestampDisplay = DisplayFormatters.FormatTimestamp(record.CreatedAt);
        DurationDisplay = record.Duration is { } dur
            ? DisplayFormatters.FormatDuration(dur)
            : record.IsTerminal ? "< 1 ms" : "In progress";

        StatusSummary = record.Error?.Message ?? record.StatusMessage ?? StateLabel;
        TechnicalError = isAdvancedMode ? record.Error?.TechnicalDetails : null;
        HasTechnicalError = !string.IsNullOrWhiteSpace(TechnicalError);

        FormattedLogs = record.Log
            .Select(l => $"[{l.Timestamp.ToLocalTime():HH:mm:ss.fff}] [{l.Level}] {l.Message}")
            .ToArray();
    }

    public OperationRecord Record { get; }

    public Guid Id => Record.Id;

    public string IdShort { get; }

    public string Name { get; }

    public string Category { get; }

    public string Risk { get; }

    public string StateLabel { get; }

    public bool IsCompleted { get; }

    public bool IsFailed { get; }

    public bool IsRunning { get; }

    public bool CanCancel { get; }

    public string TargetDevice { get; }

    public string TimestampDisplay { get; }

    public string DurationDisplay { get; }

    public string StatusSummary { get; }

    public string? TechnicalError { get; }

    public bool HasTechnicalError { get; }

    public IReadOnlyList<string> FormattedLogs { get; }

    [RelayCommand]
    private void Cancel() => _cancelHandler?.Invoke(Record.Id);
}
