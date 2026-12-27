using System.Text.Json.Serialization;
using MyProject.Application.Tenancy.Roles;

namespace MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;

/// <summary>Original role values used for optimistic concurrency. Neither field grants authority.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExpectedWorkspaceRole(string Name, string[] Permissions)
{
    internal WorkspaceRoleState ToState() => new(Name, Permissions);
}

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
