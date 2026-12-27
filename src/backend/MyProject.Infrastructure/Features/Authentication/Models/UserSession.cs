namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// One sign-in, keyed by the session ID that its refresh token family and access tokens (<c>sid</c>) carry.
/// Saved with the first refresh token. Access and refresh require the matching live record.
/// Legacy families without a record require a new sign-in.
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
    /// When the sign-in that issued the session last verified the user's own credentials interactively (UTC), or
    /// <c>null</c> when it supplied no such proof. Only a local password sign-in without two-factor authentication
    /// (the password check) and a completed local two-factor sign-in (the authenticator or recovery code check) set it.
    /// External sign-ins and sessions saved before the column existed have none. Written once at issuance, never by a
    /// refresh, stored at PostgreSQL microsecond precision and never later than <see cref="CreatedAt"/>.
    /// </summary>
    public DateTime? VerifiedSignInAt { get; init; }

    /// <summary>Operator recovery and ownership decisions require a local proof less than 15 minutes old.</summary>
    internal static bool IsRecentProof(DateTime? verifiedAt, DateTimeOffset now) =>
        verifiedAt is { } proof && proof <= now.UtcDateTime && now.UtcDateTime - proof < TimeSpan.FromMinutes(15);

    /// <summary>
    /// When an account-wide revocation first marked the session (UTC), or <c>null</c> when nothing has recorded one.
    /// Later revocations keep the first value.
    /// </summary>
    public DateTime? RevokedAt { get; set; }
}
