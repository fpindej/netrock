using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Internal provider interface for generating authentication tokens.
/// <para>
/// This interface is internal to the Infrastructure layer - it is consumed only by
/// <see cref="TokenSessionService"/> and implemented by <see cref="JwtTokenProvider"/>.
/// </para>
/// </summary>
internal interface ITokenProvider
{
    /// <summary>
    /// Generates an access token for the specified user.
    /// </summary>
    /// <param name="user">The user for whom to generate the access token.</param>
    /// <param name="sessionId">Stable refresh family ID, null only for a legacy family.</param>
    /// <param name="window">The token's <c>nbf</c> and <c>exp</c>, resolved by <see cref="AccessTokenWindow.TryCreate"/>.</param>
    /// <returns>A string representing the generated access token.</returns>
    Task<string> GenerateAccessToken(ApplicationUser user, Guid? sessionId, AccessTokenWindow window);

    /// <summary>
    /// Generates a refresh token.
    /// </summary>
    /// <returns>A string representing the generated refresh token.</returns>
    string GenerateRefreshToken();
}

