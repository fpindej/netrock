using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Authentication.Dtos.Login;

/// <summary>
/// Response containing authentication tokens for API clients.
/// Web clients that use cookies can ignore the tokens, which are also set in HttpOnly cookies,
/// but must read requiresTwoFactor and challengeToken.
/// </summary>
public class AuthenticationResponse
{
    /// <summary>
    /// The JWT access token for Bearer authentication.
    /// Include this in the Authorization header as "Bearer {accessToken}" for subsequent API requests.
    /// An empty string when <c>requiresTwoFactor</c> is true.
    /// </summary>
    public string AccessToken { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The refresh token for obtaining new access tokens.
    /// Use this with the /api/auth/refresh endpoint when the access token expires.
    /// An empty string when <c>requiresTwoFactor</c> is true.
    /// </summary>
    public string RefreshToken { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// Whether two-factor authentication is required to complete the login. Only POST /api/auth/login
    /// returns true. When true, <c>accessToken</c> and <c>refreshToken</c> are empty strings,
    /// no authentication cookies are set even when useCookies is true, and the <c>challengeToken</c>
    /// completes the login with POST /api/auth/two-factor/login or /api/auth/two-factor/login/recovery.
    /// </summary>
    public bool RequiresTwoFactor { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The opaque challenge token for completing the 2FA login step.
    /// Null when <c>requiresTwoFactor</c> is false.
    /// </summary>
    public string? ChallengeToken { [UsedImplicitly] get; [UsedImplicitly] init; }
}
