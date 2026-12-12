using JetBrains.Annotations;
using MyProject.Application.Identity.Constants;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// A group of permissions belonging to the same category.
/// </summary>
public class PermissionGroupResponse
{
    /// <summary>
    /// The category name (e.g. "Users", "Roles").
    /// </summary>
    public string Category { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The scope shared by every permission in this category. Platform permissions can only be
    /// granted to a Platform role.
    /// </summary>
    public RoleScope Scope { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The permission values in this category.
    /// </summary>
    public IReadOnlyList<string> Permissions { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
