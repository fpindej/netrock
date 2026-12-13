using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// The outcome of moving a role.
/// </summary>
public class RolePositionResponse
{
    /// <summary>
    /// The role's rank after the move. It can equal the previous rank: when the role was already at
    /// the place (respacedRoleIds is then empty), or when making room only shifted other roles, such as
    /// lowering a tied partner to put the role on a new level above it.
    /// </summary>
    public int Rank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The other roles whose rank was shifted to make room, ordered by id. Their order relative to
    /// each other and to every other role is unchanged.
    /// </summary>
    public IReadOnlyList<Guid> RespacedRoleIds { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
