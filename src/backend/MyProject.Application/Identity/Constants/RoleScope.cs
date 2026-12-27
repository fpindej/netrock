namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Scope used to classify Identity roles and permission categories.
/// Workspace admission separately checks membership and an explicit allowlist of grants.
/// <para>
/// Roles carry a scope (see <see cref="RoleDefinition.Scope"/>) and every permission category
/// declares one through <see cref="PermissionScopeAttribute"/>. Platform-scope permissions are only
/// effective on platform-scope roles, and only a platform-scope role can grant all permissions.
/// </para>
/// <para>
/// <see cref="Tenant"/> is deliberately the default value <c>0</c>, so a scope that was never set is
/// the narrower one, and every check treats any value other than <see cref="Platform"/> as tenant
/// scope, failing closed. Roles store the scope as the value's name, and startup refuses to run
/// while a stored role holds anything but exactly one of the two names.
/// </para>
/// </summary>
public enum RoleScope
{
    /// <summary>Legacy Identity roles and tenant permissions. Only reviewed grants apply in a workspace.</summary>
    Tenant = 0,

    /// <summary>Installation-wide administration by the operator or a delegated platform role.</summary>
    Platform = 1
}
