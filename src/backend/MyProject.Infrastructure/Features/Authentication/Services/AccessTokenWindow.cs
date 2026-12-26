namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// The validity window of one access token: written to its <c>nbf</c> and <c>exp</c> claims and, for a persistent
/// session, to the access cookie's expiry. <see cref="TryCreate"/> is the single place the expiry is calculated.
/// </summary>
internal readonly struct AccessTokenWindow
{
    private AccessTokenWindow(DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    /// <summary>The issuance instant, written as <c>nbf</c>.</summary>
    public DateTimeOffset IssuedAt { get; }

    /// <summary>The capped, whole-second expiry written as <c>exp</c>.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>
    /// Resolves the window of an access token issued at <paramref name="utcNow"/> for a refresh family that ends at
    /// <paramref name="familyExpiresAt"/>. The expiry is the earlier of the configured lifetime and the family's
    /// absolute deadline, rounded down to the whole second a JWT <c>exp</c> can carry, so the token never outlives
    /// the family that issued it.
    /// </summary>
    /// <param name="utcNow">The issuance instant.</param>
    /// <param name="lifetime">The configured access token lifetime.</param>
    /// <param name="familyExpiresAt">The absolute deadline of the refresh family (<c>RefreshToken.ExpiredAt</c>, UTC).</param>
    /// <returns>
    /// The window, or <c>null</c> when the family is at or effectively past its deadline: the rounded expiry would
    /// not fall after the issuance second, so no usable token can be issued and the refresh must be rejected as expired.
    /// </returns>
    public static AccessTokenWindow? TryCreate(DateTimeOffset utcNow, TimeSpan lifetime, DateTime familyExpiresAt)
    {
        var deadline = new DateTimeOffset(familyExpiresAt, TimeSpan.Zero);
        var expiresAtSeconds = Math.Min((utcNow + lifetime).ToUnixTimeSeconds(), deadline.ToUnixTimeSeconds());

        return expiresAtSeconds > utcNow.ToUnixTimeSeconds()
            ? new AccessTokenWindow(utcNow, DateTimeOffset.FromUnixTimeSeconds(expiresAtSeconds))
            : null;
    }
}
