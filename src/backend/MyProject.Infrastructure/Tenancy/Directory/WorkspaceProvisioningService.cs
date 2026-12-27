using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Audit;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Database-backed <see cref="IWorkspaceProvisioning"/>. Each attempt of the retrying execution strategy begins a
/// fresh READ COMMITTED transaction bound to the one affected workspace, bounds every lock wait and takes, in this
/// order: the caller's and the nominee's accounts sorted by ID (<c>FOR NO KEY UPDATE</c>, which holds off
/// administrative locks, deletion, stamp rotation and role changes that touch the account row), the caller's session
/// (<c>FOR SHARE</c>, which holds off revocation), then for an existing workspace the workspace
/// (<c>FOR NO KEY UPDATE</c>), its offer (<c>FOR UPDATE</c>) and its owner memberships
/// (<c>FOR SHARE</c>). No account row is locked after the workspace.
/// <para>
/// A suspension or resumption binds only the workspace, never the nomination setting, and locks only the caller's
/// account, session and the workspace row. That workspace lock is the one every member write, rename and owner
/// acceptance takes, so a lifecycle change and a member write in the same workspace are ordered, and the later one
/// decides from the committed status. Other workspaces are never locked. Owner rows and accounts are not locked:
/// resumption only lifts the suspension and never decides ownership, and admission rechecks owners on every request.
/// </para>
/// <para>
/// The locks decide nothing. After the last wait, separate statements read the session, the caller's operator
/// authority, the installation, the nominee and the workspace, each from a snapshot that includes everything
/// committed while the attempt waited. The clock is read after the last wait too.
/// </para>
/// <para>
/// The installation table is read-only to the runtime login and changes only offline, so it is read, never locked.
/// Without an installation record (legacy routes) every decision is refused.
/// </para>
/// <para>
/// A recovery offer records that no owner was recoverable when it was issued. An owner can become recoverable
/// without the workspace lock, for example by confirming an email address, so acceptance must check again.
/// </para>
/// </summary>
internal sealed class WorkspaceProvisioningService(
    MyProjectDbContext db,
    IPlatformOperatorGuard operators,
    TimeProvider timeProvider,
    IHttpContextAccessor http) : IWorkspaceProvisioning
{
    /// <summary>How long an issued offer can be accepted. The deadline is exclusive.</summary>
    internal static readonly TimeSpan OfferLifetime = TimeSpan.FromHours(72);

    /// <inheritdoc />
    public async Task<(OwnerOfferOutcome Outcome, WorkspaceCatalog? Page)> ListAsync(int pageNumber, int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 100);
        if (http.HttpContext?.Features.Get<ValidatedSession>() is not { } caller)
        {
            return (OwnerOfferOutcome.Unauthenticated, null);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(ReadAsync, cancellationToken);

        async Task<(OwnerOfferOutcome, WorkspaceCatalog?)> ReadAsync(CancellationToken ct)
        {
            // Validate authority and read metadata in one snapshot. Bind no directory at all for denied requests.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            if (!await db.IsSessionCurrentAsync(caller, timeProvider, ct))
            {
                return (OwnerOfferOutcome.Unauthenticated, null);
            }
            if (!await operators.IsEligibleOperatorAsync(caller.UserId, ct))
            {
                return (OwnerOfferOutcome.Forbidden, null);
            }
            var installation = await db.Set<WorkspaceInstallation>().AsNoTracking().SingleOrDefaultAsync(ct);
            if (installation is null)
            {
                return (OwnerOfferOutcome.Unavailable, null);
            }

            await DirectoryTransaction.BindPlatformReadAsync(db, caller.UserId, ct);
            var workspaces = db.Set<Workspace>().AsNoTracking();
            if (!installation.Multiple)
            {
                workspaces = workspaces.Where(w => w.Id == installation.DefaultWorkspaceId);
            }
            var total = await workspaces.CountAsync(ct);
            var offset = (long)(pageNumber - 1) * pageSize;
            var page = workspaces.OrderBy(w => w.Name).ThenBy(w => w.Id).Skip((int)Math.Min(offset, total)).Take(pageSize);
            var items = await (from w in page
                               join offer in db.Set<WorkspaceOwnerOffer>() on w.Id equals offer.TenantId into offers
                               from o in offers.DefaultIfEmpty()
                               orderby w.Name, w.Id
                               select new WorkspaceCatalogEntry(w.Id, w.Name, w.Status.ToString(),
                                   (Guid?)o.Id, (DateTime?)o.ExpiresAt)).ToListAsync(ct);
            await transaction.CommitAsync(ct);
            return (OwnerOfferOutcome.Success, new WorkspaceCatalog(installation.Multiple, total, items));
        }
    }

    /// <inheritdoc />
    public Task<OwnerOfferResult> CreatePendingWorkspaceAsync(string name, Guid nomineeUserId,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceName.IsValid(name))
        {
            throw new ArgumentException("Invalid workspace display name.", nameof(name));
        }

        // Generated once, so every attempt writes the same identities.
        var tenantId = Guid.NewGuid();
        var offerId = Guid.NewGuid();
        return RunAsync(tenantId, nomineeUserId, Decision.Create, async (caller, installation, ct) =>
        {
            if (!installation.Multiple)
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Unavailable);
            }

            if (await ReadNomineeAsync(nomineeUserId, ct) is not { } nominee)
            {
                return new OwnerOfferResult(OwnerOfferOutcome.NomineeIneligible);
            }

            db.Add(new Workspace { Id = tenantId, Name = name, Status = WorkspaceStatus.Pending });
            await AddOfferAsync(caller, tenantId, offerId, nomineeUserId, nominee.RevocationId, name,
                OwnerOfferKind.FirstOwner, AuditActions.AdminCreateWorkspace, replacedOfferId: null, ct);
            return new OwnerOfferResult(OwnerOfferOutcome.Success, tenantId, offerId);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<OwnerOfferResult> IssueOwnerOfferAsync(Guid tenantId, Guid nomineeUserId, ExpectedOwnerOffer expected,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (tenantId == Guid.Empty)
        {
            return Task.FromResult(new OwnerOfferResult(OwnerOfferOutcome.Missing));
        }

        var offerId = Guid.NewGuid();
        return RunAsync(tenantId, nomineeUserId, Decision.Nominate, async (caller, _, ct) =>
        {
            var workspace = await db.Set<Workspace>().AsNoTracking().Where(w => w.Id == tenantId)
                .Select(w => new { w.Name, w.Status }).SingleOrDefaultAsync(ct);
            if (workspace is null)
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Missing);
            }

            if (await WorkspaceAuthorityReader.RecoverableOwners(db).AnyAsync(m => m.TenantId == tenantId, ct))
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Conflict);
            }

            // Now frozen, so an owner's pending transfer can never be accepted. Recovery replaces it without the
            // operator naming or recording a workspace decision the platform directory does not show.
            var offer = await db.Set<WorkspaceOwnerOffer>().AsNoTracking().Where(o => o.TenantId == tenantId)
                .Select(o => new { o.Id, o.UserId, o.Kind }).SingleOrDefaultAsync(ct);
            var current = offer is { Kind: OwnerOfferKind.Transfer } ? null : offer?.Id;
            if (current != expected.OfferId)
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Conflict);
            }

            var kind = workspace.Status == WorkspaceStatus.Pending ? OwnerOfferKind.FirstOwner : OwnerOfferKind.Recovery;

            if (await ReadNomineeAsync(nomineeUserId, ct) is not { } nominee)
            {
                return new OwnerOfferResult(OwnerOfferOutcome.NomineeIneligible);
            }

            if (offer is { } replaced && await RemoveOfferAsync(tenantId, replaced.Id, ct) is false)
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Conflict);
            }

            if (offer is { Kind: not OwnerOfferKind.Transfer } && offer.UserId != nomineeUserId)
            {
                db.AuditEvents.Add(Audit(Guid.NewGuid(), AuditActions.AdminCancelWorkspaceOwnerOffer, caller.UserId,
                    offer.UserId, Metadata(tenantId, "offerId", offer.Id)));
            }
            await AddOfferAsync(caller, tenantId, offerId, nomineeUserId, nominee.RevocationId, workspace.Name, kind,
                AuditActions.AdminIssueWorkspaceOwnerOffer, current, ct);
            return new OwnerOfferResult(OwnerOfferOutcome.Success, tenantId, offerId);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<OwnerOfferResult> CancelOwnerOfferAsync(Guid tenantId, Guid offerId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || offerId == Guid.Empty)
        {
            return Task.FromResult(new OwnerOfferResult(OwnerOfferOutcome.Missing));
        }

        var eventId = Guid.NewGuid();
        return RunAsync(tenantId, nomineeUserId: null, Decision.Withdraw, async (caller, _, ct) =>
        {
            if (!await db.Set<Workspace>().AnyAsync(w => w.Id == tenantId, ct))
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Missing);
            }

            // An owner's transfer is a workspace decision. Only its owner withdraws it, and only recovery replaces it.
            var offer = await db.Set<WorkspaceOwnerOffer>().AsNoTracking().Where(o => o.TenantId == tenantId)
                .Select(o => new { o.Id, o.UserId, o.Kind }).SingleOrDefaultAsync(ct);
            if (offer is null || offer.Id != offerId || offer.Kind == OwnerOfferKind.Transfer
                || !await RemoveOfferAsync(tenantId, offerId, ct))
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Conflict);
            }

            db.AuditEvents.Add(Audit(eventId, AuditActions.AdminCancelWorkspaceOwnerOffer, caller.UserId, offer.UserId,
                Metadata(tenantId, "offerId", offerId)));
            await db.SaveChangesAsync(ct);
            return new OwnerOfferResult(OwnerOfferOutcome.Success, tenantId, offerId);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<OwnerOfferResult> SuspendWorkspaceAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(tenantId, WorkspaceStatus.Active, WorkspaceStatus.Suspended, AuditActions.AdminSuspendWorkspace,
            cancellationToken);

    /// <inheritdoc />
    public Task<OwnerOfferResult> ResumeWorkspaceAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(tenantId, WorkspaceStatus.Suspended, WorkspaceStatus.Active, AuditActions.AdminResumeWorkspace,
            cancellationToken);

    /// <summary>
    /// Moves the locked workspace from exactly <paramref name="from"/> to <paramref name="to"/> and stages the
    /// platform audit event in the same transaction, so the change never commits without it. Touches no membership,
    /// owner approval, role or offer.
    /// </summary>
    private Task<OwnerOfferResult> ChangeStatusAsync(Guid tenantId, WorkspaceStatus from, WorkspaceStatus to,
        string action, CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty)
        {
            return Task.FromResult(new OwnerOfferResult(OwnerOfferOutcome.Missing));
        }

        // Generated once, so a retried attempt can never record a second event.
        var eventId = Guid.NewGuid();
        return RunAsync(tenantId, nomineeUserId: null, Decision.Lifecycle, async (caller, _, ct) =>
        {
            var changed = await db.Set<Workspace>()
                .Where(w => w.Id == tenantId && w.Status == from)
                .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Status, to), ct);
            if (changed != 1)
            {
                return new OwnerOfferResult(await db.Set<Workspace>().AnyAsync(w => w.Id == tenantId, ct)
                    ? OwnerOfferOutcome.Conflict
                    : OwnerOfferOutcome.Missing);
            }

            db.AuditEvents.Add(new AuditEvent
            {
                Id = eventId,
                Action = action,
                UserId = caller.UserId,
                Metadata = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["tenantId"] = tenantId,
                    ["previousStatus"] = from.ToString(),
                    ["status"] = to.ToString(),
                    ["authorityScope"] = AuditAuthorityScopes.Platform
                }),
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            });
            await db.SaveChangesAsync(ct);
            return new OwnerOfferResult(OwnerOfferOutcome.Success, tenantId);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="decide"/> in one locked, revalidated attempt per execution strategy attempt and commits
    /// only on success. The decision may stage tracked inserts and set-based deletes, and must save its own changes.
    /// </summary>
    private async Task<OwnerOfferResult> RunAsync(Guid tenantId, Guid? nomineeUserId, Decision decision,
        Func<ValidatedSession, WorkspaceInstallation, CancellationToken, Task<OwnerOfferResult>> decide,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("An ownership decision needs a relational database and its own transaction.");
        }

        if (http.HttpContext?.Features.Get<ValidatedSession>() is not { } caller
            || caller.UserId == Guid.Empty || caller.SessionId == Guid.Empty)
        {
            return new OwnerOfferResult(OwnerOfferOutcome.Unauthenticated);
        }

        if (nomineeUserId is { } nominee && (nominee == Guid.Empty || nominee == caller.UserId))
        {
            return new OwnerOfferResult(OwnerOfferOutcome.NomineeIneligible);
        }

        var accounts = new[] { caller.UserId, nomineeUserId ?? caller.UserId }.Distinct().ToArray();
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
                    return new OwnerOfferResult(OwnerOfferOutcome.Busy);
                }
            }, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        async Task<OwnerOfferResult> AttemptAsync(CancellationToken ct)
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (decision == Decision.Lifecycle)
            {
                await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, ct);
            }
            else
            {
                await DirectoryTransaction.BindNominationAsync(db, tenantId, ct);
            }
            await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);

            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({accounts}) ORDER BY "Id" FOR NO KEY UPDATE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {caller.SessionId} FOR SHARE""", ct);
            if (decision != Decision.Create)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
            }
            if (decision is Decision.Nominate or Decision.Withdraw)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = {tenantId} FOR UPDATE""", ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceMemberships"
                    WHERE "TenantId" = {tenantId} AND "Owner"
                    ORDER BY "Id" FOR SHARE
                    """, ct);
            }

            var outcome = await AuthorizeAsync(caller, ct);
            if (outcome != OwnerOfferOutcome.Success)
            {
                return new OwnerOfferResult(outcome);
            }

            var installation = await db.Set<WorkspaceInstallation>().AsNoTracking().SingleOrDefaultAsync(ct);
            // Exact cancellation can only withdraw an offer, even after reverting to one workspace. Any other decision
            // about an existing workspace needs it to be served by the current mode.
            if (installation is null || (decision is Decision.Nominate or Decision.Lifecycle && !installation.Multiple
                && installation.DefaultWorkspaceId != tenantId))
            {
                return new OwnerOfferResult(OwnerOfferOutcome.Unavailable);
            }

            var result = await decide(caller, installation, ct);
            if (result.Outcome != OwnerOfferOutcome.Success)
            {
                return result;
            }

            try
            {
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                // Not transient by type, so the execution strategy never repeats a decision that may have committed.
                throw new WorkspaceWriteOutcomeUnknownException(exception);
            }

            return result;
        }
    }

    /// <summary>The session, then current operator authority, then a recent verified sign-in, read after every wait.</summary>
    private async Task<OwnerOfferOutcome> AuthorizeAsync(ValidatedSession caller, CancellationToken ct)
    {
        if (!await db.IsSessionCurrentAsync(caller, timeProvider, ct))
        {
            return OwnerOfferOutcome.Unauthenticated;
        }

        if (!await operators.IsEligibleOperatorAsync(caller.UserId, ct))
        {
            return OwnerOfferOutcome.Forbidden;
        }

        // Refresh never moves the proof, and external sign-ins have none.
        var verifiedAt = await db.Set<UserSession>().Where(s => s.Id == caller.SessionId)
            .Select(s => s.VerifiedSignInAt).SingleOrDefaultAsync(ct);
        var age = timeProvider.GetUtcNow().UtcDateTime - verifiedAt;
        return age is { } verifiedAge && verifiedAge >= TimeSpan.Zero
            && verifiedAge < PlatformOperatorRecoveryService.SignInFreshness
            ? OwnerOfferOutcome.Success
            : OwnerOfferOutcome.ReauthenticationRequired;
    }

    /// <summary>
    /// The eligible nominee with the latest ownership revocation, or <c>null</c> when the account is unknown,
    /// unverified, invited, administratively locked or a platform operator.
    /// </summary>
    private async Task<Nominee?> ReadNomineeAsync(Guid nomineeUserId, CancellationToken ct)
    {
        var eligible = await db.Users.AnyAsync(u => u.Id == nomineeUserId && u.EmailConfirmed && u.InvitedAt == null
            && !db.Set<AdministrativeLock>().Any(l => l.UserId == u.Id), ct);

        // Local eligibility stays private even during recovery. The inbox and acceptance enforce it.
        if (!eligible || await operators.IsOperatorAsync(nomineeUserId, ct))
        {
            return null;
        }

        var revocation = await db.Set<OwnershipRevocation>().Where(r => r.UserId == nomineeUserId)
            .Select(r => (Guid?)r.LockId).SingleOrDefaultAsync(ct);
        return new Nominee(revocation);
    }

    /// <summary>Deletes exactly the locked offer. Its nomination audit event stays.</summary>
    private async Task<bool> RemoveOfferAsync(Guid tenantId, Guid offerId, CancellationToken ct) =>
        await db.Set<WorkspaceOwnerOffer>().Where(o => o.TenantId == tenantId && o.Id == offerId)
            .ExecuteDeleteAsync(ct) == 1;

    /// <summary>Stages the offer with its nomination event, which shares its identifier, and saves both.</summary>
    private async Task AddOfferAsync(ValidatedSession caller, Guid tenantId, Guid offerId, Guid nomineeUserId,
        Guid? revocationId, string name, OwnerOfferKind kind, string action, Guid? replacedOfferId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        db.AuditEvents.Add(Audit(offerId, action, caller.UserId, nomineeUserId, replacedOfferId is { } replaced
            ? Metadata(tenantId, "replacedOfferId", replaced)
            : Metadata(tenantId, null, null)));
        db.Add(new WorkspaceOwnerOffer
        {
            TenantId = tenantId,
            Id = offerId,
            UserId = nomineeUserId,
            ExpectedRevocationId = revocationId,
            WorkspaceName = name,
            Kind = kind,
            ExpiresAt = now + OfferLifetime
        });
        await db.SaveChangesAsync(ct);
    }

    private AuditEvent Audit(Guid id, string action, Guid actorId, Guid nomineeUserId, string metadata) => new()
    {
        Id = id,
        Action = action,
        UserId = actorId,
        TargetEntityType = AuditTargetTypes.User,
        TargetEntityId = nomineeUserId,
        Metadata = metadata,
        CreatedAt = timeProvider.GetUtcNow().UtcDateTime
    };

    /// <summary>Identifiers only, never names. The authority scope stays the last key.</summary>
    private static string Metadata(Guid tenantId, string? offerKey, Guid? offerId)
    {
        var values = new Dictionary<string, object> { ["tenantId"] = tenantId };
        if (offerKey is not null && offerId is { } id)
        {
            values[offerKey] = id;
        }

        values["authorityScope"] = AuditAuthorityScopes.Platform;
        return JsonSerializer.Serialize(values);
    }

    /// <summary>What a decision locks and which workspaces the installation mode lets it reach.</summary>
    private enum Decision
    {
        /// <summary>A new pending workspace. Nothing in the directory exists to lock yet.</summary>
        Create,

        /// <summary>An owner offer for an existing workspace that the current mode serves.</summary>
        Nominate,

        /// <summary>Withdrawal of an exact offer, which stays possible after reverting to one workspace.</summary>
        Withdraw,

        /// <summary>A suspension or resumption of an existing workspace that the current mode serves.</summary>
        Lifecycle
    }

    /// <summary>An eligible nominee.</summary>
    /// <param name="RevocationId">Latest ownership revocation, or <c>null</c> for a never-locked account.</param>
    private sealed record Nominee(Guid? RevocationId);
}
