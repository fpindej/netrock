namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// A reference to a role by id, with its display name.
/// </summary>
/// <param name="Id">The role's unique identifier.</param>
/// <param name="Name">The role name.</param>
public record RoleReferenceOutput(Guid Id, string Name);
