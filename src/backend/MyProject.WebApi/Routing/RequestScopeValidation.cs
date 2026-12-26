using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing.Patterns;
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

    /// <summary>Checks an operation against its effective authorization metadata and route.</summary>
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
        var valid = scope == RequestScopeKind.Workspace
            ? IsValidWorkspace(endpoint, authorization, authenticated)
            : !UsesWorkspaceRoute(endpoint) && !UsesWorkspaceAuthorization(endpoint, authorization)
              && permissions.All(AppPermissions.All.Contains) && scope switch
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

    /// <summary>
    /// A workspace action sits under the canonical workspace route and authenticates with the default
    /// scheme. It may be membership-only (plain authorization) or require exact workspace permissions.
    /// Roles, schemes, global permission and other policies, and requirements outside the attributes
    /// would bring in authority that the workspace grants do not decide.
    /// </summary>
    private static bool IsValidWorkspace(Endpoint endpoint, IReadOnlyList<IAuthorizeData> authorization, bool authenticated) =>
        endpoint is RouteEndpoint route && HasWorkspaceRoute(route.RoutePattern)
        && authenticated && !HasCompetingBinding(endpoint)
        && endpoint.Metadata.GetMetadata<AuthorizationPolicy>() is null
        && endpoint.Metadata.GetMetadata<IAuthorizationRequirementData>() is null
        && authorization.All(a => a.Roles is null && a.AuthenticationSchemes is null
            && (a.Policy is null || (a.Policy.StartsWith(WorkspacePermissionRequirement.PolicyPrefix, StringComparison.Ordinal)
                && WorkspacePermissionRequirement.IsGrantable(a.Policy[WorkspacePermissionRequirement.PolicyPrefix.Length..]))));

    /// <summary>Reserve workspace selector names on MVC actions and their top-level input models.</summary>
    private static bool HasCompetingBinding(Endpoint endpoint)
    {
        if (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action)
        {
            return false;
        }

        foreach (var input in action.Parameters.Concat(action.BoundProperties))
        {
            var source = input.BindingInfo?.BindingSource;
            if (source == BindingSource.Services)
            {
                continue;
            }

            var name = input.BindingInfo?.BinderModelName ?? input.Name;
            if (IsSelector(input.Name) || IsSelector(name))
            {
                if (source != BindingSource.Path || !string.Equals(name, WorkspaceRoute.ParameterName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (input.ParameterType.GetProperties(BindingFlags.Instance | BindingFlags.Public).Any(property =>
                    IsSelector(property.Name)
                    || property.GetCustomAttribute<JsonPropertyNameAttribute>() is { } json && IsSelector(json.Name)
                    || property.GetCustomAttributes().OfType<IModelNameProvider>().Any(a => a.Name is { } alias && IsSelector(alias))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Exactly <c>api/v1/t/{tenantId:workspaceId}</c> first, and no competing selector parameter.</summary>
    private static bool HasWorkspaceRoute(RoutePattern pattern)
    {
        var segments = pattern.PathSegments;
        if (segments.Count <= WorkspaceRoute.PrefixSegments.Count)
        {
            return false;
        }

        for (var i = 0; i < WorkspaceRoute.PrefixSegments.Count; i++)
        {
            if (segments[i].Parts is not [RoutePatternLiteralPart literal]
                || !string.Equals(literal.Content, WorkspaceRoute.PrefixSegments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return segments[WorkspaceRoute.PrefixSegments.Count].Parts is [RoutePatternParameterPart parameter]
            && parameter is { Name: WorkspaceRoute.ParameterName, IsOptional: false, IsCatchAll: false, Default: null }
            && parameter.ParameterPolicies is [{ Content: WorkspaceRoute.ConstraintName }]
            && pattern.Parameters.Count(p => IsSelector(p.Name)) == 1;
    }

    /// <summary>The reserved prefix or a selector-named parameter outside a workspace action.</summary>
    private static bool UsesWorkspaceRoute(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint { RoutePattern: var pattern })
        {
            return false;
        }

        var prefix = WorkspaceRoute.PrefixSegments.Count;
        var reserved = pattern.PathSegments.Count >= prefix && Enumerable.Range(0, prefix).All(i =>
            pattern.PathSegments[i].Parts is [RoutePatternLiteralPart literal]
            && string.Equals(literal.Content, WorkspaceRoute.PrefixSegments[i], StringComparison.OrdinalIgnoreCase));

        return reserved || pattern.Parameters.Any(p => IsSelector(p.Name));
    }

    /// <summary>A workspace requirement outside a workspace action, whichever metadata carries it.</summary>
    private static bool UsesWorkspaceAuthorization(Endpoint endpoint, IReadOnlyList<IAuthorizeData> authorization) =>
        authorization.Any(a => a.Policy?.StartsWith(WorkspacePermissionRequirement.PolicyPrefix, StringComparison.OrdinalIgnoreCase) == true)
        || endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>()
            .Any(p => p.Requirements.OfType<WorkspacePermissionRequirement>().Any())
        || endpoint.Metadata.GetOrderedMetadata<IAuthorizationRequirementData>()
            .Any(d => d.GetRequirements().OfType<WorkspacePermissionRequirement>().Any());

    private static bool IsSelector(string name) =>
        WorkspaceRoute.SelectorNames.Contains(name, StringComparer.OrdinalIgnoreCase);
}
