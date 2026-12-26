namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Input for replacing all permissions on a role.
/// </summary>
/// <param name="Permissions">The full set of permission values to assign.</param>
/// <param name="ExpectedPermissions">Original effective grants, or null for legacy clients.</param>
public record SetRolePermissionsInput(IReadOnlyList<string> Permissions, IReadOnlyList<string>? ExpectedPermissions = null);
