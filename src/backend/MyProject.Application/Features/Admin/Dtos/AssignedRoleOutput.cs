using MyProject.Application.Identity.Constants;

namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// A role a user holds, with whether the caller may remove it. Removal has no permission-escalation
/// check, so unlike <see cref="AssignableRoleOutput"/> it carries no missing permissions.
/// </summary>
/// <param name="Id">The role's unique identifier.</param>
/// <param name="Name">The role name.</param>
/// <param name="Rank">The role's hierarchy rank.</param>
/// <param name="Scope">The role's authority scope.</param>
/// <param name="IsSystem">Whether this is a system-defined role.</param>
/// <param name="CanRemove">
/// Whether the caller may remove the role from the user. A removal can still fail when it would leave
/// no platform operator (<c>admin_last_role_holder</c>), which only the mutation can tell.
/// </param>
/// <param name="LockReason">
/// Why the caller cannot remove the role, or <c>null</c> when <paramref name="CanRemove"/> is true.
/// Never <see cref="RoleAssignmentLockReason.PermissionsNotHeld"/> or
/// <see cref="RoleAssignmentLockReason.EmailNotVerified"/>. An open set: treat a value you do not know
/// as locked.
/// </param>
public record AssignedRoleOutput(
    Guid Id,
    string Name,
    int Rank,
    RoleScope Scope,
    bool IsSystem,
    bool CanRemove,
    RoleAssignmentLockReason? LockReason
);
