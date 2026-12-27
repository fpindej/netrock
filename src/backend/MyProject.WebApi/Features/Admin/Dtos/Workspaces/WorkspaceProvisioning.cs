using System.Text.Json.Serialization;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin.Dtos.Workspaces;

/// <summary>One page of workspace operations, independent of the operator's own memberships.</summary>
public sealed class ListWorkspacesRequest : PaginatedRequest;

/// <summary>Current mode and the requested slice of the directory.</summary>
public sealed record WorkspaceCatalogResponse(bool Multiple, int TotalCount, IReadOnlyList<WorkspaceEntryResponse> Items);

/// <summary>Operational metadata only. An expired offer still has an ID for safe replacement.</summary>
public sealed record WorkspaceEntryResponse(Guid Id, string Name, string Status, Guid? OfferId, DateTime? OfferExpiresAt);

/// <summary>Initial nomination of a verified account for a new workspace.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateWorkspaceRequest(string Name, [property: JsonRequired] Guid NomineeUserId);

/// <summary>Explicitly supply null if no offer is outstanding, or the ID of the offer to replace.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IssueOwnerOfferRequest([property: JsonRequired] Guid NomineeUserId, [property: JsonRequired] Guid? ExpectedOfferId);

/// <summary>Withdraw just the nomination the operator saw.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CancelOwnerOfferRequest([property: JsonRequired] Guid ExpectedOfferId);

/// <summary>Receipt for a pending nomination. Neither party has been given workspace access.</summary>
public sealed record OwnerOfferReceiptResponse(Guid Id, Guid OfferId);
