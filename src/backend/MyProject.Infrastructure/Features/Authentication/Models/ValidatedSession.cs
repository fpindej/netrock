namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// The account, session and security stamp hash of the current request's access token, stored as an
/// <see cref="Microsoft.AspNetCore.Http.HttpContext"/> feature only after JWT session validation accepted them.
/// Absent for every other authentication scheme, so consumers fail closed without it.
/// </summary>
/// <param name="UserId">The authenticated account.</param>
/// <param name="SessionId">The <see cref="UserSession"/> the token is bound to (<c>sid</c>).</param>
/// <param name="SecurityStampHash">The token's security stamp claim, the SHA-256 hash of the stamp it was issued with.</param>
internal sealed record ValidatedSession(Guid UserId, Guid SessionId, string SecurityStampHash);
