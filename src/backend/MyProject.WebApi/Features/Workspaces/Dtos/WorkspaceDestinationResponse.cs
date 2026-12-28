namespace MyProject.WebApi.Features.Workspaces.Dtos;

/// <summary>A destination in the signed-in account's workspace picker.</summary>
/// <param name="TenantId">Unique workspace identifier.</param>
/// <param name="Name">Display name. May be shared by multiple workspaces.</param>
/// <param name="IsSingleWorkspace">The installation has one workspace by design, independent of this account's memberships.</param>
public sealed record WorkspaceDestinationResponse(Guid TenantId, string Name, bool IsSingleWorkspace);
