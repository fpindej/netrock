using Microsoft.AspNetCore.Authorization;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;

namespace MyProject.WebApi.Routing;

/// <summary>Check the actual routed actions, including inherited authorization and endpoint conventions.</summary>
internal static class RequestScopeValidation
{
    public static void ValidateRequestScopes(this IEndpointRouteBuilder routes)
    {
        foreach (var endpoint in routes.DataSources.SelectMany(source => source.Endpoints))
        {
            Validate(endpoint);
        }
    }

    internal static void Validate(Endpoint endpoint)
    {
        var scope = RequestScopeAttribute.Require(endpoint);
        var authorization = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
        var permissions = authorization.Select(a => a.Policy)
            .OfType<string>()
            .Where(p => p.StartsWith(PermissionPolicyProvider.Prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p => AppPermissions.GetScope(p[PermissionPolicyProvider.Prefix.Length..].ToLowerInvariant()))
            .ToList();
        var authenticated = authorization.Count > 0 && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null;
        var valid = scope switch
        {
            RequestScopeKind.Public => authorization.Count == 0,
            RequestScopeKind.Account => authenticated && permissions.Count == 0,
            RequestScopeKind.Platform => authenticated && permissions.Count > 0
                && permissions.All(p => p == RoleScope.Platform),
            RequestScopeKind.Legacy => authenticated,
            _ => false
        };

        if (!valid)
        {
            throw new InvalidOperationException(
                $"Endpoint '{endpoint.DisplayName}' has authorization inconsistent with its {scope} request scope.");
        }
    }
}
