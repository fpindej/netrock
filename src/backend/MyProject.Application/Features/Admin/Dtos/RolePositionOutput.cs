namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// The outcome of moving a role.
/// </summary>
/// <param name="Rank">The role's rank after the move.</param>
/// <param name="RespacedRoleIds">The other roles whose rank was shifted to make room, ordered by id.</param>
public record RolePositionOutput(int Rank, IReadOnlyList<Guid> RespacedRoleIds);
