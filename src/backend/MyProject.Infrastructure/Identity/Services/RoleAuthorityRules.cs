using System.Linq.Expressions;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// The single definition of a platform-operator role: a <see cref="RoleScope.Platform"/> role that
/// grants all permissions. Every place that reads <see cref="ApplicationRole.GrantsAllPermissions"/>
/// as authority goes through this predicate: the wildcard synthesis in
/// <see cref="RoleAuthorityResolver"/> and <see cref="RolePermissionPolicy.EffectiveForAuthority"/>
/// (behind <c>RoleManagerExtensions.GetEffectivePermissionsAsync</c> and the role read models),
/// the lockout invariant in <see cref="PlatformOperatorGuard"/>, the fixed-permissions rule and role
/// authority in <c>RoleManagementService</c>, the reported <c>GrantsAllPermissions</c> of roles, and
/// the startup rule that operator definitions carry the highest rank
/// (<c>ApplicationBuilderExtensions.ValidateRoleDefinitions</c>).
/// <para>
/// Fail closed: a grants-all flag on a tenant-scope role grants nothing. Such a role never yields
/// the wildcard and never counts as an operator (startup also refuses to run while one exists).
/// </para>
/// <para>
/// The two forms below must agree; <c>RoleAuthorityRulesTests</c> pins them against each other on
/// every input.
/// </para>
/// </summary>
internal static class RoleAuthorityRules
{
    /// <summary>
    /// The predicate as an expression for EF Core queries over roles.
    /// </summary>
    public static Expression<Func<ApplicationRole, bool>> IsPlatformOperatorRoleExpression { get; } =
        role => role.Scope == RoleScope.Platform && role.GrantsAllPermissions;

    /// <summary>
    /// Whether a role with the given scope and grants-all flag is a platform-operator role.
    /// </summary>
    /// <param name="scope">The role's scope.</param>
    /// <param name="grantsAllPermissions">The role's grants-all flag.</param>
    /// <returns><c>true</c> only for a platform-scope role that grants all permissions.</returns>
    public static bool IsPlatformOperatorRole(RoleScope scope, bool grantsAllPermissions)
        => scope == RoleScope.Platform && grantsAllPermissions;
}
