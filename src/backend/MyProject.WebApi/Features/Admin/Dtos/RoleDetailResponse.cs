using JetBrains.Annotations;
using MyProject.Application.Identity.Constants;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// Detailed role response including permissions and user count.
/// </summary>
public class RoleDetailResponse
{
    /// <summary>
    /// The unique identifier of the role.
    /// </summary>
    public Guid Id { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The name of the role.
    /// </summary>
    public string Name { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// An optional description of the role's purpose.
    /// </summary>
    public string? Description { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether this is a system-defined role that cannot be deleted or renamed.
    /// </summary>
    public bool IsSystem { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The permissions this role effectively grants. Platform permissions stored on a tenant role
    /// and unknown values are left out, so saving this list back removes them.
    /// </summary>
    public IReadOnlyList<string> Permissions { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// The number of users assigned to this role.
    /// </summary>
    public int UserCount { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The hierarchy rank. Higher rank means more authority; custom roles have rank 0.
    /// </summary>
    public int Rank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The authority scope of the role: Tenant for tenant administration (Admin, User and every
    /// custom role) or Platform for platform operation (built-in system roles only). Permissions of
    /// a Platform permission group can only be granted to a Platform role.
    /// </summary>
    public RoleScope Scope { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the role implicitly grants every permission. Only a Platform role can; always false
    /// for a Tenant role.
    /// </summary>
    public bool GrantsAllPermissions { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may rename, delete or change the permissions of this role: they hold the
    /// roles.manage permission, their hierarchy rank is strictly above the role's rank, and they hold
    /// every permission the role grants. System-role and platform-operator protections still apply on
    /// top, and a role with assigned users cannot be deleted (see userCount). Server-authoritative.
    /// </summary>
    public bool CanManage { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may edit this role's description. Requires the roles.manage permission, and
    /// then either canManage or the caller holding the role themselves. Server-authoritative.
    /// </summary>
    public bool CanEditDescription { [UsedImplicitly] get; [UsedImplicitly] init; }
}
