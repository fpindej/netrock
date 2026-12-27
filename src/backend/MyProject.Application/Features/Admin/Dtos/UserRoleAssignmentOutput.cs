namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// What the caller may do with one user's roles and account, computed by the same rules the user
/// mutations enforce. Every permission it reflects is the caller's, resolved in the platform scope.
/// </summary>
/// <param name="Relation">
/// How the caller's rank compares with the user's. An open set: treat a value you do not know as
/// "the caller does not outrank the user".
/// </param>
/// <param name="CallerRank">
/// The highest rank among the caller's platform roles, or 0 without platform roles.
/// </param>
/// <param name="TargetRank">The highest rank among the user's platform roles, or 0 without platform roles.</param>
/// <param name="CallerHighestRoles">
/// The roles the caller holds at <paramref name="CallerRank"/>, sorted by name (ordinal). Several
/// when roles tie, none when the caller holds no roles.
/// </param>
/// <param name="TargetHighestRoles">
/// The roles the user holds at <paramref name="TargetRank"/>, sorted by name (ordinal). Several when
/// roles tie, none when the user holds no roles.
/// </param>
/// <param name="CanManage">
/// Whether the caller outranks the user and holds <c>platform.users.manage</c> (lock, unlock, delete, verify
/// email, send a password reset).
/// </param>
/// <param name="CanAssignRoles">Whether the caller outranks the user and holds <c>platform.users.assign_roles</c>.</param>
/// <param name="CanManageTwoFactor">Whether the caller outranks the user and holds <c>platform.users.manage_2fa</c>.</param>
/// <param name="CanViewAuditTrail">Whether the caller may read the user's audit trail: their own, or that of a user they outrank.</param>
/// <param name="CurrentRoles">
/// The roles the user holds, ordered by rank, highest first, then by name (ordinal).
/// </param>
/// <param name="AssignableRoles">
/// Every role the user does not hold, in the same order. Empty unless the caller holds
/// <c>platform.users.assign_roles</c>.
/// </param>
public record UserRoleAssignmentOutput(
    UserHierarchyRelation Relation,
    int CallerRank,
    int TargetRank,
    IReadOnlyList<RoleReferenceOutput> CallerHighestRoles,
    IReadOnlyList<RoleReferenceOutput> TargetHighestRoles,
    bool CanManage,
    bool CanAssignRoles,
    bool CanManageTwoFactor,
    bool CanViewAuditTrail,
    IReadOnlyList<AssignedRoleOutput> CurrentRoles,
    IReadOnlyList<AssignableRoleOutput> AssignableRoles
);
