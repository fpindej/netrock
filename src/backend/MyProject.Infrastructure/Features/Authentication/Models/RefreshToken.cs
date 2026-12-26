namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// Represents a refresh token stored in the database for JWT token rotation.
/// Tokens are SHA-256 hashed before storage.
/// </summary>
public class RefreshToken
{
    /// <summary>
    /// Gets or sets the unique identifier.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Identifies one sign-in across rotation and grace-period siblings. Legacy tokens with a null ID
    /// or no matching session record cannot be refreshed.
    /// </summary>
    public Guid? SessionId { get; set; }

    /// <summary>
    /// Gets or sets the SHA-256 hash of the refresh token value.
    /// </summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the UTC timestamp when the token was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when the token expires.
    /// </summary>
    public DateTime ExpiredAt { get; set; }

    /// <summary>
    /// Gets or sets whether the token has been consumed in a refresh operation.
    /// Configured as an optimistic concurrency token so that exactly one concurrent
    /// refresh can win the <c>false</c> to <c>true</c> transition.
    /// </summary>
    public bool IsUsed { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when the token was consumed in a refresh operation,
    /// or <c>null</c> if it has not been used. Written once when the token is claimed and never
    /// updated afterwards, so the reuse grace window cannot slide forward.
    /// </summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>
    /// Gets or sets how many sibling tokens have been issued from this (already used) token within its reuse
    /// grace period. Configured as an optimistic concurrency token so that sibling issuance and revocation of
    /// the same parent cannot interleave without one of them noticing.
    /// </summary>
    public int ReissueCount { get; set; }

    /// <summary>
    /// Gets or sets whether the token has been revoked (e.g., on logout or reuse detection).
    /// Configured as an optimistic concurrency token so that a refresh cannot claim a token
    /// that was revoked between being read and being marked as used.
    /// </summary>
    public bool IsInvalidated { get; set; }

    /// <summary>
    /// Gets or sets whether the session should persist across browser restarts.
    /// When true, cookies are set with an explicit expiry; when false, session cookies are used.
    /// </summary>
    public bool IsPersistent { get; set; }

    /// <summary>
    /// Gets or sets the ID of the user who owns this token.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the navigation property to the owning user.
    /// </summary>
    public ApplicationUser? User { get; set; }
}
