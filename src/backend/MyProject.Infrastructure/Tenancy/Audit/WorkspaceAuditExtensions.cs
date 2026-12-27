using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Audit;

/// <summary>Appends workspace receipts inside the caller's workspace transaction.</summary>
internal static partial class WorkspaceAuditExtensions
{
    /// <summary>The longest action code the table accepts.</summary>
    internal const int MaxActionLength = 64;

    extension(MyProjectDbContext db)
    {
        /// <summary>
        /// Insert one receipt in the caller's open transaction, which must already be bound to
        /// <paramref name="tenantId"/>. Neither saves tracked changes nor commits, so the receipt commits or rolls back
        /// with the write it records. A duplicate <paramref name="eventId"/> in the workspace raises a unique violation
        /// (23505), which aborts the caller's transaction.
        /// </summary>
        /// <param name="tenantId">The workspace the transaction is bound to.</param>
        /// <param name="eventId">The receipt identifier.</param>
        /// <param name="actorMembershipId">The acting membership, revalidated by the caller in this transaction.</param>
        /// <param name="action">A dotted lowercase action code, such as <c>workspace.renamed</c>.</param>
        /// <param name="occurredAt">The time of the action, with <see cref="DateTimeKind.Utc"/>.</param>
        /// <param name="ct">Cancels the insert.</param>
        /// <param name="targetId">Optional workspace-local subject identifier.</param>
        internal async Task AppendWorkspaceAuditAsync(Guid tenantId, Guid eventId, Guid actorMembershipId,
            string action, DateTime occurredAt, CancellationToken ct, Guid? targetId = null)
        {
            if (eventId == Guid.Empty || actorMembershipId == Guid.Empty || targetId == Guid.Empty)
            {
                throw new ArgumentException("Workspace audit identifiers must be nonempty.");
            }
            if (action.Length > MaxActionLength || !ActionCode().IsMatch(action))
            {
                throw new ArgumentException("The workspace audit action must be a dotted lowercase code.", nameof(action));
            }
            if (occurredAt.Kind != DateTimeKind.Utc)
            {
                throw new ArgumentException("The workspace audit time must be UTC.", nameof(occurredAt));
            }
            if (!await DirectoryTransaction.MatchesWorkspaceAsync(db, tenantId, ct))
            {
                throw new InvalidOperationException("Workspace audit requires a transaction bound to the same workspace.");
            }

            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO audit."WorkspaceAuditEvents" ("TenantId", "Id", "ActorMembershipId", "Action", "OccurredAt", "TargetId")
                VALUES ({tenantId}, {eventId}, {actorMembershipId}, {action}, {occurredAt}, {targetId}::uuid)
                """, ct);
            if (inserted != 1)
            {
                throw new InvalidOperationException("The workspace audit receipt was not stored.");
            }
        }
    }

    /// <summary>Matches the table's check constraint.</summary>
    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ActionCode();
}
