using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Tenancy;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Rebuilds the principal of a signed access token after its session has been validated, before
/// authorization. The token is trusted only for the account and session it identifies: every other claim,
/// including role, permission and wildcard claims from tokens issued before this contract, is dropped. Authority
/// is then restored from the database for the endpoint's declared <see cref="RequestScopeAttribute"/>, which is
/// trusted routing metadata, never a token claim or request input.
/// <list type="bullet">
///   <item><see cref="RequestScopeKind.Legacy"/>: the user's full single-installation roles and permissions,
///   including the operator wildcard, until the legacy routes are removed at workspace activation.</item>
///   <item><see cref="RequestScopeKind.Platform"/>: platform-scope roles and platform-scope permissions only,
///   with an operator role expanded by name instead of the wildcard.</item>
///   <item>Every other scope, an unmatched route, and missing, duplicate or unknown classifications: no role or
///   permission claim and no database read. Workspace grants come from workspace admission alone.</item>
/// </list>
/// </summary>
internal static class RequestAuthority
{
    /// <summary>
    /// Replaces the validated principal with one that carries only the identity claims below and the authority
    /// restored for the current endpoint.
    /// </summary>
    /// <param name="context">The current request, routed before authentication.</param>
    /// <param name="principal">The principal whose signed token and session were validated.</param>
    /// <param name="userId">The validated account.</param>
    /// <param name="securityStampClaimType">The configured security stamp claim type, kept for later checks.</param>
    /// <returns>The principal to authorize the request with.</returns>
    internal static async Task<ClaimsPrincipal> RestoreAsync(HttpContext context, ClaimsPrincipal principal, Guid userId,
        string securityStampClaimType)
    {
        var source = principal.Identity as ClaimsIdentity;
        var kept = principal.Claims.Where(claim => IsIdentityClaim(claim.Type, securityStampClaimType));
        var identity = new ClaimsIdentity(kept, source?.AuthenticationType,
            source?.NameClaimType ?? ClaimsIdentity.DefaultNameClaimType, ClaimTypes.Role);

        var authority = ScopeOf(context.GetEndpoint()) switch
        {
            RequestScopeKind.Legacy => await Resolver(context)
                .ResolveAsync(userId, TenantScope.SingleTenant, context.RequestAborted),
            RequestScopeKind.Platform => await Resolver(context)
                .ResolvePlatformAsync(userId, context.RequestAborted),
            _ => UserAuthority.Empty
        };

        identity.AddClaims(authority.RoleNames.Select(role => new Claim(ClaimTypes.Role, role)));
        identity.AddClaims(authority.Permissions.Select(permission => new Claim(AppPermissions.ClaimType, permission)));
        return new ClaimsPrincipal(identity);
    }

    /// <summary>
    /// The only token claims a request keeps, by exact type after inbound mapping: the account, its display
    /// identity, the token and session identifiers and the stamp hash. Any other type, including case variants,
    /// is dropped, so an unknown or legacy authority claim cannot survive.
    /// </summary>
    private static bool IsIdentityClaim(string type, string securityStampClaimType) =>
        type is ClaimTypes.NameIdentifier or ClaimTypes.Name or ClaimTypes.Email
            or JwtRegisteredClaimNames.Jti or JwtRegisteredClaimNames.Sid
        || string.Equals(type, securityStampClaimType, StringComparison.Ordinal);

    /// <summary>Reads exactly one defined classification. Anything else restores no authority.</summary>
    private static RequestScopeKind? ScopeOf(Endpoint? endpoint) =>
        endpoint?.Metadata.GetOrderedMetadata<RequestScopeAttribute>() is [var scope] && Enum.IsDefined(scope.Kind)
            ? scope.Kind
            : null;

    private static IRoleAuthorityResolver Resolver(HttpContext context) =>
        context.RequestServices.GetRequiredService<IRoleAuthorityResolver>();
}
