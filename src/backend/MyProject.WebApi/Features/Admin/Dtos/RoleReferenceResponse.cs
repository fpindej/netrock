using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// A reference to a role by id, with its display name. Match roles by id: names can repeat across
/// tenants in a later multi-tenant version.
/// </summary>
public class RoleReferenceResponse
{
    /// <summary>
    /// The unique identifier of the role.
    /// </summary>
    public Guid Id { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The name of the role.
    /// </summary>
    public string Name { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;
}
