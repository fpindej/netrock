using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Binds one directory scope for the lifetime of a PostgreSQL transaction. The database setting
/// narrows row visibility. Callers must still authorize the operation and supply a trusted ID.
/// Never replace an existing setting, including one left on a pooled connection.
/// </summary>
internal static class DirectoryTransaction
{
    private const string Account = "app.account_id";
    private const string Workspace = "app.tenant_id";
    private const string OwnerOffer = "app.owner_offer";
    private const string Platform = "app.platform_directory";
    private const string InvitationOwner = "app.invitation_owner";
    private const string Invitation = "app.invitation";
    private const string HistoryMembership = "app.history_membership_id";
    private const string HistoryPurge = "app.history_purge_days";
    private const string SupportGrant = "app.support_grant";
    private const string Transaction = "app.directory_transaction";

    /// <summary>List the signed-in account's memberships without workspace authority.</summary>
    internal static async Task BindAccountReadAsync(MyProjectDbContext db, Guid accountId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        await BindAsync(db, Account, accountId, ct);
    }

    /// <summary>Only for the live, eligible operator checked in the same read-only snapshot.</summary>
    internal static Task BindPlatformReadAsync(MyProjectDbContext db, Guid operatorId, CancellationToken ct) =>
        BindAsync(db, Platform, operatorId, ct);

    /// <summary>
    /// Expose aggregate diagnostics of the one workspace of an open support grant, and nothing else, inside a
    /// read-only snapshot. Only for the grant's holder and session, all rechecked in the same snapshot. Excludes every
    /// other scope, including <c>app.tenant_id</c>, so no tenant policy applies.
    /// </summary>
    internal static async Task BindSupportReadAsync(MyProjectDbContext db, Guid grantId, CancellationToken ct)
    {
        var readOnly = await db.Database.SqlQuery<bool>(
            $"""SELECT current_setting('transaction_read_only') = 'on' AS "Value" """).SingleAsync(ct);
        if (!readOnly)
        {
            throw new InvalidOperationException("Support diagnostics require a read-only transaction.");
        }

        await BindAsync(db, SupportGrant, grantId, ct);
    }

    /// <summary>Bind the target of an authorized account deletion in its serializable transaction.</summary>
    internal static Task BindDeletionAsync(MyProjectDbContext db, Guid accountId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
        {
            throw new InvalidOperationException("Account deletion requires a serializable transaction.");
        }

        return BindAsync(db, Account, accountId, ct);
    }

    /// <summary>Bind the workspace before checking membership in a new transaction.</summary>
    internal static Task BindWorkspaceAsync(MyProjectDbContext db, Guid workspaceId, CancellationToken ct) =>
        BindAsync(db, Workspace, workspaceId, ct);

    /// <summary>
    /// Bind only the exact nomination already resolved from the signed-in recipient's inbox, or the exact transfer an
    /// owner withdraws.
    /// </summary>
    internal static async Task BindAcceptanceAsync(MyProjectDbContext db, Guid tenantId, Guid offerId, CancellationToken ct)
    {
        if (offerId == Guid.Empty)
        {
            throw new ArgumentException("An ownership nomination is required.", nameof(offerId));
        }
        await BindAsync(db, Workspace, tenantId, ct);
        await db.Database.ExecuteSqlAsync($"SELECT set_config({OwnerOffer}, {offerId.ToString("D")}, true)", ct);
    }

    /// <summary>
    /// Authorize nomination statements only in the operator workflow and an owner's transfer offer, never during other
    /// member writes.
    /// </summary>
    internal static async Task BindNominationAsync(MyProjectDbContext db, Guid tenantId, CancellationToken ct)
    {
        await BindAsync(db, Workspace, tenantId, ct);
        await db.Database.ExecuteSqlAsync($"SELECT set_config({OwnerOffer}, 'nominate', true)", ct);
    }

    /// <summary>Expose only transfers inside the reviewing owner's read-only workspace snapshot.</summary>
    internal static async Task BindTransferReadAsync(MyProjectDbContext db, Guid tenantId, CancellationToken ct)
    {
        if (!await MatchesWorkspaceAsync(db, tenantId, ct))
        {
            throw new InvalidOperationException("Transfer review requires a bound workspace transaction.");
        }

        await BindDetailAsync(db, OwnerOffer, "transfers", ct);
    }

    /// <summary>
    /// Open pending invitations to the owner workflow of a transaction already bound to <paramref name="tenantId"/>.
    /// Call only after the owner membership was rechecked under lock. The row policies also require that membership to
    /// be an unsuspended owner of the workspace.
    /// </summary>
    internal static async Task BindInvitationOwnerAsync(MyProjectDbContext db, Guid tenantId, Guid ownerMembershipId,
        CancellationToken ct)
    {
        if (ownerMembershipId == Guid.Empty || !await MatchesWorkspaceAsync(db, tenantId, ct))
        {
            throw new InvalidOperationException("Invitation management requires an owner and a bound workspace transaction.");
        }

        await BindDetailAsync(db, InvitationOwner, ownerMembershipId.ToString("D"), ct);
    }

    /// <summary>Bind only the exact invitation already resolved from the signed-in recipient's inbox.</summary>
    internal static async Task BindInvitationRedemptionAsync(MyProjectDbContext db, Guid tenantId, Guid invitationId,
        CancellationToken ct)
    {
        if (invitationId == Guid.Empty)
        {
            throw new ArgumentException("A workspace invitation is required.", nameof(invitationId));
        }

        await BindAsync(db, Workspace, tenantId, ct);
        await BindDetailAsync(db, Invitation, invitationId.ToString("D"), ct);
    }

    /// <summary>
    /// Bind the membership resolved by the live authorization check. Never bind a client-supplied ID.
    /// The membership must still belong to that account in the workspace transaction.
    /// </summary>
    internal static async Task BindHistoryMembershipAsync(MyProjectDbContext db, WorkspaceAuthority member,
        CancellationToken ct)
    {
        if (member.MembershipId == Guid.Empty || !await MatchesWorkspaceAsync(db, member.TenantId, ct))
        {
            throw new InvalidOperationException("Assistant history requires a membership and a bound workspace transaction.");
        }

        var value = member.MembershipId.ToString("D");
        var bound = await db.Database.SqlQuery<bool>($"""
            SELECT set_config({HistoryMembership}, {value}, true) = {value} AS "Value"
            WHERE NULLIF(current_setting({HistoryMembership}, true), '') IS NULL
              AND EXISTS (SELECT 1 FROM auth."WorkspaceMemberships"
                          WHERE "TenantId" = {member.TenantId} AND "Id" = {member.MembershipId}
                            AND "UserId" = {member.UserId} AND NOT "Suspended")
            """).SingleOrDefaultAsync(ct);
        if (!bound)
        {
            throw new InvalidOperationException("Assistant history requires a current membership and no previous history scope.");
        }
    }

    /// <summary>
    /// Let a system transaction delete the conversations of every workspace that have been dormant for more than
    /// <paramref name="retentionDays"/> 24-hour days by the database clock, whatever the membership's state. The only
    /// useful statement is the literal <c>DELETE FROM auth."WorkspaceConversations"</c>: the purge never gains SELECT,
    /// so a WHERE or RETURNING clause that reads a column matches nothing. Refuses any other scope on the connection, including a value left
    /// on a pooled connection, and a connection that row security does not restrict, where that statement would delete
    /// every conversation. Also refuses unless the deployed history policies, grants and login pass the runtime
    /// verification in this transaction. Callers must still check that they run in the system scope.
    /// </summary>
    internal static async Task BindHistoryPurgeAsync(MyProjectDbContext db, int retentionDays, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The assistant history purge requires a transaction.");
        }

        // The row policy accepts the same range and matches nothing outside it.
        ArgumentOutOfRangeException.ThrowIfLessThan(retentionDays, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retentionDays, 365);

        // Acquire the DELETE lock before checking row security. An ALTER TABLE between the check and
        // the unqualified DELETE would otherwise be able to disable the only predicate protecting live chats.
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE auth."WorkspaceConversations" IN ROW EXCLUSIVE MODE""", ct);
        // Row security alone is not enough: the unqualified DELETE is only as narrow as the purge policy. Verify the
        // exact deployed policies, grants and login with the startup checks while holding this lock, which keeps
        // policy and row security changes on this table out until the purge commits. Grants and role attributes are
        // checked as of this moment, as at startup.
        try
        {
            await RuntimeDatabaseVerifier.VerifyWorkspaceHistoryInTransactionAsync(db, ct);
        }
        catch (PostgresException ex) when (!ex.IsTransient)
        {
            throw new InvalidOperationException(
                "The assistant history purge requires the verified workspace history row security.", ex);
        }

        var value = retentionDays.ToString(CultureInfo.InvariantCulture);
        var bound = await db.Database.SqlQuery<bool>($"""
            SELECT set_config({HistoryPurge}, {value}, true) = {value} AS "Value"
            WHERE pg_catalog.row_security_active('auth."WorkspaceConversations"'::pg_catalog.regclass)
              AND EXISTS (SELECT FROM pg_catalog.pg_class WHERE oid = 'auth."WorkspaceConversations"'::pg_catalog.regclass
                          AND relforcerowsecurity)
              AND NULLIF(current_setting({Account}, true), '') IS NULL
              AND NULLIF(current_setting({Workspace}, true), '') IS NULL
              AND NULLIF(current_setting({Platform}, true), '') IS NULL
              AND NULLIF(current_setting({OwnerOffer}, true), '') IS NULL
              AND NULLIF(current_setting({InvitationOwner}, true), '') IS NULL
              AND NULLIF(current_setting({Invitation}, true), '') IS NULL
              AND NULLIF(current_setting({HistoryMembership}, true), '') IS NULL
              AND NULLIF(current_setting({HistoryPurge}, true), '') IS NULL
              AND NULLIF(current_setting({SupportGrant}, true), '') IS NULL
              AND NULLIF(current_setting({Transaction}, true), '') IS NULL
            """).SingleOrDefaultAsync(ct);
        if (!bound)
        {
            throw new InvalidOperationException(
                "The assistant history purge requires an unscoped connection under forced row security.");
        }
    }

    /// <summary>Check a caller-owned transaction without choosing or changing its scope.</summary>
    internal static Task<bool> MatchesWorkspaceAsync(MyProjectDbContext db, Guid workspaceId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not { } transaction || workspaceId == Guid.Empty)
        {
            return Task.FromResult(false);
        }

        // A matching workspace alone could have been inherited from a previous pooled session.
        return db.Database.SqlQuery<bool>($"""
            SELECT COALESCE(current_setting({Workspace}, true) = {workspaceId.ToString("D")}
                AND current_setting({Transaction}, true) = {transaction.TransactionId.ToString("D")}
                AND NULLIF(current_setting({Platform}, true), '') IS NULL
                AND NULLIF(current_setting({Account}, true), '') IS NULL
                AND NULLIF(current_setting({HistoryPurge}, true), '') IS NULL
                AND NULLIF(current_setting({SupportGrant}, true), '') IS NULL, false) AS "Value"
            """).SingleAsync(ct);
    }

    private static async Task BindAsync(MyProjectDbContext db, string setting, Guid id, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not { } transaction || id == Guid.Empty)
        {
            throw new InvalidOperationException("Directory scope requires a transaction and a nonempty ID.");
        }

        // PostgreSQL may retain an empty placeholder after SET LOCAL ends. Reject any nonempty value
        // before setting either key, including a matching ID, so a session-level value cannot be reused.
        var value = id.ToString("D");
        var transactionId = transaction.TransactionId.ToString("D");
        var bound = await db.Database.SqlQuery<bool>($"""
            SELECT set_config({setting}, {value}, true) = {value}
                AND set_config({Transaction}, {transactionId}, true) = {transactionId} AS "Value"
            WHERE NULLIF(current_setting({Account}, true), '') IS NULL
              AND NULLIF(current_setting({Workspace}, true), '') IS NULL
              AND NULLIF(current_setting({Platform}, true), '') IS NULL
              AND NULLIF(current_setting({OwnerOffer}, true), '') IS NULL
              AND NULLIF(current_setting({InvitationOwner}, true), '') IS NULL
              AND NULLIF(current_setting({Invitation}, true), '') IS NULL
              AND NULLIF(current_setting({HistoryMembership}, true), '') IS NULL
              AND NULLIF(current_setting({SupportGrant}, true), '') IS NULL
              AND NULLIF(current_setting({HistoryPurge}, true), '') IS NULL
              AND NULLIF(current_setting({Transaction}, true), '') IS NULL
            """).SingleOrDefaultAsync(ct);
        if (!bound)
        {
            throw new InvalidOperationException("The database connection already has a directory scope.");
        }
    }

    // An owner review, invitation management and invitation redemption are mutually exclusive.
    private static async Task BindDetailAsync(MyProjectDbContext db, string setting, string value,
        CancellationToken ct)
    {
        var bound = await db.Database.SqlQuery<bool>($"""
            SELECT set_config({setting}, {value}, true) = {value} AS "Value"
            WHERE NULLIF(current_setting({OwnerOffer}, true), '') IS NULL
              AND NULLIF(current_setting({InvitationOwner}, true), '') IS NULL
              AND NULLIF(current_setting({Invitation}, true), '') IS NULL
            """).SingleOrDefaultAsync(ct);
        if (!bound)
        {
            throw new InvalidOperationException("The transaction already has an offer or invitation scope.");
        }
    }
}
