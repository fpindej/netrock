using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Audit;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Support;

/// <summary>
/// Database-backed <see cref="IWorkspaceSupportGrants"/>. Each write attempt of the retrying execution strategy begins
/// a fresh READ COMMITTED transaction, bounds every lock wait and takes, in this order: the caller's account
/// (<c>FOR NO KEY UPDATE</c>, which serializes the caller's own grant changes and holds off administrative locks,
/// deletion and stamp rotation), the caller's session (<c>FOR SHARE</c>, which holds off revocation), for a start the
/// workspace (<c>FOR SHARE</c>, which holds off a lifecycle change) and last the affected grant rows
/// (<c>FOR UPDATE</c>). No account or workspace is locked after a grant. There is no global gate.
/// <para>
/// The locks decide nothing. After the last wait, separate statements read the session, the caller's operator
/// authority, the recent sign-in, the installation, the workspace and the grants, each from a snapshot that includes
/// everything committed while the attempt waited. The clock is read after the last wait too.
/// </para>
/// <para>
/// Every grant instant (start, deadline, end, expiry classification and the grant's audit time) comes from
/// PostgreSQL's <c>statement_timestamp()</c>, never the application host, so a host clock that runs ahead or behind
/// cannot move a deadline. The row policies accept a start or end only between the transaction's start and the
/// writing statement, and the end check ties each end reason to the deadline. Values read from the database are
/// already at its microsecond precision, so they compare and store exactly.
/// </para>
/// <para>
/// A start binds the workspace like a lifecycle decision, only to lock and read its status. Diagnostics never bind
/// <c>app.tenant_id</c>: they bind <c>app.support_grant</c>, whose row policies expose only the grant's workspace row
/// and its memberships, in a read-only snapshot, and the service projects aggregate counts only. Grants and platform
/// audit events are platform tables outside row security.
/// </para>
/// </summary>
internal sealed class WorkspaceSupportGrantService(
    MyProjectDbContext db,
    IPlatformOperatorGuard operators,
    TimeProvider timeProvider,
    IHttpContextAccessor http) : IWorkspaceSupportGrants
{
    /// <inheritdoc />
    public Task<SupportGrantResult> StartAsync(Guid tenantId, SupportGrantReason reason,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "Unknown support grant reason.");
        }

        if (tenantId == Guid.Empty)
        {
            return Task.FromResult(new SupportGrantResult(SupportGrantOutcome.Missing));
        }

        // Generated once, so a retried attempt can never record a second grant or event.
        var grantId = Guid.NewGuid();
        var expiryEvents = new Dictionary<Guid, Guid>();
        return RunAsync(Decision.Start, tenantId, grantId: null, async (caller, now, ct) =>
        {
            var installation = await db.Set<WorkspaceInstallation>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (installation is null || (!installation.Multiple && installation.DefaultWorkspaceId != tenantId))
            {
                return new SupportGrantResult(SupportGrantOutcome.Unavailable);
            }

            var status = await db.Set<Workspace>().AsNoTracking().Where(w => w.Id == tenantId)
                .Select(w => (WorkspaceStatus?)w.Status).SingleOrDefaultAsync(ct);
            if (status is null or WorkspaceStatus.Pending)
            {
                return new SupportGrantResult(SupportGrantOutcome.Missing);
            }

            var open = await db.Set<WorkspaceSupportGrant>().AsNoTracking()
                .Where(g => g.OperatorUserId == caller.UserId && g.EndedAt == null)
                .Select(g => new OpenGrant(g.Id, g.OperatorUserId, g.TenantId, g.ExpiresAt)).ToListAsync(ct);
            if (open.Any(g => g.ExpiresAt > now))
            {
                return new SupportGrantResult(SupportGrantOutcome.Conflict);
            }

            // The partial unique index cannot see the deadline, so an expired grant is closed first, with its event.
            foreach (var expired in open)
            {
                if (!expiryEvents.TryGetValue(expired.Id, out var eventId))
                {
                    eventId = Guid.NewGuid();
                    expiryEvents[expired.Id] = eventId;
                }

                if (!await EndAsync(expired, SupportGrantEndReason.Expired, endedBy: null, eventId, now, ct))
                {
                    return new SupportGrantResult(SupportGrantOutcome.Conflict);
                }
            }

            var expiresAt = now + WorkspaceSupportGrantLimits.Lifetime;
            db.AuditEvents.Add(Audit(grantId, AuditActions.AdminStartWorkspaceSupport, caller.UserId, caller.UserId,
                tenantId, grantId: null, reason, now));
            db.Add(new WorkspaceSupportGrant
            {
                Id = grantId,
                OperatorUserId = caller.UserId,
                SessionId = caller.SessionId,
                TenantId = tenantId,
                Reason = reason,
                StartedAt = now,
                ExpiresAt = expiresAt
            });
            await db.SaveChangesAsync(ct);
            return new SupportGrantResult(SupportGrantOutcome.Success, grantId, tenantId, expiresAt);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<SupportGrantResult> ExitAsync(Guid grantId, CancellationToken cancellationToken = default) =>
        EndByCallerAsync(Decision.Exit, grantId, cancellationToken);

    /// <inheritdoc />
    public Task<SupportGrantResult> RevokeAsync(Guid grantId, CancellationToken cancellationToken = default) =>
        EndByCallerAsync(Decision.Revoke, grantId, cancellationToken);

    /// <inheritdoc />
    public async Task<(SupportGrantOutcome Outcome, IReadOnlyList<SupportGrantEntry>? Grants)> ListOpenAsync(
        CancellationToken cancellationToken = default)
    {
        if (Caller() is not { } caller)
        {
            return (SupportGrantOutcome.Unauthenticated, null);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            if (!await db.IsSessionCurrentAsync(caller, timeProvider, ct))
            {
                return (SupportGrantOutcome.Unauthenticated, (IReadOnlyList<SupportGrantEntry>?)null);
            }

            if (!await operators.IsEligibleOperatorAsync(caller.UserId, ct))
            {
                return (SupportGrantOutcome.Forbidden, null);
            }

            var now = await DatabaseNowAsync(ct);
            // Mirrors the diagnostics checks: the holder's starting session, and a workspace the installation serves.
            // The session identifier is compared in the database and never leaves it.
            var installation = await db.Set<WorkspaceInstallation>().AsNoTracking().SingleOrDefaultAsync(ct);
            var anyWorkspace = installation is { Multiple: true };
            Guid? onlyWorkspace = installation is { Multiple: false } ? installation.DefaultWorkspaceId : null;
            var userId = caller.UserId;
            var sessionId = caller.SessionId;
            var grants = await db.Set<WorkspaceSupportGrant>().AsNoTracking()
                .Where(g => g.EndedAt == null && g.ExpiresAt > now)
                .OrderBy(g => g.ExpiresAt).ThenBy(g => g.Id)
                .Select(g => new SupportGrantEntry(g.Id, g.OperatorUserId, g.TenantId, g.Reason, g.StartedAt, g.ExpiresAt,
                    g.OperatorUserId == userId && g.SessionId == sessionId
                    && (anyWorkspace || g.TenantId == onlyWorkspace)))
                .ToListAsync(ct);
            await transaction.CommitAsync(ct);
            return (SupportGrantOutcome.Success, grants);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(SupportGrantOutcome Outcome, WorkspaceSupportDiagnostics? Diagnostics)> ReadDiagnosticsAsync(
        Guid grantId, CancellationToken cancellationToken = default)
    {
        if (Caller() is not { } caller)
        {
            return (SupportGrantOutcome.Unauthenticated, null);
        }

        if (grantId == Guid.Empty)
        {
            return (SupportGrantOutcome.Missing, null);
        }

        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Support diagnostics need a relational database and their own transaction.");
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(ReadAsync, cancellationToken);

        async Task<(SupportGrantOutcome, WorkspaceSupportDiagnostics?)> ReadAsync(CancellationToken ct)
        {
            // Recheck everything in the snapshot that reads the workspace. Bind no scope for a denied request.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            if (!await db.IsSessionCurrentAsync(caller, timeProvider, ct))
            {
                return (SupportGrantOutcome.Unauthenticated, null);
            }

            if (!await operators.IsEligibleOperatorAsync(caller.UserId, ct))
            {
                return (SupportGrantOutcome.Forbidden, null);
            }

            var now = await DatabaseNowAsync(ct);
            var grant = await db.Set<WorkspaceSupportGrant>().AsNoTracking()
                .Where(g => g.Id == grantId && g.OperatorUserId == caller.UserId && g.SessionId == caller.SessionId
                    && g.EndedAt == null && g.ExpiresAt > now)
                .Select(g => new { g.TenantId, g.ExpiresAt }).SingleOrDefaultAsync(ct);
            if (grant is null)
            {
                return (SupportGrantOutcome.Missing, null);
            }

            var installation = await db.Set<WorkspaceInstallation>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (installation is null || (!installation.Multiple && installation.DefaultWorkspaceId != grant.TenantId))
            {
                return (SupportGrantOutcome.Unavailable, null);
            }

            await DirectoryTransaction.BindSupportReadAsync(db, grantId, ct);
            var tenantId = grant.TenantId;
            var memberships = db.Set<WorkspaceMembership>().Where(m => m.TenantId == tenantId);
            var recoverable = WorkspaceAuthorityReader.RecoverableOwners(db).Where(m => m.TenantId == tenantId);
            // Aggregates only: no member, role, invitation or audit row ever leaves the database.
            var snapshot = await db.Set<Workspace>().AsNoTracking()
                .Where(w => w.Id == tenantId && w.Status != WorkspaceStatus.Pending)
                .Select(w => new
                {
                    w.Name,
                    w.Status,
                    Members = memberships.Count(),
                    SuspendedMembers = memberships.Count(m => m.IsSuspended),
                    Owners = memberships.Count(m => m.IsOwner),
                    SuspendedOwners = memberships.Count(m => m.IsOwner && m.IsSuspended),
                    RecoverableOwners = recoverable.Count()
                })
                .SingleOrDefaultAsync(ct);
            await transaction.CommitAsync(ct);
            return snapshot is null
                ? (SupportGrantOutcome.Missing, null)
                : (SupportGrantOutcome.Success, new WorkspaceSupportDiagnostics(grantId, tenantId, snapshot.Name,
                    snapshot.Status.ToString(), grant.ExpiresAt, snapshot.Members, snapshot.SuspendedMembers,
                    snapshot.Owners, snapshot.SuspendedOwners, snapshot.RecoverableOwners));
        }
    }

    /// <inheritdoc />
    public async Task<int> CloseExpiredAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Grant expiry needs a relational database and its own transaction.");
        }

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);
                var now = await DatabaseNowAsync(ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceSupportGrants"
                    WHERE "EndedAt" IS NULL AND "ExpiresAt" <= {now}
                    ORDER BY "Id" FOR UPDATE
                    """, ct);
                var expired = await db.Set<WorkspaceSupportGrant>().AsNoTracking()
                    .Where(g => g.EndedAt == null && g.ExpiresAt <= now)
                    .OrderBy(g => g.Id)
                    .Select(g => new OpenGrant(g.Id, g.OperatorUserId, g.TenantId, g.ExpiresAt)).ToListAsync(ct);
                var closed = 0;
                foreach (var grant in expired)
                {
                    if (await EndAsync(grant, SupportGrantEndReason.Expired, endedBy: null, Guid.NewGuid(), now, ct))
                    {
                        closed++;
                    }
                }

                if (closed == 0)
                {
                    return 0;
                }

                try
                {
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    throw new WorkspaceWriteOutcomeUnknownException(exception);
                }

                return closed;
            }, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>The holder's exit or a peer's revocation of one exact grant.</summary>
    private Task<SupportGrantResult> EndByCallerAsync(Decision decision, Guid grantId, CancellationToken cancellationToken)
    {
        if (grantId == Guid.Empty)
        {
            return Task.FromResult(new SupportGrantResult(SupportGrantOutcome.Missing));
        }

        var eventId = Guid.NewGuid();
        return RunAsync(decision, tenantId: null, grantId, async (caller, now, ct) =>
        {
            var grant = await db.Set<WorkspaceSupportGrant>().AsNoTracking()
                .Where(g => g.Id == grantId && g.EndedAt == null)
                .Select(g => new OpenGrant(g.Id, g.OperatorUserId, g.TenantId, g.ExpiresAt)).SingleOrDefaultAsync(ct);
            // Another account's grant is indistinguishable from none for the holder's exit.
            if (grant is null || (decision == Decision.Exit && grant.OperatorUserId != caller.UserId))
            {
                return new SupportGrantResult(SupportGrantOutcome.Missing);
            }

            if (decision == Decision.Revoke && grant.OperatorUserId == caller.UserId)
            {
                return new SupportGrantResult(SupportGrantOutcome.Conflict);
            }

            var reason = grant.ExpiresAt <= now ? SupportGrantEndReason.Expired
                : decision == Decision.Exit ? SupportGrantEndReason.Exited
                : SupportGrantEndReason.Revoked;
            return await EndAsync(grant, reason, reason == SupportGrantEndReason.Expired ? null : caller.UserId, eventId, now, ct)
                ? new SupportGrantResult(SupportGrantOutcome.Success, grant.Id, grant.TenantId, grant.ExpiresAt)
                : new SupportGrantResult(SupportGrantOutcome.Missing);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="decide"/> in one locked, revalidated attempt per execution strategy attempt and commits
    /// only on success. The decision must save its own changes.
    /// </summary>
    private async Task<SupportGrantResult> RunAsync(Decision decision, Guid? tenantId, Guid? grantId,
        Func<ValidatedSession, DateTime, CancellationToken, Task<SupportGrantResult>> decide,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("A support grant change needs a relational database and its own transaction.");
        }

        if (Caller() is not { } caller)
        {
            return new SupportGrantResult(SupportGrantOutcome.Unauthenticated);
        }

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                try
                {
                    return await AttemptAsync(ct);
                }
                catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // The attempt rolled back before any commit, so the caller may repeat the request.
                    return new SupportGrantResult(SupportGrantOutcome.Busy);
                }
            }, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        async Task<SupportGrantResult> AttemptAsync(CancellationToken ct)
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (tenantId is { } workspace)
            {
                await DirectoryTransaction.BindWorkspaceAsync(db, workspace, ct);
            }
            await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);

            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = {caller.UserId} FOR NO KEY UPDATE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {caller.SessionId} FOR SHARE""", ct);
            if (tenantId is { } locked)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {locked} FOR SHARE""", ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceSupportGrants"
                    WHERE "OperatorUserId" = {caller.UserId} AND "EndedAt" IS NULL
                    ORDER BY "Id" FOR UPDATE
                    """, ct);
            }
            if (grantId is { } target)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."WorkspaceSupportGrants" WHERE "Id" = {target} FOR UPDATE""", ct);
            }

            var outcome = await AuthorizeAsync(caller, decision, ct);
            if (outcome != SupportGrantOutcome.Success)
            {
                return new SupportGrantResult(outcome);
            }

            var result = await decide(caller, await DatabaseNowAsync(ct), ct);
            if (result.Outcome != SupportGrantOutcome.Success)
            {
                return result;
            }

            try
            {
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                // Not transient by type, so the execution strategy never repeats a change that may have committed.
                throw new WorkspaceWriteOutcomeUnknownException(exception);
            }

            return result;
        }
    }

    /// <summary>
    /// The session, then current operator authority, then a recent verified sign-in, read after every wait. The holder's
    /// exit needs only a current session of the holding account.
    /// </summary>
    private async Task<SupportGrantOutcome> AuthorizeAsync(ValidatedSession caller, Decision decision, CancellationToken ct)
    {
        if (!await db.IsSessionCurrentAsync(caller, timeProvider, ct))
        {
            return SupportGrantOutcome.Unauthenticated;
        }

        if (decision == Decision.Exit)
        {
            return SupportGrantOutcome.Success;
        }

        if (!await operators.IsEligibleOperatorAsync(caller.UserId, ct))
        {
            return SupportGrantOutcome.Forbidden;
        }

        return await db.HasRecentSignInAsync(caller, timeProvider, ct)
            ? SupportGrantOutcome.Success
            : SupportGrantOutcome.ReauthenticationRequired;
    }

    /// <summary>Ends exactly the locked open grant and saves its audit event with it.</summary>
    private async Task<bool> EndAsync(OpenGrant grant, SupportGrantEndReason reason, Guid? endedBy, Guid eventId,
        DateTime now, CancellationToken ct)
    {
        var changed = await db.Set<WorkspaceSupportGrant>()
            .Where(g => g.Id == grant.Id && g.EndedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(g => g.EndedAt, now)
                .SetProperty(g => g.EndReason, reason)
                .SetProperty(g => g.EndedByUserId, endedBy), ct);
        if (changed != 1)
        {
            return false;
        }

        var action = reason switch
        {
            SupportGrantEndReason.Exited => AuditActions.AdminExitWorkspaceSupport,
            SupportGrantEndReason.Revoked => AuditActions.AdminRevokeWorkspaceSupport,
            _ => AuditActions.ExpireWorkspaceSupport
        };
        db.AuditEvents.Add(Audit(eventId, action, endedBy, grant.OperatorUserId, grant.TenantId, grant.Id, reason: null, now));
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Identifiers and the fixed reason only. The authority scope stays the last key.</summary>
    private static AuditEvent Audit(Guid id, string action, Guid? actorId, Guid holderId, Guid tenantId, Guid? grantId,
        SupportGrantReason? reason, DateTime now)
    {
        var metadata = new Dictionary<string, object> { ["tenantId"] = tenantId };
        if (grantId is { } grant)
        {
            metadata["grantId"] = grant;
        }
        if (reason is { } value)
        {
            metadata["reason"] = value.ToString();
        }
        metadata["authorityScope"] = AuditAuthorityScopes.Platform;
        return new AuditEvent
        {
            Id = id,
            Action = action,
            UserId = actorId,
            TargetEntityType = AuditTargetTypes.User,
            TargetEntityId = holderId,
            Metadata = JsonSerializer.Serialize(metadata),
            CreatedAt = now
        };
    }

    private ValidatedSession? Caller() =>
        http.HttpContext?.Features.Get<ValidatedSession>() is { } caller
        && caller.UserId != Guid.Empty && caller.SessionId != Guid.Empty
            ? caller
            : null;

    /// <summary>
    /// The database clock in UTC, read by its own statement inside the current transaction and after every lock wait
    /// that precedes it. The row policies accept exactly this value as a start or end.
    /// </summary>
    private Task<DateTime> DatabaseNowAsync(CancellationToken ct) =>
        db.Database.SqlQuery<DateTime>($"""SELECT pg_catalog.statement_timestamp() AS "Value" """).SingleAsync(ct);

    /// <summary>What a change locks and how it is authorized.</summary>
    private enum Decision
    {
        /// <summary>A new grant for the caller's session. Locks the workspace and the caller's open grants.</summary>
        Start,

        /// <summary>The holder ends their own grant from any current session.</summary>
        Exit,

        /// <summary>Another operator ends the grant with a recent sign-in.</summary>
        Revoke
    }

    /// <summary>An open grant as read after its lock.</summary>
    private sealed record OpenGrant(Guid Id, Guid OperatorUserId, Guid TenantId, DateTime ExpiresAt);
}
