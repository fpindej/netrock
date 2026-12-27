namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Offline deployment choice. The application cannot replace the original workspace or infer
/// a change of mode from the number of visible, active or remaining workspaces.
/// </summary>
internal sealed class WorkspaceInstallation
{
    /// <summary>The sole permitted primary key value is true.</summary>
    public bool Singleton { get; init; } = true;

    /// <summary>Original workspace for one-workspace compatibility routes.</summary>
    public required Guid DefaultWorkspaceId { get; init; }

    /// <summary>Once enabled, every workspace operation requires explicit selection.</summary>
    public required bool Multiple { get; init; }
}
