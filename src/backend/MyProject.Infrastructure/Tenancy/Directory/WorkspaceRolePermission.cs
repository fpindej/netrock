namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>A stored grant still requires validation against the tenant permission catalogue.</summary>
internal sealed class WorkspaceRolePermission
{
    /// <summary>Workspace that owns this record.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Role within the same workspace.</summary>
    public required Guid RoleId { get; init; }

    /// <summary>Permission code to check against the workspace catalogue.</summary>
    public required string Permission { get; init; }
}
