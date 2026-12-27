using MyProject.Application.Identity.Constants;

namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// A role a user does not hold, with whether the caller may assign it to them.
/// </summary>
/// <param name="Id">The role's unique identifier.</param>
/// <param name="Name">The role name.</param>
/// <param name="Rank">The role's hierarchy rank.</param>
/// <param name="Scope">The role's authority scope.</param>
/// <param name="IsSystem">Whether this is a system-defined role.</param>
/// <param name="CanAssign">Whether the caller may assign the role to the user.</param>
/// <param name="LockReason">
/// Why the caller cannot assign the role, or <c>null</c> when <paramref name="CanAssign"/> is true.
/// An open set: treat a value you do not know as locked.
/// </param>
/// <param name="MissingPermissions">
/// The permissions the role grants that the caller does not hold, without the wildcard. Empty unless
/// <paramref name="LockReason"/> is <see cref="RoleAssignmentLockReason.PermissionsNotHeld"/> and the
/// caller holds <c>platform.roles.view</c>; empty with that reason otherwise, or when the role grants all
/// permissions.
/// </param>
public record AssignableRoleOutput(
    Guid Id,
    string Name,
    int Rank,
    RoleScope Scope,
    bool IsSystem,
    bool CanAssign,
    RoleAssignmentLockReason? LockReason,
    IReadOnlyList<string> MissingPermissions
);
