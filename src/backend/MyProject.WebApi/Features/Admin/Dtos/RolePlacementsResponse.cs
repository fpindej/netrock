using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// The places the caller could move a role to, top to bottom.
/// </summary>
public class RolePlacementsResponse
{
    /// <summary>
    /// The role the places are for.
    /// </summary>
    public Guid RoleId { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The role's current rank.
    /// </summary>
    public int CurrentRank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The places, highest first: Above the top level, then SameAs and Below each level, then
    /// NoAuthority. Rank 0 is offered only as NoAuthority. The role's current place is listed once,
    /// with isCurrent true: as SameAs another role of its level, as SameAs with a null anchor when the
    /// role is alone on its level, or as NoAuthority at rank 0. Empty for a platform role.
    /// </summary>
    public IReadOnlyList<RolePlacementOptionResponse> Options { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
