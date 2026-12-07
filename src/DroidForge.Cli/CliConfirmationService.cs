using DroidForge.Core.Enums;
using DroidForge.Core.Interfaces;
using DroidForge.Core.Models;

namespace DroidForge.Cli;

/// <summary>
/// Non-interactive confirmation policy for headless CLI execution.
/// Preserves high-risk confirmation guardrails unless the caller explicitly passed <c>--yes</c>.
/// </summary>
public sealed class CliConfirmationService(bool autoApproveMutations) : IConfirmationService
{
    public bool AutoApproveMutations { get; set; } = autoApproveMutations;

    public Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Risk == RiskLevel.Low && !request.DataLossPossible)
        {
            return Task.FromResult(true);
        }

        return Task.FromResult(AutoApproveMutations);
    }
}
