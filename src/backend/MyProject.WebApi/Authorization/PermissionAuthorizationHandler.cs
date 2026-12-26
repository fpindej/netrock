using Microsoft.AspNetCore.Authorization;
using MyProject.Application.Identity;
using MyProject.Infrastructure.Tenancy;

namespace MyProject.WebApi.Authorization;

/// <summary>
/// Handles <see cref="PermissionRequirement"/> by delegating to
/// <see cref="PermissionEvaluator.HasPermission"/>: a uniform claims check where the
/// wildcard claim of platform-operator roles covers every permission. No role-name special cases.
/// Never succeeds in a workspace request, including imperative checks whose resource is not the request.
/// </summary>
/// <param name="httpContextAccessor">The current request, independent of the authorization resource.</param>
internal class PermissionAuthorizationHandler(IHttpContextAccessor httpContextAccessor)
    : AuthorizationHandler<PermissionRequirement>
{
    /// <inheritdoc />
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        PermissionRequirement requirement)
    {
        if (!WorkspaceRequest.ExcludesGlobalPermissions(httpContextAccessor.HttpContext)
            && PermissionEvaluator.HasPermission(context.User, requirement.Permission))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
