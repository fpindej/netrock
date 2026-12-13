using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// One place a role could be moved to. Send its anchorRoleId and placement to
/// PUT /api/v1/admin/roles/{id}/position to move the role there.
/// </summary>
public class RolePlacementOptionResponse
{
    /// <summary>
    /// The role the place is relative to, or null for NoAuthority and for the current place of a role
    /// that is alone on its level.
    /// </summary>
    public Guid? AnchorRoleId { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The anchor role's name, or null when there is no anchor.
    /// </summary>
    public string? AnchorRoleName { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Where the place is relative to the anchor: Above, SameAs, Below or NoAuthority.
    /// </summary>
    public RolePlacement Placement { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may move the role here. Server-authoritative.
    /// </summary>
    public bool CanPlace { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Why the caller cannot move the role here, or null when canPlace is true. Checked in order:
    /// RolesManageNotHeld (the caller lacks roles.manage), SystemRoleFixed (a system or platform role
    /// never moves), RankAtOrAboveCaller (the role ranks at or above the caller), PermissionsNotHeld
    /// (the role grants a permission the caller does not hold), CurrentPosition (the role is already
    /// here), AtOrAboveCallerRank (the place is at or above the caller's own level), HoldersNotVerified
    /// (the place is above the role's current level, out of a tie included, and a user holding it has
    /// no verified email), NoRoom (no rank is free
    /// here and the roles around it cannot be spaced out). An open set: later versions may add
    /// values, so treat a value you do not know as locked.
    /// </summary>
    public RolePlacementLockReason? LockReason { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the role is already here.
    /// </summary>
    public bool IsCurrent { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// How many other roles the move would shift to make room (their order never changes); 0 unless
    /// canPlace is true.
    /// </summary>
    public int RespacedRoleCount { [UsedImplicitly] get; [UsedImplicitly] init; }
}
