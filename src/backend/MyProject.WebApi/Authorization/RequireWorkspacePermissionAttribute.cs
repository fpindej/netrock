using Microsoft.AspNetCore.Authorization;
using MyProject.Infrastructure.Tenancy;

namespace MyProject.WebApi.Authorization;

/// <summary>
/// Marks a workspace action as requiring a current grant in the routed workspace. Generates a policy
/// name of <c>"WorkspacePermission:{name}"</c>, resolved by <see cref="PermissionPolicyProvider"/> to a
/// <see cref="WorkspacePermissionRequirement"/>. Startup validation allows it only on workspace actions.
/// </summary>
/// <param name="permission">An exact workspace permission (e.g. <c>"roles.view"</c>).</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public class RequireWorkspacePermissionAttribute(string permission)
    : AuthorizeAttribute(WorkspacePermissionRequirement.PolicyPrefix + permission);
