using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Authentication.Dtos.Login;

/// <summary>
/// Response containing authentication tokens for API clients.
/// In cookie mode the tokens are set only in HttpOnly cookies and both token fields are empty strings;
/// web clients must still read requiresTwoFactor and challengeToken.
/// </summary>
public class AuthenticationResponse
{
    /// <summary>
    /// The JWT access token for Bearer authentication.
    /// Include this in the Authorization header as "Bearer {accessToken}" for subsequent API requests.
    /// An empty string when <c>requiresTwoFactor</c> is true or in cookie mode, where the token is
    /// set only as an HttpOnly cookie.
    /// </summary>
    public string AccessToken { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The refresh token for obtaining new access tokens.
    /// Use this with the /api/auth/refresh endpoint when the access token expires.
    /// An empty string when <c>requiresTwoFactor</c> is true or in cookie mode, where the token is
    /// set only as an HttpOnly cookie.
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
