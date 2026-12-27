namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Input for updating an existing role's name, description and/or rank.
/// </summary>
/// <param name="Name">The new role name, or <c>null</c> to keep the current name.</param>
/// <param name="Description">The new description, or <c>null</c> to keep the current description.</param>
/// <param name="Rank">
/// The new hierarchy rank of a custom role, or <c>null</c> to keep the current rank. Must be at
/// least <c>0</c>, strictly below the caller's own rank and below every built-in platform role's rank.
/// </param>
public record UpdateRoleInput(string? Name, string? Description, int? Rank);
