using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;
using DroidForge.Core.ValueObjects;
using DroidForge.Desktop.Localization;
using DroidForge.Desktop.Navigation;
using DroidForge.Desktop.Services;

namespace DroidForge.Desktop.Dialogs;

/// <summary>ViewModel for an active modal confirmation prompt.</summary>
public sealed partial class ConfirmationPromptViewModel : ObservableObject
{
    private readonly Action<bool> _complete;

    public ConfirmationPromptViewModel(ConfirmationRequest request, bool maskSerial, Action<bool> complete)
    {
        ArgumentNullException.ThrowIfNull(request);
        _complete = complete ?? throw new ArgumentNullException(nameof(complete));

        Title = request.Title;
        Message = request.Message;
        Risk = request.Risk;
        RiskLabel = string.Format(
            LocalizationService.Instance.CurrentCulture,
            Strings.ConfirmationRiskFormat,
            request.Risk);
        IsHighRisk = request.Risk >= RiskLevel.High;
        DataLossPossible = request.DataLossPossible;
        ConfirmButtonText = request.ConfirmButtonText;
        Details = request.Details;

        if (!string.IsNullOrWhiteSpace(request.DeviceSerial))
        {
            var formattedSerial = maskSerial ? SerialMasker.Mask(request.DeviceSerial) : request.DeviceSerial;
            TargetDeviceSummary = string.IsNullOrWhiteSpace(request.DeviceName)
                ? formattedSerial
                : $"{request.DeviceName} ({formattedSerial})";
        }
    }

    public string Title { get; }

    public string Message { get; }

    public RiskLevel Risk { get; }

    public string RiskLabel { get; }

    public bool IsHighRisk { get; }

    public bool IsNotHighRisk => !IsHighRisk;

    public bool DataLossPossible { get; }

    public bool IsDestructiveConfirm => IsHighRisk || DataLossPossible;

    public string ConfirmButtonText { get; }

    public string? TargetDeviceSummary { get; }

    public IReadOnlyList<string> Details { get; }

    public bool HasTargetDevice => !string.IsNullOrWhiteSpace(TargetDeviceSummary);

    public bool HasDetails => Details.Count > 0;

    [RelayCommand]
    private void Confirm() => _complete(true);

    [RelayCommand]
    private void Cancel() => _complete(false);
}

/// <summary>
/// Presents confirmation requests as a modal in-window overlay so risky operations always require explicit
/// user action and remain testable in headless Avalonia sessions.
/// </summary>
public sealed class ModalConfirmationService(IUiDispatcher dispatcher, IWorkspaceContext workspace) : IConfirmationService
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public ConfirmationPromptViewModel? CurrentPrompt { get; private set; }

    public event EventHandler? PromptChanged;

    public async Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _dialogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = cancellationToken.Register(() => tcs.TrySetResult(false));

            dispatcher.Post(() =>
            {
                CurrentPrompt = new ConfirmationPromptViewModel(
                    request,
                    workspace.MaskSerialNumbers,
                    accepted => tcs.TrySetResult(accepted));
                PromptChanged?.Invoke(this, EventArgs.Empty);
            });

            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                dispatcher.Post(() =>
                {
                    CurrentPrompt = null;
                    PromptChanged?.Invoke(this, EventArgs.Empty);
                });
            }
        }
        finally
        {
            _dialogGate.Release();
        }
    }
}
