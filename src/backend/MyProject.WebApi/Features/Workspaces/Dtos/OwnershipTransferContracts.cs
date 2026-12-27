using System.Text.Json.Serialization;

namespace MyProject.WebApi.Features.Workspaces.Dtos;

/// <summary>Review the exact transfer before replacing it. An explicit null means no transfer was shown.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OfferOwnershipTransferRequest([property: JsonRequired] Guid ExpectedMembershipId,
    [property: JsonRequired] Guid RecipientMembershipId, [property: JsonRequired] Guid? ExpectedOfferId);

/// <summary>Only the owner who made this offer can withdraw it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WithdrawOwnershipTransferRequest([property: JsonRequired] Guid ExpectedMembershipId);

/// <summary>Receipt for a pending transfer. No ownership has changed yet.</summary>
public sealed record OwnershipTransferReceiptResponse(Guid Id);

/// <summary>The current transfer, including expired offers that owners can replace.</summary>
public sealed record OwnershipTransferResponse(Guid TenantId, Guid MembershipId, PendingTransferResponse? Transfer);

/// <summary>Workspace-local recipient and actions available to the reviewing owner.</summary>
public sealed record PendingTransferResponse(Guid Id, Guid RecipientMembershipId, DateTime ExpiresAt,
    bool CanWithdraw, bool CanReplace);
