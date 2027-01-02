using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Cli;

/// <summary>
/// Non-interactive confirmation policy for headless CLI execution.
/// Preserves high-risk confirmation guardrails unless the caller explicitly passed <c>--yes</c>,
/// and requires both <c>--yes</c> and <c>--confirm-destructive</c> for <see cref="RiskLevel.Critical"/>
/// operations where <see cref="ConfirmationRequest.DataLossPossible"/> is true.
/// </summary>
public sealed class CliConfirmationService(bool autoApproveMutations, bool allowDestructiveCritical = false) : IConfirmationService
{
    public bool AutoApproveMutations { get; set; } = autoApproveMutations;

    public bool AllowDestructiveCritical { get; set; } = allowDestructiveCritical;

    public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Risk == RiskLevel.Low && !request.DataLossPossible)
        {
            return Task.FromResult(true);
        }

        if (request.Risk == RiskLevel.Critical && request.DataLossPossible)
        {
            return Task.FromResult(AutoApproveMutations && AllowDestructiveCritical);
        }

        return Task.FromResult(AutoApproveMutations);
    }
}
