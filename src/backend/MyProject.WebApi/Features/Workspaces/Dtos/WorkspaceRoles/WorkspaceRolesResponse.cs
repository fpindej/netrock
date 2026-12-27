namespace MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;

/// <summary>Current role inventory and available explicit grants for this workspace.</summary>
public sealed record WorkspaceRolesResponse(Guid MembershipId, bool CanManage, IReadOnlyList<WorkspaceRoleResponse> Roles,
    IReadOnlyList<string> GrantablePermissions);

/// <summary>One local role, including suspended members in its holder count.</summary>
public sealed record WorkspaceRoleResponse(Guid Id, string Name, int Rank, IReadOnlyList<string> Permissions, int HolderCount);

/// <summary>Identifier of the role created in the routed workspace.</summary>
public sealed record WorkspaceRoleCreatedResponse(Guid Id);
