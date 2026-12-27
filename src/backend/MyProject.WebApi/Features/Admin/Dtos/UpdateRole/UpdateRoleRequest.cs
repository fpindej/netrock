using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos.UpdateRole;

/// <summary>
/// Request to update an existing role's name, description and/or rank.
/// </summary>
public class UpdateRoleRequest
{
    /// <summary>
    /// The new role name, or <c>null</c> to keep the current name.
    /// </summary>
    public string? Name { get; [UsedImplicitly] init; }

    /// <summary>
    /// The new description, or <c>null</c> to keep the current description.
    /// </summary>
    public string? Description { get; [UsedImplicitly] init; }

    /// <summary>
    /// The new hierarchy rank, or <c>null</c> to keep the current rank. Only custom roles can be
    /// re-ranked; the new rank must be at least <c>0</c>, strictly below the caller's own rank and
    /// below every built-in platform role's rank.
    /// </summary>
    public int? Rank { get; [UsedImplicitly] init; }
}
