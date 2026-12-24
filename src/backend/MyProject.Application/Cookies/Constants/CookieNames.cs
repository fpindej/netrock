namespace MyProject.Application.Cookies.Constants;

/// <summary>
/// Cookie names used for JWT authentication tokens and the external login flow.
/// <para>
/// Uses the <c>__Secure-</c> prefix which requires the <c>Secure</c> attribute, or the stricter
/// <c>__Host-</c> prefix which additionally requires <c>Path=/</c> and forbids <c>Domain</c>.
/// Defined in the Application layer so both WebApi (controllers) and Infrastructure
/// (services, JWT middleware) can reference them without cross-assembly leakage.
/// </para>
/// </summary>
public static class CookieNames
{
    /// <summary>
    /// Cookie name for the JWT access token.
    /// </summary>
    public const string AccessToken = "__Secure-ACCESS-TOKEN";

    /// <summary>
    /// Cookie name for the refresh token.
    /// </summary>
    public const string RefreshToken = "__Secure-REFRESH-TOKEN";

    /// <summary>
    /// Cookie name binding a pending external login to the browser that started it.
    /// Holds the SHA-256 hash of the OAuth state token. The <c>__Host-</c> prefix stops a
    /// sibling subdomain from planting the cookie.
    /// </summary>
    public const string ExternalAuthState = "__Host-OAUTH-STATE";
}
