using System.ComponentModel.DataAnnotations;
using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos.CreateRole;

/// <summary>
/// Request to create a new custom role.
/// </summary>
public class CreateRoleRequest
{
    /// <summary>
    /// The name of the new role.
    /// </summary>
    [Required]
    public string Name { get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// An optional description of the role's purpose.
    /// </summary>
    public string? Description { get; [UsedImplicitly] init; }

    /// <summary>
    /// The new platform role defaults to rank <c>0</c> (no hierarchy authority). A
    /// higher rank must be strictly below the caller's own rank and below every built-in platform role's rank.
    /// </summary>
    public int Rank { get; [UsedImplicitly] init; }
}
