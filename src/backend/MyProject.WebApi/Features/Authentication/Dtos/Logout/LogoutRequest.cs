using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Authentication.Dtos.Logout;

/// <summary>
/// Request to log out. The body is optional: it is needed only by mobile/API clients whose access token expired.
/// </summary>
public class LogoutRequest
{
    /// <summary>
    /// The current refresh token. Used only when the request carries no valid access token. Web clients can omit it
    /// (will fall back to cookie).
    /// </summary>
    public string? RefreshToken { [UsedImplicitly] get; [UsedImplicitly] init; }
}
