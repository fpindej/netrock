using System.Text.Json.Serialization;

namespace MyProject.WebApi.Features.Workspaces.Dtos.Invitations;

/// <summary>Invite a verified account by email. A null role creates an ordinary membership with no grants.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InviteWorkspaceMemberRequest([property: JsonRequired] Guid ExpectedMembershipId, string Email,
    [property: JsonRequired] Guid? RoleId, string? RoleRevision = null);

/// <summary>Withdraw one exact invitation as the reviewing owner.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RevokeWorkspaceInvitationRequest([property: JsonRequired] Guid ExpectedMembershipId);

/// <summary>Consent to the workspace and role shown in the addressed invitation.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AcceptWorkspaceInvitationRequest([property: JsonRequired] Guid ExpectedWorkspaceId,
    [property: JsonRequired] Guid? ExpectedRoleId);

/// <summary>Receipt independent of account existence and eligibility.</summary>
public sealed record WorkspaceInvitationIssuedResponse(Guid Id);

/// <summary>Pending invitations for the current owner and workspace.</summary>
public sealed record WorkspaceInvitationsResponse(Guid TenantId, Guid MembershipId, PendingWorkspaceInvitationResponse[] Items);

/// <summary>The invited address and proposed role. No account identifier or delivery status is disclosed.</summary>
public sealed record PendingWorkspaceInvitationResponse(Guid Id, string Email, Guid? RoleId, string? RoleName, DateTime ExpiresAt);

/// <summary>One unexpired invitation addressed to this verified account.</summary>
public sealed record ReceivedWorkspaceInvitationResponse(Guid Id, Guid TenantId, string WorkspaceName,
    Guid? RoleId, string? RoleName, DateTime ExpiresAt);
