namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>A directory entry. Provisioning alone never opens the workspace to traffic.</summary>
internal sealed class Workspace
{
    /// <summary>Identifier of this workspace.</summary>
    public required Guid Id { get; init; }

    /// <summary>Display name.</summary>
    public required string Name { get; set; }

    /// <summary>Current lifecycle state.</summary>
    public WorkspaceStatus Status { get; set; } = WorkspaceStatus.Pending;
}

/// <summary>Only active workspaces can serve member requests.</summary>
internal enum WorkspaceStatus
{
    /// <summary>Provisioning has not completed.</summary>
    Pending,

    /// <summary>Eligible for member access checks.</summary>
    Active,

    /// <summary>Access is blocked while data is retained.</summary>
    Suspended
}
