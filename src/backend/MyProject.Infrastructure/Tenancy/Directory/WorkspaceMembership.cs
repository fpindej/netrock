namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// A membership has its own identity so rejoining cannot inherit grants or private history
/// from a previous membership. Suspension preserves that identity.
/// </summary>
internal sealed class WorkspaceMembership
{
    public required Guid TenantId { get; init; }
    public required Guid Id { get; init; }
    public required Guid UserId { get; init; }
    public bool IsOwner { get; set; }
    public bool IsSuspended { get; set; }
}
