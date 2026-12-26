using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>Keeps global authority out of workspace requests.</summary>
public static class WorkspaceRequest
{
    /// <summary>
    /// Whether global permission checks must deny for this request: its endpoint is declared
    /// <see cref="RequestScopeKind.Workspace"/> or its unit of work runs in a workspace scope.
    /// Workspace actions are authorized only by <see cref="WorkspacePermissionRequirement"/>.
    /// </summary>
    /// <param name="context">The current request, or null outside a request.</param>
    /// <returns><c>true</c> when a global permission must not be granted.</returns>
    public static bool ExcludesGlobalPermissions(HttpContext? context)
    {
        if (context is null)
        {
            return false;
        }

        if (context.GetEndpoint()?.Metadata.GetOrderedMetadata<RequestScopeAttribute>()
                .Any(scope => scope.Kind == RequestScopeKind.Workspace) == true)
        {
            return true;
        }

        return context.RequestServices?.GetService<ITenantContext>()?.Current.Kind == TenantScopeKind.Tenant;
    }
}
