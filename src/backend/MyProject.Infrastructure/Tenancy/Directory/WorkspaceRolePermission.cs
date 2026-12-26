namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>A stored grant still requires validation against the tenant permission catalogue.</summary>
internal sealed class WorkspaceRolePermission
{
    public required Guid TenantId { get; init; }
    public required Guid RoleId { get; init; }
    public required string Permission { get; init; }
}
