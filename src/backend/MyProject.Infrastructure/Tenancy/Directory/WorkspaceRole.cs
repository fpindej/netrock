namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>A workspace-local role. Names are unique only within their workspace.</summary>
internal sealed class WorkspaceRole
{
    /// <summary>Workspace that owns this record.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Identifier of this role.</summary>
    public required Guid Id { get; init; }

    /// <summary>Display name.</summary>
    public required string Name { get; set; }

    /// <summary>Lookup name used to enforce workspace-local uniqueness.</summary>
    public required string NormalizedName { get; set; }

    /// <summary>Hierarchy rank within the workspace.</summary>
    public required int Rank { get; set; }
}
