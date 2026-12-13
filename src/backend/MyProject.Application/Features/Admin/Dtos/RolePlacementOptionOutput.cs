namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// One place a role could be moved to, as the placement read model reports it.
/// </summary>
/// <param name="AnchorRoleId">
/// The role the place is relative to, or <c>null</c> for <see cref="RolePlacement.NoAuthority"/> and
/// for the current place of a role that is alone on its level.
/// </param>
/// <param name="AnchorRoleName">The anchor role's name, or <c>null</c> when there is no anchor.</param>
/// <param name="Placement">Where the place is relative to the anchor.</param>
/// <param name="CanPlace">Whether the caller may move the role there.</param>
/// <param name="LockReason">The first reason the caller cannot move the role there, or <c>null</c> when they can.</param>
/// <param name="IsCurrent">Whether the role is already there.</param>
/// <param name="RespacedRoleCount">How many other roles the move would shift to make room.</param>
public record RolePlacementOptionOutput(
    Guid? AnchorRoleId,
    string? AnchorRoleName,
    RolePlacement Placement,
    bool CanPlace,
    RolePlacementLockReason? LockReason,
    bool IsCurrent,
    int RespacedRoleCount);
