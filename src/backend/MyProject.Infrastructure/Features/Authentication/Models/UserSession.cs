namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// One sign-in, keyed by the session ID that its refresh token family and access tokens (<c>sid</c>) carry.
/// Saved with the first refresh token. Account-wide revocations mark this record, but older
/// revocations and natural expiry do not. Authorization still uses tokens and the account stamp.
/// Legacy families can have no record.
/// </summary>
internal sealed class UserSession
{
    /// <summary>The session ID, equal to <see cref="RefreshToken.SessionId"/> of every token in the family.</summary>
    public required Guid Id { get; init; }

    /// <summary>The account that signed in.</summary>
    public required Guid UserId { get; init; }

    /// <summary>When the sign-in issued the session (UTC).</summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary>Absolute expiry (UTC), equal to the family's <see cref="RefreshToken.ExpiredAt"/>. Refresh never extends it.</summary>
    public required DateTime ExpiresAt { get; init; }

    /// <summary>Whether the sign-in asked to be remembered across browser restarts.</summary>
    public required bool IsPersistent { get; init; }

    /// <summary>
    /// When an account-wide revocation first marked the session (UTC), or <c>null</c> when nothing has recorded one.
    /// Later revocations keep the first value.
    /// </summary>
    public DateTime? RevokedAt { get; set; }
}
