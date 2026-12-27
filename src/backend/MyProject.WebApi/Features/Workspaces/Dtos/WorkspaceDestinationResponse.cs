namespace MyProject.WebApi.Features.Workspaces.Dtos;

/// <summary>A destination in the signed-in account's workspace picker.</summary>
/// <param name="TenantId">Unique workspace identifier.</param>
/// <param name="Name">Display name. May be shared by multiple workspaces.</param>
public sealed record WorkspaceDestinationResponse(Guid TenantId, string Name);
