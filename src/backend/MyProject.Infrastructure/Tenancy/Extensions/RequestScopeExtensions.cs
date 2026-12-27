using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Extensions;

/// <summary>Resolves the request boundary between authentication and authorization.</summary>
public static class RequestScopeExtensions
{
    /// <param name="app">The application pipeline after authentication.</param>
    extension(IApplicationBuilder app)
    {
        /// <summary>
        /// Only authenticated legacy operations can enter the single-installation scope, and only an
        /// authenticated active member can enter a workspace scope. Anonymous requests continue to
        /// authorization for its usual challenge. Leave the framework's unmatched requests and
        /// synthetic method rejections to the routing pipeline.
        /// </summary>
        public IApplicationBuilder UseRequestScope() =>
            app.Use(async (context, next) =>
            {
                RequestScopeKind? kind = context.GetEndpoint() is RouteEndpoint endpoint
                    ? RequestScopeAttribute.Require(endpoint)
                    : null;
                if (context.User.Identity?.IsAuthenticated == true)
                {
                    if (kind == RequestScopeKind.Platform)
                    {
                        ScopeSetter(context).SetScope(TenantScope.Platform);
                    }
                    else if (kind == RequestScopeKind.Account)
                    {
                        ScopeSetter(context).SetScope(TenantScope.Account);
                    }
                    else if (kind == RequestScopeKind.Legacy)
                    {
                        ScopeSetter(context).SetScope(TenantScope.SingleTenant);
                    }
                    else if (kind == RequestScopeKind.Workspace && await AdmitWorkspaceAsync(context) is { } status)
                    {
                        // An empty body lets the status code pages write the same problem as an unknown route.
                        context.Response.StatusCode = status;
                        return;
                    }
                }

                await next(context);
            });
    }

    /// <summary>
    /// Enters the route's workspace for an active member. Every denial reads alike: a missing, pending
    /// or suspended workspace, a suspended or absent membership and a malformed ID all yield 404,
    /// so the response never reveals which workspaces exist. The middleware does not log the denial reason.
    /// </summary>
    /// <returns>Null when admitted, otherwise the status to return.</returns>
    private static async Task<int?> AdmitWorkspaceAsync(HttpContext context)
    {
        var request = context.Request;
        if (WorkspaceRoute.HasCompetingSelector(request))
        {
            return StatusCodes.Status400BadRequest;
        }

        if (!WorkspaceRoute.TryParse(context.GetRouteValue(WorkspaceRoute.ParameterName) as string, out var tenantId)
            || !Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return StatusCodes.Status404NotFound;
        }

        var scope = TenantScope.ForTenant(tenantId);
        var authority = await context.RequestServices.GetRequiredService<MyProjectDbContext>()
            .ReadWorkspaceAuthorityAsync(userId, scope, context.RequestAborted);
        if (authority is null)
        {
            return StatusCodes.Status404NotFound;
        }

        ScopeSetter(context).SetScope(scope);
        context.RequestServices.GetRequiredService<WorkspaceAdmission>().Bind(authority);
        return null;
    }

    private static ITenantScopeSetter ScopeSetter(HttpContext context) =>
        context.RequestServices.GetRequiredService<ITenantContext>() as ITenantScopeSetter
        ?? throw new InvalidOperationException("The registered ITenantContext cannot enter the request scope.");
}
