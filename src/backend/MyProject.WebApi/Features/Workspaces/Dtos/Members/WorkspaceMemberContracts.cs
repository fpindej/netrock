using System.Text.Json.Serialization;
using MyProject.Application.Tenancy.Members;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces.Dtos.Members;

/// <summary>One page of the local member list.</summary>
public sealed class ListWorkspaceMembersRequest : PaginatedRequest;

/// <summary>Page bound to the workspace and the viewing administrator's current membership.</summary>
public sealed record WorkspaceMembersResponse(Guid TenantId, Guid MembershipId, int TotalCount, int PageNumber,
    int PageSize, IReadOnlyList<WorkspaceMemberResponse> Items);

/// <summary>Local membership details. Only confirmed addresses after account setup are shown, masked. CanGrantRoles covers additions. CanManage still permits removals.</summary>
public sealed record WorkspaceMemberResponse(Guid MembershipId, string? Email, bool IsOwner, bool IsSuspended,
    IReadOnlyList<Guid> RoleIds, bool CanManage, bool CanGrantRoles, WorkspaceManagementLock? LockReason);

/// <summary>Previously displayed target state, used to reject stale changes.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExpectedWorkspaceMember([property: JsonRequired] Guid[] RoleIds, [property: JsonRequired] bool IsSuspended,
    string? RoleRevision = null)
{
    internal WorkspaceMemberState ToState() => new(RoleIds, IsSuspended, RoleRevision);
}

/// <summary>Replace all local roles. An empty list clears assignments.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetMemberRolesRequest([property: JsonRequired] Guid ExpectedMembershipId,
    ExpectedWorkspaceMember Expected, [property: JsonRequired] Guid[] RoleIds);

/// <summary>Set workspace access without locking or unlocking an account.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetMemberSuspensionRequest([property: JsonRequired] Guid ExpectedMembershipId,
    ExpectedWorkspaceMember Expected, [property: JsonRequired] bool Suspended);

/// <summary>Remove an ordinary membership while preserving the account.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RemoveWorkspaceMemberRequest([property: JsonRequired] Guid ExpectedMembershipId,
    ExpectedWorkspaceMember Expected);
