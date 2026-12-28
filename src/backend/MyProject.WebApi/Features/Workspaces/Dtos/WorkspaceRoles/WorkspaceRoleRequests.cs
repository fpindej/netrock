using System.Text.Json.Serialization;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Tenancy.Roles;

namespace MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;

/// <summary>Original role values used for optimistic concurrency. No field grants authority.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExpectedWorkspaceRole(string Name, string[] Permissions, int? Rank = null, string? Revision = null)
{
    internal WorkspaceRoleState ToState() => new(Name, Permissions, Rank, Revision);
}

/// <summary>Move relative to a local role. Only the base level and a lone role moving above it omit the anchor.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PositionWorkspaceRoleRequest([property: JsonRequired] Guid ExpectedMembershipId,
    string ExpectedRevision, Guid? AnchorRoleId, [property: JsonRequired] RolePlacement Placement);

/// <summary>New workspace role with explicit grants and no assigned members.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateWorkspaceRoleRequest([property: JsonRequired] Guid ExpectedMembershipId, string Name, string[] Permissions);

/// <summary>New display name for a role in the original workspace.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RenameWorkspaceRoleRequest([property: JsonRequired] Guid ExpectedMembershipId, ExpectedWorkspaceRole Expected, string Name);

/// <summary>Complete replacement for the listed role's workspace grants.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetWorkspaceGrantsRequest([property: JsonRequired] Guid ExpectedMembershipId, ExpectedWorkspaceRole Expected, string[] Permissions);

/// <summary>Delete only if the role is still unassigned and unchanged.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeleteWorkspaceRoleRequest([property: JsonRequired] Guid ExpectedMembershipId, ExpectedWorkspaceRole Expected);
