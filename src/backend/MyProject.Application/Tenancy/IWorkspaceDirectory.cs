namespace MyProject.Application.Tenancy;

/// <summary>Account navigation. A directory entry grants no workspace access.</summary>
public interface IWorkspaceDirectory
{
    /// <summary>List the signed-in account's own workspace names without member details or grants.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Membership destinations, each subject to fresh admission on selection.</returns>
    Task<IReadOnlyList<WorkspaceDestination>> ListMineAsync(CancellationToken cancellationToken);
}

/// <summary>Navigation metadata only. Display names can repeat.</summary>
/// <param name="TenantId">Destination workspace identifier.</param>
/// <param name="Name">Display name.</param>
public sealed record WorkspaceDestination(Guid TenantId, string Name);
