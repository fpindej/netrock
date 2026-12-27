namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// The most recent administrative lock of an account. Retained after unlock so previously
/// accepted ownership cannot be restored by an account operation. Contains no workspace data.
/// </summary>
internal sealed class OwnershipRevocation
{
    /// <summary>The affected account.</summary>
    public required Guid UserId { get; init; }

    /// <summary>Permanent receipt of the incident which invalidated prior ownership.</summary>
    public required Guid LockId { get; set; }
}
