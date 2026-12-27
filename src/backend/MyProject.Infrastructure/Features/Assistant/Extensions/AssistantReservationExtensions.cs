using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Extensions;

/// <summary>The outcome of one assistant request reservation.</summary>
internal enum AssistantReservationOutcome
{
    /// <summary>Every counter of the reservation was incremented in the caller's transaction.</summary>
    Reserved,

    /// <summary>The deployment total is exhausted. Nothing changed.</summary>
    DeploymentExhausted,

    /// <summary>The account's deployment-wide counter is exhausted. Nothing changed.</summary>
    AccountExhausted,

    /// <summary>The workspace total is exhausted. Nothing changed.</summary>
    WorkspaceExhausted,

    /// <summary>The account's counter in this workspace is exhausted. Nothing changed.</summary>
    MemberExhausted,

    /// <summary>A counter already belongs to a later UTC day than this server's clock. Nothing changed.</summary>
    ClockBehind
}

/// <summary>Daily request limits for one reservation. Zero denies every request.</summary>
/// <param name="Deployment">Deployment total.</param>
/// <param name="Account">One account across every workspace and the single-tenant counter.</param>
/// <param name="Workspace">Workspace total.</param>
/// <param name="Member">One account inside the workspace.</param>
internal readonly record struct AssistantRequestLimits(int Deployment, int Account, int Workspace, int Member);

/// <summary>The result of a reservation. Counts are the values after the increment and are zero unless reserved.</summary>
/// <param name="Outcome">Whether the request was reserved, and otherwise the first limit that refused it.</param>
/// <param name="Day">The UTC budget day.</param>
/// <param name="DeploymentRequests">Deployment total.</param>
/// <param name="AccountRequests">The account's deployment-wide count.</param>
/// <param name="WorkspaceRequests">Workspace total.</param>
/// <param name="MemberRequests">The account's count in the workspace.</param>
internal readonly record struct AssistantReservation(AssistantReservationOutcome Outcome, DateOnly Day,
    int DeploymentRequests, int AccountRequests, int WorkspaceRequests, int MemberRequests);

/// <summary>
/// Reserves one assistant request against rolling UTC day counters in the caller's transaction: always the deployment
/// total and the account's global counter (the existing <c>AssistantUsage</c> rows, shared with the single-tenant
/// settings service), then, for a workspace request only, the workspace total and the account's counter in that
/// workspace (<c>auth."AssistantWorkspaceUsage"</c>). The platform connection test reserves the first two only.
/// </summary>
internal static class AssistantReservationExtensions
{
    private const string Savepoint = "assistant_reservation";

    extension(MyProjectDbContext db)
    {
        /// <summary>
        /// Increment all four counters or none. Runs inside the caller's open READ COMMITTED transaction, which must
        /// already be bound to <paramref name="tenantId"/> with <see cref="DirectoryTransaction.BindWorkspaceAsync"/>
        /// and must already hold the caller's account (<c>FOR KEY SHARE</c>), session, workspace and membership locks,
        /// so a first-use insert cannot race account deletion. Neither saves tracked changes nor commits.
        /// <para>
        /// Each counter is a single guarded upsert in a fixed order (deployment, account, workspace, member). The
        /// upsert locks its row until the caller's transaction ends, so the deployment row serializes every
        /// reservation of the installation: reserve as the last statement before the commit and never call a provider
        /// inside the transaction. A stored day older than today restarts at one. A stored day newer than today
        /// refuses the reservation instead of moving the counter backwards. Every write of an <c>AssistantUsage</c>
        /// row rotates its <c>Revision</c>, so an optimistic writer that read it earlier fails its save.
        /// </para>
        /// <para>
        /// The statements run under a savepoint. A refusal, an error or cancellation rolls back to it, which removes
        /// every counter change and row lock taken here and leaves the caller's earlier work and transaction usable.
        /// </para>
        /// </summary>
        /// <param name="tenantId">The workspace the transaction is bound to.</param>
        /// <param name="accountId">The account, already revalidated by the caller in this transaction.</param>
        /// <param name="limits">Today's limits, all zero or greater.</param>
        /// <param name="timeProvider">Clock for the UTC budget day.</param>
        /// <param name="ct">Cancels the statements. The savepoint rollback is not cancellable.</param>
        /// <returns>The reservation, or the first limit that refused it.</returns>
        /// <exception cref="InvalidOperationException">The transaction is not bound to <paramref name="tenantId"/>.</exception>
        internal async Task<AssistantReservation> ReserveAssistantRequestAsync(Guid tenantId, Guid accountId,
            AssistantRequestLimits limits, TimeProvider timeProvider, CancellationToken ct)
        {
            if (tenantId == Guid.Empty || accountId == Guid.Empty)
            {
                throw new ArgumentException("Assistant reservation identifiers must be nonempty.");
            }
            if (limits.Deployment < 0 || limits.Account < 0 || limits.Workspace < 0 || limits.Member < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limits), "Assistant limits cannot be negative.");
            }
            if (!await DirectoryTransaction.MatchesWorkspaceAsync(db, tenantId, ct)
                || db.Database.CurrentTransaction is not { } transaction)
            {
                throw new InvalidOperationException("Assistant reservation requires a transaction bound to the same workspace.");
            }

            return await ReserveUnderSavepointAsync(db, transaction, tenantId, accountId, limits, timeProvider, ct);
        }

        /// <summary>
        /// Increment only the deployment total and the account's deployment-wide counter, or neither, for a platform
        /// operation that runs in no workspace. Runs inside the caller's open READ COMMITTED transaction, which binds no
        /// directory scope and must already hold the caller's account (<c>FOR KEY SHARE</c>) and session locks.
        /// Uses the same guarded upserts, order, day rules and savepoint as <see cref="ReserveAssistantRequestAsync"/>, so
        /// both paths serialize on the same deployment row and never drift apart. Never touches workspace counters.
        /// Neither saves tracked changes nor commits.
        /// </summary>
        /// <param name="accountId">The account, already revalidated by the caller in this transaction.</param>
        /// <param name="deploymentLimit">Today's deployment total limit, zero or greater.</param>
        /// <param name="accountLimit">Today's per-account limit, zero or greater.</param>
        /// <param name="timeProvider">Clock for the UTC budget day.</param>
        /// <param name="ct">Cancels the statements. The savepoint rollback is not cancellable.</param>
        /// <returns>The reservation with zero workspace counts, or the first limit that refused it.</returns>
        /// <exception cref="InvalidOperationException">No transaction is open.</exception>
        internal async Task<AssistantReservation> ReservePlatformAssistantRequestAsync(Guid accountId,
            int deploymentLimit, int accountLimit, TimeProvider timeProvider, CancellationToken ct)
        {
            if (accountId == Guid.Empty)
            {
                throw new ArgumentException("Assistant reservation identifiers must be nonempty.");
            }
            if (deploymentLimit < 0 || accountLimit < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(deploymentLimit), "Assistant limits cannot be negative.");
            }
            if (db.Database.CurrentTransaction is not { } transaction)
            {
                throw new InvalidOperationException("A platform assistant reservation requires an open transaction.");
            }

            return await ReserveUnderSavepointAsync(db, transaction, null, accountId,
                new AssistantRequestLimits(deploymentLimit, accountLimit, 0, 0), timeProvider, ct);
        }
    }

    // Shared by the workspace and platform reservations. Without a workspace only the two global counters change.
    private static async Task<AssistantReservation> ReserveUnderSavepointAsync(MyProjectDbContext db,
        IDbContextTransaction transaction, Guid? tenantId, Guid accountId, AssistantRequestLimits limits,
        TimeProvider timeProvider, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        await transaction.CreateSavepointAsync(Savepoint, ct);
        try
        {
            var deployment = await ReserveGlobalAsync(db, Guid.Empty, day, limits.Deployment, ct);
            var account = deployment is null ? null : await ReserveGlobalAsync(db, accountId, day, limits.Account, ct);
            int? workspace = 0;
            int? member = 0;
            if (tenantId is { } tenant)
            {
                workspace = account is null ? null : await ReserveWorkspaceAsync(db, tenant, Guid.Empty, day, limits.Workspace, ct);
                member = workspace is null ? null : await ReserveWorkspaceAsync(db, tenant, accountId, day, limits.Member, ct);
            }
            if (account is not null && member is { } requests)
            {
                await transaction.ReleaseSavepointAsync(Savepoint, CancellationToken.None);
                return new AssistantReservation(AssistantReservationOutcome.Reserved, day,
                    deployment!.Value, account.Value, workspace!.Value, requests);
            }

            // The refused row is still locked here, so its day cannot change before it is classified.
            var outcome = deployment is null
                ? await RefusedGlobalAsync(db, Guid.Empty, day, AssistantReservationOutcome.DeploymentExhausted, ct)
                : account is null
                    ? await RefusedGlobalAsync(db, accountId, day, AssistantReservationOutcome.AccountExhausted, ct)
                    : workspace is null
                        ? await RefusedWorkspaceAsync(db, tenantId!.Value, Guid.Empty, day, AssistantReservationOutcome.WorkspaceExhausted, ct)
                        : await RefusedWorkspaceAsync(db, tenantId!.Value, accountId, day, AssistantReservationOutcome.MemberExhausted, ct);
            await transaction.RollbackToSavepointAsync(Savepoint, CancellationToken.None);
            await transaction.ReleaseSavepointAsync(Savepoint, CancellationToken.None);
            return new AssistantReservation(outcome, day, 0, 0, 0, 0);
        }
        catch
        {
            // Leave the caller's transaction usable. A broken connection fails here too and the original error wins.
            try
            {
                await transaction.RollbackToSavepointAsync(Savepoint, CancellationToken.None);
                await transaction.ReleaseSavepointAsync(Savepoint, CancellationToken.None);
            }
            catch (Exception)
            {
                // The original exception is rethrown below.
            }
            throw;
        }
    }

    // The guard allows today's count below the limit, or a restart from an earlier day when the limit allows one.
    // A refused conflict still locks the row. ON CONFLICT never inserts when the limit is zero.
    private static async Task<int?> ReserveGlobalAsync(MyProjectDbContext db, Guid id, DateOnly day, int limit,
        CancellationToken ct)
    {
        Guid? userId = id == Guid.Empty ? null : id;
        var rows = await db.Database.SqlQuery<int>($"""
            INSERT INTO "AssistantUsage" AS u ("Id", "Day", "Requests", "Revision", "UserId")
            SELECT {id}, {day}::date, 1, {Guid.NewGuid()}, {userId}::uuid WHERE {limit} > 0
            ON CONFLICT ("Id") DO UPDATE
                SET "Requests" = CASE WHEN u."Day" < EXCLUDED."Day" THEN 1 ELSE u."Requests" + 1 END,
                    "Day" = EXCLUDED."Day", "Revision" = EXCLUDED."Revision"
                WHERE (u."Day" < EXCLUDED."Day" AND {limit} > 0) OR (u."Day" = EXCLUDED."Day" AND u."Requests" < {limit})
            RETURNING u."Requests" AS "Value"
            """).ToListAsync(ct);
        return rows.Count == 1 ? rows[0] : null;
    }

    private static async Task<int?> ReserveWorkspaceAsync(MyProjectDbContext db, Guid tenantId, Guid accountId,
        DateOnly day, int limit, CancellationToken ct)
    {
        Guid? userId = accountId == Guid.Empty ? null : accountId;
        var rows = await db.Database.SqlQuery<int>($"""
            INSERT INTO auth."AssistantWorkspaceUsage" AS u ("TenantId", "AccountId", "UserId", "Day", "Requests")
            SELECT {tenantId}, {accountId}, {userId}::uuid, {day}::date, 1 WHERE {limit} > 0
            ON CONFLICT ("TenantId", "AccountId") DO UPDATE
                SET "Requests" = CASE WHEN u."Day" < EXCLUDED."Day" THEN 1 ELSE u."Requests" + 1 END,
                    "Day" = EXCLUDED."Day"
                WHERE (u."Day" < EXCLUDED."Day" AND {limit} > 0) OR (u."Day" = EXCLUDED."Day" AND u."Requests" < {limit})
            RETURNING u."Requests" AS "Value"
            """).ToListAsync(ct);
        return rows.Count == 1 ? rows[0] : null;
    }

    private static async Task<AssistantReservationOutcome> RefusedGlobalAsync(MyProjectDbContext db, Guid id,
        DateOnly day, AssistantReservationOutcome exhausted, CancellationToken ct) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM "AssistantUsage" WHERE "Id" = {id} AND "Day" > {day}) AS "Value"
            """).SingleAsync(ct) ? AssistantReservationOutcome.ClockBehind : exhausted;

    private static async Task<AssistantReservationOutcome> RefusedWorkspaceAsync(MyProjectDbContext db, Guid tenantId,
        Guid accountId, DateOnly day, AssistantReservationOutcome exhausted, CancellationToken ct) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM auth."AssistantWorkspaceUsage"
                           WHERE "TenantId" = {tenantId} AND "AccountId" = {accountId} AND "Day" > {day}) AS "Value"
            """).SingleAsync(ct) ? AssistantReservationOutcome.ClockBehind : exhausted;
}
