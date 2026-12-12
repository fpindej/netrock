using JetBrains.Annotations;
using MyProject.Application.Identity.Constants;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// Represents a role with its associated user count.
/// </summary>
public class AdminRoleResponse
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
    /// The number of users assigned to this role.
    /// </summary>
    public int UserCount { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The permissions this role effectively grants. Platform permissions stored on a tenant role
    /// and unknown values are left out.
    /// </summary>
    public IReadOnlyList<string> Permissions { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// The hierarchy rank. Higher rank means more authority. Built-in roles: User 100, Admin 200, Superuser 300; custom roles default to 0 and may be ranked below the platform roles.
    /// </summary>
    public int Rank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The authority scope of the role: Tenant for tenant administration (Admin, User and every
    /// custom role) or Platform for platform operation (built-in system roles only).
    /// </summary>
    public RoleScope Scope { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the role implicitly grants every permission. Only a Platform role can; always false
    /// for a Tenant role.
    /// </summary>
    public bool GrantsAllPermissions { [UsedImplicitly] get; [UsedImplicitly] init; }
}
