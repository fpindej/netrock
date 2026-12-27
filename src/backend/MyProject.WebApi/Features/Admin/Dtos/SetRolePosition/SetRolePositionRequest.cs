using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;

namespace MyProject.WebApi.Features.Admin.Dtos.SetRolePosition;

/// <summary>
/// Request to move a role relative to another role. The server picks the rank.
/// </summary>
public class SetRolePositionRequest
{
    /// <summary>
    /// The role to place this role relative to: another platform role. Required for Above, SameAs and
    /// Below; must be null for NoAuthority.
    /// </summary>
    public Guid? AnchorRoleId { get; [UsedImplicitly] init; }

    /// <summary>
    /// Where to place the role: Above (a new level directly above the anchor's level), SameAs (the
    /// anchor's level, so neither role outranks the other), Below (a new level directly below the
    /// anchor's level) or NoAuthority (rank 0, outranking no one).
    /// </summary>
    public required RolePlacement Placement { get; [UsedImplicitly] init; }
}
