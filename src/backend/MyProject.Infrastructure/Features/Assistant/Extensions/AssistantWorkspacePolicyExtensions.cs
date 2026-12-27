using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Assistant;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Extensions;

/// <summary>Reads the workspace assistant policy inside a caller's workspace transaction.</summary>
internal static class AssistantWorkspacePolicyExtensions
{
    extension(MyProjectDbContext db)
    {
        /// <summary>
        /// Read the stored policy, or the inherited defaults with an empty revision when the workspace has none. The
        /// caller's open transaction must already be bound to <paramref name="tenantId"/>, so a row hidden by row
        /// security is never mistaken for a missing one. Limits keep <see cref="AssistantWorkspacePolicyValues.Inherit"/>,
        /// so the effective limit is the minimum of the deployment limit and the stored one.
        /// </summary>
        /// <param name="tenantId">The workspace the transaction is bound to.</param>
        /// <param name="ct">Cancels the read.</param>
        /// <returns>An untracked policy.</returns>
        /// <exception cref="InvalidOperationException">The transaction is missing or bound elsewhere.</exception>
        internal async Task<AssistantWorkspacePolicy> ReadAssistantWorkspacePolicyAsync(Guid tenantId,
            CancellationToken ct)
        {
            if (!await DirectoryTransaction.MatchesWorkspaceAsync(db, tenantId, ct))
            {
                throw new InvalidOperationException("The workspace assistant policy requires a bound workspace transaction.");
            }

            return await db.Set<AssistantWorkspacePolicy>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.TenantId == tenantId, ct)
                ?? new AssistantWorkspacePolicy
                {
                    TenantId = tenantId,
                    Revision = Guid.Empty,
                    IsEnabled = AssistantWorkspacePolicyValues.Default.IsEnabled,
                    PersonalKeysEnabled = AssistantWorkspacePolicyValues.Default.PersonalKeysEnabled,
                    HistoryEnabled = AssistantWorkspacePolicyValues.Default.HistoryEnabled,
                    WorkspaceLimit = AssistantWorkspacePolicyValues.Inherit,
                    MemberLimit = AssistantWorkspacePolicyValues.Inherit
                };
        }
    }

    extension(AssistantWorkspacePolicy policy)
    {
        /// <summary>The policy as owners see it, with inherited limits as null.</summary>
        internal AssistantWorkspacePolicyValues ToValues() => new(policy.IsEnabled, policy.PersonalKeysEnabled,
            policy.HistoryEnabled, FromStored(policy.WorkspaceLimit), FromStored(policy.MemberLimit));
    }

    /// <summary>The stored form of a limit, with null as <see cref="AssistantWorkspacePolicyValues.Inherit"/>.</summary>
    internal static int ToStored(int? limit) => limit ?? AssistantWorkspacePolicyValues.Inherit;

    private static int? FromStored(int limit) => limit == AssistantWorkspacePolicyValues.Inherit ? null : limit;
}
