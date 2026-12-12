namespace MyProject.Application.Identity.Constants;

/// <summary>
/// The authority scope of a role or a permission: whether it administers a tenant (users, roles)
/// or operates the platform as a whole (background jobs, OAuth provider configuration).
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
    /// <summary>
    /// Tenant administration (the default): user and role management. Custom roles are always
    /// tenant-scope.
    /// </summary>
    Tenant = 0,

    /// <summary>
    /// Platform operation: actions that change the platform as a whole rather than one tenant's
    /// data. Only built-in system roles can be platform-scope.
    /// </summary>
    Platform = 1
}
