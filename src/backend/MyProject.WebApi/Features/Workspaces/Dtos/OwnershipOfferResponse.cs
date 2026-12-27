namespace MyProject.WebApi.Features.Workspaces.Dtos;

/// <summary>A pending nomination. Accepting is a separate, authenticated operation.</summary>
/// <param name="Id">Unique offer identifier.</param>
/// <param name="TenantId">Proposed workspace identifier, to distinguish equal names.</param>
/// <param name="Name">Name when the sender issued the offer.</param>
/// <param name="IsRecovery">True if accepting replaces unavailable owners.</param>
/// <param name="ExpiresAt">Exclusive deadline in UTC.</param>
/// <param name="IsTransfer">True if accepting takes ownership from a current owner.</param>
public sealed record OwnershipOfferResponse(Guid Id, Guid TenantId, string Name, bool IsRecovery, DateTime ExpiresAt, bool IsTransfer);
