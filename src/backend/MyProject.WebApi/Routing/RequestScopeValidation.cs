using Microsoft.AspNetCore.Authorization;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;

namespace MyProject.WebApi.Routing;

/// <summary>Check the actual routed actions, including inherited authorization and endpoint conventions.</summary>
internal static class RequestScopeValidation
{
    /// <param name="routes">The registered endpoints, before database initialization.</param>
    extension(IEndpointRouteBuilder routes)
    {
        /// <summary>Stops startup if any mapped operation is missing a consistent classification.</summary>
        public void ValidateRequestScopes()
        {
            foreach (var endpoint in routes.DataSources.SelectMany(source => source.Endpoints))
            {
                Validate(endpoint);
            }
        }
    }

    /// <summary>Checks an operation against its effective authorization metadata.</summary>
    internal static void Validate(Endpoint endpoint)
    {
        var scope = RequestScopeAttribute.Require(endpoint);
        var authorization = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
        var permissions = authorization.Select(a => a.Policy)
            .OfType<string>()
            .Where(p => p.StartsWith(PermissionPolicyProvider.Prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[PermissionPolicyProvider.Prefix.Length..].ToLowerInvariant())
            .ToList();

        var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
        var authenticated = authorization.Count > 0 && !anonymous;
        var valid = permissions.All(AppPermissions.All.Contains) && scope switch
        {
            // Allow an explicit public action to opt out of plain [Authorize] on its controller.
            RequestScopeKind.Public => authorization.Count == 0 || (anonymous && authorization.All(a =>
                a.Policy is null && a.Roles is null && a.AuthenticationSchemes is null)),
            RequestScopeKind.Account => authenticated && permissions.Count == 0,
            RequestScopeKind.Platform => authenticated && permissions.Count > 0
                && permissions.All(p => AppPermissions.GetScope(p) == RoleScope.Platform),
            // Scheme-specific authorization may change the principal after scope resolution.
            RequestScopeKind.Legacy => authenticated && authorization.All(a => a.AuthenticationSchemes is null),
            _ => false
        };

        if (!valid)
        {
            throw new InvalidOperationException(
                $"Endpoint '{endpoint.DisplayName}' has authorization inconsistent with its {scope} request scope.");
        }
    }
}
