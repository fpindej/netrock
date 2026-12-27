namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// Current operator-imposed account lock. Its identifier is the permanent audit receipt for this incident.
/// Automatic failed-login throttling never creates a row.
/// </summary>
internal sealed class AdministrativeLock
{
    /// <summary>The locked account.</summary>
    public required Guid UserId { get; init; }

    /// <summary>The audit event that most recently locked this account.</summary>
    public required Guid LockId { get; set; }
}
