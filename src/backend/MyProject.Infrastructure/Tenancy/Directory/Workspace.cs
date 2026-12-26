namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>A directory entry. Provisioning alone never opens the workspace to traffic.</summary>
internal sealed class Workspace
{
    public required Guid Id { get; init; }
    public required string Name { get; set; }
    public WorkspaceStatus Status { get; set; } = WorkspaceStatus.Pending;
}

/// <summary>Only active workspaces can serve member requests.</summary>
internal enum WorkspaceStatus
{
    Pending,
    Active,
    Suspended
}
