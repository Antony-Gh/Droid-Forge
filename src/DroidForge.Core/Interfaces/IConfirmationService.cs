using DroidForge.Core.Models;

namespace DroidForge.Core.Interfaces;

/// <summary>Asks the user to explicitly confirm a risky operation.</summary>
public interface IConfirmationService
{
    /// <returns>True only when the user explicitly confirmed.</returns>
    Task<bool> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default);
}
