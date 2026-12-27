namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Input for creating a new custom role.
/// </summary>
/// <param name="Name">The role name.</param>
/// <param name="Description">An optional description of the role's purpose.</param>
/// <param name="Rank">
/// The hierarchy rank of the new role: <c>0</c> (no hierarchy authority) or a rank strictly below
/// the caller's own rank and below every built-in platform role's rank.
/// </param>
public record CreateRoleInput(string Name, string? Description, int Rank);
