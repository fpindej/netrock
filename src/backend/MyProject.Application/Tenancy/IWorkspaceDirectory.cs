namespace MyProject.Application.Tenancy;

/// <summary>Account navigation. A directory entry grants no workspace access.</summary>
public interface IWorkspaceDirectory
{
    /// <summary>List the signed-in account's own workspace names without member details or grants.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Membership destinations, each subject to fresh admission on selection.</returns>
    Task<IReadOnlyList<WorkspaceDestination>> ListMineAsync(CancellationToken cancellationToken);

    /// <summary>List unexpired ownership offers addressed to this verified account.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Nomination snapshots only. Acceptance still requires a live decision under lock.</returns>
    Task<IReadOnlyList<OwnershipOffer>> ListOwnerOffersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Accept an addressed nomination or owner transfer after rechecking the recipient, the offering owner and current
    /// ownership.
    /// </summary>
    /// <param name="offerId">Exact nomination shown to the signed-in account.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Missing for absent, expired, superseded or ineligible nominations.</returns>
    Task<WorkspaceWriteOutcome> AcceptAsync(Guid offerId, CancellationToken cancellationToken);
}

/// <summary>Navigation metadata only. Display names can repeat.</summary>
/// <param name="TenantId">Destination workspace identifier.</param>
/// <param name="Name">Display name.</param>
/// <param name="IsSingleWorkspace">The installation has one workspace by design, independent of this account's memberships.</param>
public sealed record WorkspaceDestination(Guid TenantId, string Name, bool IsSingleWorkspace);

/// <summary>Private inbox entry. A nomination confers no workspace authority.</summary>
/// <param name="Id">Nomination identifier.</param>
/// <param name="TenantId">Proposed workspace.</param>
/// <param name="Name">Display name recorded at nomination.</param>
/// <param name="IsRecovery">Whether the recipient will replace unavailable owners.</param>
/// <param name="ExpiresAt">Exclusive deadline in UTC.</param>
/// <param name="IsTransfer">
/// Whether an owner of the workspace offered their own ownership to the recipient's existing membership. Accepting
/// demotes that owner only.
/// </param>
public sealed record OwnershipOffer(Guid Id, Guid TenantId, string Name, bool IsRecovery, DateTime ExpiresAt,
    bool IsTransfer);
