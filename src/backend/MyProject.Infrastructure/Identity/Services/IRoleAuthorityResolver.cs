using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Resolves a user's platform authority from their Identity roles. Workspace authority is resolved
/// independently from workspace memberships and never passes through here.
/// <para>
/// Roles are always matched to assignments by role id, never by role name, so a role that
/// shares a (normalized) name with another role can never contribute claims the user was
/// not assigned. That property is what makes per-tenant roles with colliding names safe later.
/// </para>
/// </summary>
internal interface IRoleAuthorityResolver
{
    /// <summary>
    /// Resolves only the user's platform authority: the roles whose scope is <see cref="RoleScope.Platform"/>
    /// and, of their effective grants, only platform-scope permissions. A platform-operator role yields every
    /// platform-scope permission by name, never the wildcard. Tenant-scope roles contribute nothing.
    /// </summary>
    /// <param name="userId">The user whose platform authority to resolve.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The user's platform authority, or <see cref="UserAuthority.Empty"/> when they hold no platform role.</returns>
    Task<UserAuthority> ResolvePlatformAsync(Guid userId, CancellationToken cancellationToken = default);
}
