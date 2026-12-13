using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// What the caller may do with one user's roles and account, computed by the same rules the user
/// endpoints enforce. Server-authoritative: use these flags instead of re-deriving the rules.
/// </summary>
public class UserRoleAssignmentResponse
{
    /// <summary>
    /// How the caller's rank compares with the user's: Self (the user is the caller), CallerOutranks,
    /// SameRank or TargetOutranks. An open set: later versions may add values,
    /// so treat a value you do not know as the caller not outranking the user.
    /// </summary>
    public UserHierarchyRelation Relation { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The caller's hierarchy rank. Today this combines platform and tenant roles; a later
    /// multi-tenant version reports them separately.
    /// </summary>
    public int CallerRank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The user's hierarchy rank: the highest rank among the roles they hold, or 0 without roles.
    /// Combined the same way as callerRank.
    /// </summary>
    public int TargetRank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The roles the caller holds at callerRank, sorted by name. Several when roles tie, empty when
    /// the caller holds no roles.
    /// </summary>
    public IReadOnlyList<RoleReferenceResponse> CallerHighestRoles { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// The roles the user holds at targetRank, sorted by name. Several when roles tie, empty when the
    /// user holds no roles.
    /// </summary>
    public IReadOnlyList<RoleReferenceResponse> TargetHighestRoles { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// Whether the caller outranks the user and holds users.manage (lock, unlock, delete, verify
    /// email, send a password reset).
    /// </summary>
    public bool CanManage { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller outranks the user and holds users.assign_roles.
    /// </summary>
    public bool CanAssignRoles { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller outranks the user and holds users.manage_2fa.
    /// </summary>
    public bool CanManageTwoFactor { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may read the user's audit trail: their own, or that of a user they outrank.
    /// </summary>
    public bool CanViewAuditTrail { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The roles the user holds, ordered by rank, highest first, then by name (ordinal).
    /// </summary>
    public IReadOnlyList<AssignedRoleResponse> CurrentRoles { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// Every role the user does not hold, in the same order. Empty unless the caller holds
    /// users.assign_roles.
    /// </summary>
    public IReadOnlyList<AssignableRoleResponse> AssignableRoles { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
