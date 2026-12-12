using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// The single seam that turns a user's role assignments into effective authority.
/// <para>
/// Roles are always matched to assignments by role id, never by role name, so a role that
/// shares a (normalized) name with another role can never contribute claims the user was
/// not assigned. That property is what makes per-tenant roles with colliding names safe later.
/// </para>
/// </summary>
internal interface IRoleAuthorityResolver
{
    /// <summary>
    /// Resolves the roles, hierarchy rank and permission set a user holds in the given scope.
    /// </summary>
    /// <param name="userId">The user whose authority to resolve.</param>
    /// <param name="scope">
    /// The tenant scope to resolve in. Only <see cref="TenantScopeKind.SingleTenant"/> and
    /// <see cref="TenantScopeKind.System"/> resolve roles; any other kind (including
    /// <see cref="TenantScopeKind.Unresolved"/> and, until tenant filtering exists,
    /// <see cref="TenantScopeKind.Tenant"/>) yields <see cref="UserAuthority.Empty"/>.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The user's effective authority in <paramref name="scope"/>.</returns>
    Task<UserAuthority> ResolveAsync(Guid userId, TenantScope scope, CancellationToken cancellationToken = default);
}
