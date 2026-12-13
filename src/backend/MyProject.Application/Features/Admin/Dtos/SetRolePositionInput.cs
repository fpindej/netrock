namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Input for moving a role relative to another role.
/// </summary>
/// <param name="AnchorRoleId">The role to place it relative to; <c>null</c> only for <see cref="RolePlacement.NoAuthority"/>.</param>
/// <param name="Placement">Where to place the role relative to the anchor.</param>
public record SetRolePositionInput(Guid? AnchorRoleId, RolePlacement Placement);
