namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>A workspace-local role. Names are unique only within their workspace.</summary>
internal sealed class WorkspaceRole
{
    public required Guid TenantId { get; init; }
    public required Guid Id { get; init; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required int Rank { get; set; }
}
