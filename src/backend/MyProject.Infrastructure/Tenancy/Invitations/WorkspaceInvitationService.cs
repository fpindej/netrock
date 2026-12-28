using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Invitations;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Roles;

namespace MyProject.Infrastructure.Tenancy.Invitations;

/// <summary>
/// Workspace-only invitations, a sibling of owner nominations that never confers ownership.
/// <para>
/// Owner operations start from the request's admitted owner and validated session. Each attempt of the retrying
/// execution strategy begins a fresh READ COMMITTED transaction, binds the workspace, bounds every lock wait and takes,
/// in this order: the owner's account and, on issuance, every account currently using the invited email
/// (<c>FOR KEY SHARE</c>, in <c>Id</c> order), the owner's session (<c>FOR SHARE</c>), the workspace
/// (<c>FOR NO KEY UPDATE</c>, which serializes every workspace write), the owner's membership (<c>FOR SHARE</c>), then
/// the invitation (<c>FOR UPDATE</c>) or the role (<c>FOR KEY SHARE</c>). After the last wait, separate statements
/// reread the session and the owner's authority. Only then does the transaction bind the owner's membership to
/// <c>app.invitation_owner</c>, without which row security hides every pending invitation.
/// </para>
/// <para>
/// Issuance binds the invitation to the one verified account that uses the exact email, if there is one, and
/// otherwise stores an unbound invitation that can never be redeemed. Outcomes, lists and duplicate checks are the
/// same either way, so an owner learns nothing about which accounts exist. Owners never see an account identifier.
/// An existing invitation for the address blocks issuance unless it expired or cannot currently be accepted because its
/// issuing owner or its role changed; either is replaced with a receipt. Removing a member unbinds every invitation
/// bound to that account (<see cref="UnbindRecipientAsync"/>).
/// </para>
/// <para>
/// Acceptance resolves the workspace only from the recipient's own inbox and then runs like
/// <see cref="WorkspaceOwnerAcceptance"/>: it binds the exact invitation to <c>app.invitation</c>, locks the recipient
/// (<c>FOR NO KEY UPDATE</c>, which holds off locks, deletion, stamp and email changes) and the inviting owner's account
/// (<c>FOR KEY SHARE</c>) in <c>Id</c> order, the recipient's session, the workspace, the invitation, the inviter's and
/// any recipient membership in <c>Id</c> order and the role, and decides from state read after the last wait. Every
/// rejection is <see cref="WorkspaceInvitationOutcome.Missing"/>. A success inserts one non-owner membership, its role
/// assignment, deletes the invitation and appends a receipt in the same transaction.
/// </para>
/// </summary>
internal sealed class WorkspaceInvitationService(
    MyProjectDbContext db,
    IUserContext user,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http,
    ILookupNormalizer normalizer) : IWorkspaceInvitations
{
    /// <summary>How long an invitation stays redeemable after issuance.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(72);

    /// <summary>Receipt of a new invitation. Its target is the invitation.</summary>
    internal const string IssuedAction = "workspace_invitation.issued";

    /// <summary>Receipt of an owner's revocation. Its target is the invitation.</summary>
    internal const string RevokedAction = "workspace_invitation.revoked";

    /// <summary>Receipt of an expired invitation replaced by a new one. Its target is the expired invitation.</summary>
    internal const string ExpiredAction = "workspace_invitation.expired";

    /// <summary>Receipt of an acceptance. Its actor is the new membership and its target the invitation.</summary>
    internal const string AcceptedAction = "workspace_invitation.accepted";

    /// <summary>
    /// Receipt of an unexpired invitation replaced by a new one because its issuing owner or its role changed since
    /// issuance, so it could not be accepted. Its target is the replaced invitation.
    /// </summary>
    internal const string InvalidatedAction = "workspace_invitation.invalidated";

    /// <inheritdoc />
    public Task<WorkspaceInvitationIssued> IssueAsync(Guid tenantId, Guid expectedMembershipId, string email,
        Guid? roleId, CancellationToken cancellationToken = default) =>
        IssueAsync(tenantId, expectedMembershipId, email, roleId, null, cancellationToken);

    /// <inheritdoc />
    public async Task<WorkspaceInvitationIssued> IssueAsync(Guid tenantId, Guid expectedMembershipId, string email,
        Guid? roleId, string? roleRevision, CancellationToken cancellationToken)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out var member);
        if (admitted != WorkspaceInvitationOutcome.Success || session is null || member is null)
        {
            return new WorkspaceInvitationIssued(admitted, null);
        }

        if (!TryNormalizeEmail(email, out var normalized) || roleId == Guid.Empty)
        {
            return new WorkspaceInvitationIssued(WorkspaceInvitationOutcome.Invalid, null);
        }

        // Fixed across attempts, so a retried attempt can never store a second invitation or receipt.
        var invitationId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var actor = member.MembershipId;

        var outcome = await OwnerWriteAsync(tenantId, actor, session,
            async ct => await db.Users.Where(u => u.NormalizedEmail == normalized).Select(u => u.Id).ToListAsync(ct),
            async (lockedAccounts, ct) =>
            {
                var accounts = await db.Users
                    .Where(u => u.Id == session.UserId || u.NormalizedEmail == normalized)
                    .Select(u => new
                    {
                        u.Id,
                        u.NormalizedEmail,
                        u.EmailConfirmed,
                        u.InvitedAt,
                        Locked = db.Set<AdministrativeLock>().Any(l => l.UserId == u.Id),
                        RevocationId = db.Set<OwnershipRevocation>()
                            .Where(r => r.UserId == u.Id).Select(r => (Guid?)r.LockId).FirstOrDefault()
                    })
                    .ToListAsync(ct);
                var holders = accounts.Where(a => a.NormalizedEmail == normalized).ToList();

                // Owners may not invite themselves, which tells them nothing about other accounts.
                if (holders.Any(a => a.Id == session.UserId))
                {
                    return WorkspaceInvitationOutcome.Invalid;
                }

                // Bind only to a single verified holder that was locked before the workspace. An unverified, pending or
                // ambiguous address, or one claimed while this attempt waited, stores an unredeemable invitation.
                var recipient = holders is [{ EmailConfirmed: true, InvitedAt: null } holder]
                    && lockedAccounts.Contains(holder.Id)
                    // An invitation sent to an existing member must never become usable after removal.
                    && !await db.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == tenantId && m.UserId == holder.Id, ct)
                    ? holder : null;

                var role = roleId is { } id ? await LockAndReadRoleAsync(tenantId, id, ct) : null;
                if (roleId is not null && role is null)
                {
                    return WorkspaceInvitationOutcome.NotFound;
                }

                // Match direct grants. An invitation issued during a lock cannot restore
                // delegation on unlock. Do not expose the account's status to the inviter.
                if (recipient is { Locked: true } && role?.Permissions.Contains(AppPermissions.WorkspaceMembers.Manage) == true)
                {
                    recipient = null;
                }
                if (role is not null && (roleRevision is not null || role.Permissions.Contains(AppPermissions.WorkspaceMembers.Manage)))
                {
                    var catalog = await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
                    if (roleRevision != WorkspaceRoleReader.Revision(tenantId, catalog))
                    {
                        return WorkspaceInvitationOutcome.Stale;
                    }
                }

                // The name the recipient will be shown, read under the workspace lock.
                var workspaceName = await db.Set<Workspace>().Where(w => w.Id == tenantId).Select(w => w.Name)
                    .SingleAsync(ct);
                await DirectoryTransaction.BindInvitationOwnerAsync(db, tenantId, actor, ct);
                var now = timeProvider.GetUtcNow().UtcDateTime;

                // An expired invitation no longer blocks the address. Lock it first, as a revocation would.
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceInvitations" WHERE "TenantId" = {tenantId} AND "NormalizedEmail" = {normalized}
                    FOR UPDATE
                    """, ct);
                var existing = await db.Set<WorkspaceInvitation>().AsNoTracking()
                    .SingleOrDefaultAsync(i => i.TenantId == tenantId && i.NormalizedEmail == normalized, ct);
                if (existing is not null)
                {
                    // Only workspace state decides: whether the invitation is bound, or to whom, never does.
                    var expired = existing.ExpiresAt <= now;
                    if (!expired && !await IsOrphanedAsync(existing, ct))
                    {
                        return WorkspaceInvitationOutcome.Duplicate;
                    }

                    await DeleteLockedAsync(tenantId, existing.Id, ct);
                    await db.AppendWorkspaceAuditAsync(tenantId, Guid.NewGuid(), actor,
                        expired ? ExpiredAction : InvalidatedAction, now, ct, existing.Id);
                }

                var inserted = await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO auth."WorkspaceInvitations" ("TenantId", "Id", "NormalizedEmail", "RecipientUserId",
                        "ExpectedRevocationId", "InviterMembershipId", "WorkspaceName", "RoleId", "RoleName", "RoleRank",
                        "RolePermissions", "CreatedAt", "ExpiresAt")
                    VALUES ({tenantId}, {invitationId}, {normalized}, {recipient?.Id}::uuid, {recipient?.RevocationId}::uuid,
                        {actor}, {workspaceName}, {role?.Id}::uuid, {role?.Name}::text, {role?.Rank}::integer,
                        {role?.Permissions}::text[], {now}, {now.Add(Lifetime)})
                    """, ct);
                if (inserted != 1)
                {
                    throw new InvalidOperationException("The workspace invitation was not stored.");
                }

                await db.AppendWorkspaceAuditAsync(tenantId, receiptId, actor, IssuedAction, now, ct, invitationId);
                return null;
            }, cancellationToken);

        return new WorkspaceInvitationIssued(outcome,
            outcome == WorkspaceInvitationOutcome.Success ? invitationId : null);
    }

    /// <inheritdoc />
    public async Task<WorkspaceInvitationList> ListAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out _);
        if (admitted != WorkspaceInvitationOutcome.Success || session is null)
        {
            return new WorkspaceInvitationList(admitted, []);
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (authority, ct) =>
        {
            var decision = Decide(authority, tenantId, session.UserId, expectedMembershipId);
            if (decision != WorkspaceInvitationOutcome.Success || authority is null)
            {
                return new WorkspaceInvitationList(decision, []);
            }

            await DirectoryTransaction.BindInvitationOwnerAsync(db, tenantId, authority.MembershipId, ct);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var invitations = await db.Set<WorkspaceInvitation>()
                .Where(i => i.TenantId == tenantId && i.ExpiresAt > now)
                .OrderBy(i => i.ExpiresAt).ThenBy(i => i.Id)
                .Select(i => new PendingWorkspaceInvitation(i.Id, i.NormalizedEmail, i.RoleId, i.RoleName, i.ExpiresAt))
                .ToListAsync(ct);
            return new WorkspaceInvitationList(WorkspaceInvitationOutcome.Success, invitations);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WorkspaceInvitationOutcome> RevokeAsync(Guid tenantId, Guid expectedMembershipId,
        Guid invitationId, CancellationToken cancellationToken = default)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out var member);
        if (admitted != WorkspaceInvitationOutcome.Success || session is null || member is null)
        {
            return admitted;
        }

        if (invitationId == Guid.Empty)
        {
            return WorkspaceInvitationOutcome.NotFound;
        }

        var receiptId = Guid.NewGuid();
        var actor = member.MembershipId;
        return await OwnerWriteAsync(tenantId, actor, session, null, async (_, ct) =>
        {
            await DirectoryTransaction.BindInvitationOwnerAsync(db, tenantId, actor, ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."WorkspaceInvitations" WHERE "TenantId" = {tenantId} AND "Id" = {invitationId}
                FOR UPDATE
                """, ct);
            if (!await db.Set<WorkspaceInvitation>().AnyAsync(i => i.TenantId == tenantId && i.Id == invitationId, ct))
            {
                return WorkspaceInvitationOutcome.NotFound;
            }

            await DeleteLockedAsync(tenantId, invitationId, ct);
            await db.AppendWorkspaceAuditAsync(tenantId, receiptId, actor, RevokedAction,
                timeProvider.GetUtcNow().UtcDateTime, ct, invitationId);
            return null;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReceivedWorkspaceInvitation>> ListMineAsync(
        CancellationToken cancellationToken = default)
    {
        var accountId = user.AuthenticatedUserId;
        if (accountId == Guid.Empty)
        {
            return [];
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        return await ReadAccountAsync(accountId, ct => (
                from invitation in db.Set<WorkspaceInvitation>()
                join account in db.Users on invitation.RecipientUserId equals account.Id
                where invitation.RecipientUserId == accountId && invitation.ExpiresAt > now
                      && db.Set<WorkspaceInstallation>().Any(i => i.Multiple || i.DefaultWorkspaceId == invitation.TenantId)
                      && account.EmailConfirmed && account.InvitedAt == null
                      && account.NormalizedEmail == invitation.NormalizedEmail
                      && !db.Set<AdministrativeLock>().Any(l => l.UserId == accountId)
                      && invitation.ExpectedRevocationId == db.Set<OwnershipRevocation>()
                          .Where(r => r.UserId == accountId).Select(r => (Guid?)r.LockId).FirstOrDefault()
                      && !db.Set<WorkspaceMembership>()
                          .Any(m => m.TenantId == invitation.TenantId && m.UserId == accountId)
                orderby invitation.ExpiresAt, invitation.Id
                select new ReceivedWorkspaceInvitation(invitation.Id, invitation.TenantId, invitation.WorkspaceName,
                    invitation.RoleId, invitation.RoleName, invitation.ExpiresAt))
            .ToListAsync(ct), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WorkspaceInvitationOutcome> AcceptAsync(Guid invitationId, WorkspaceInvitationConsent consent,
        CancellationToken cancellationToken = default)
    {
        if (invitationId == Guid.Empty || consent is null || consent.TenantId == Guid.Empty || consent.RoleId == Guid.Empty
            || http.HttpContext?.Features.Get<ValidatedSession>() is not { } session
            || session.UserId != user.AuthenticatedUserId || session.UserId == Guid.Empty
            || session.SessionId == Guid.Empty)
        {
            return WorkspaceInvitationOutcome.Missing;
        }

        // Resolve the workspace only from the recipient's inbox. End that read-only account
        // transaction before entering a workspace transaction and revalidating under lock.
        var tenants = await ReadAccountAsync(session.UserId, ct => db.Set<WorkspaceInvitation>()
            .Where(i => i.RecipientUserId == session.UserId && i.Id == invitationId)
            .Select(i => i.TenantId).Take(2).ToListAsync(ct), cancellationToken);
        if (tenants is not [var tenantId] || tenantId != consent.TenantId)
        {
            return WorkspaceInvitationOutcome.Missing;
        }

        RequireOwnTransaction();
        // Fixed across attempts, used only when the acceptance commits.
        var membershipId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var recipientId = session.UserId;

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            try
            {
                return await AttemptAsync(ct);
            }
            catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
            {
                // The attempt rolled back before any commit, so the caller may repeat the request.
                return WorkspaceInvitationOutcome.Busy;
            }
        }, cancellationToken);

        async Task<WorkspaceInvitationOutcome> AttemptAsync(CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await DirectoryTransaction.BindInvitationRedemptionAsync(db, tenantId, invitationId, ct);
            await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);

            // Unlocked, only to know which inviting account to lock. Rechecked below after every wait.
            var inviter = await (
                    from i in db.Set<WorkspaceInvitation>()
                    join m in db.Set<WorkspaceMembership>()
                        on new { i.TenantId, Id = i.InviterMembershipId } equals new { m.TenantId, m.Id }
                    where i.TenantId == tenantId && i.Id == invitationId
                    select new { m.UserId, i.RoleId })
                .SingleOrDefaultAsync(ct);
            if (inviter is null || inviter.UserId == recipientId)
            {
                return WorkspaceInvitationOutcome.Missing;
            }

            // Account rows in Id order: uuid order is the ordinal order of the lowercase canonical text.
            if (string.CompareOrdinal(recipientId.ToString("D"), inviter.UserId.ToString("D")) < 0)
            {
                await LockRecipientAsync(ct);
                await LockInviterAsync(ct);
            }
            else
            {
                await LockInviterAsync(ct);
                await LockRecipientAsync(ct);
            }

            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {session.SessionId} FOR SHARE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."WorkspaceInvitations" WHERE "TenantId" = {tenantId} AND "Id" = {invitationId}
                FOR UPDATE
                """, ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."WorkspaceMemberships"
                WHERE "TenantId" = {tenantId}
                  AND ("UserId" = {recipientId} OR "Id" = (
                      SELECT "InviterMembershipId" FROM auth."WorkspaceInvitations"
                      WHERE "TenantId" = {tenantId} AND "Id" = {invitationId}))
                ORDER BY "Id" FOR SHARE
                """, ct);
            if (inviter.RoleId is { } lockedRole)
            {
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceRoles" WHERE "TenantId" = {tenantId} AND "Id" = {lockedRole} FOR SHARE
                    """, ct);
            }

            if (!await db.IsSessionCurrentAsync(session, timeProvider, ct))
            {
                return WorkspaceInvitationOutcome.Missing;
            }

            var recipient = await db.Users
                .Where(u => u.Id == recipientId)
                .Select(u => new
                {
                    u.EmailConfirmed,
                    u.InvitedAt,
                    u.NormalizedEmail,
                    RevocationId = db.Set<OwnershipRevocation>()
                        .Where(r => r.UserId == u.Id).Select(r => (Guid?)r.LockId).FirstOrDefault()
                })
                .SingleOrDefaultAsync(ct);
            var invitation = await db.Set<WorkspaceInvitation>().AsNoTracking()
                .SingleOrDefaultAsync(i => i.TenantId == tenantId && i.Id == invitationId, ct);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (recipient is not { EmailConfirmed: true, InvitedAt: null } || invitation is null
                || invitation.RecipientUserId != recipientId || invitation.ExpiresAt <= now
                || !string.Equals(invitation.NormalizedEmail, recipient.NormalizedEmail, StringComparison.Ordinal)
                || invitation.ExpectedRevocationId != recipient.RevocationId
                || invitation.TenantId != consent.TenantId || invitation.RoleId != consent.RoleId
                || invitation.RoleId != inviter.RoleId)
            {
                return WorkspaceInvitationOutcome.Missing;
            }

            // The inviting owner must still hold exactly the owner membership that issued the invitation, in an active,
            // unfrozen workspace, with an unlocked account.
            var inviterAuthority = await db.ReadBoundWorkspaceAuthorityAsync(inviter.UserId, tenantId, ct);
            if (inviterAuthority is not { IsOwner: true } || inviterAuthority.TenantId != tenantId
                || inviterAuthority.UserId != inviter.UserId
                || inviterAuthority.MembershipId != invitation.InviterMembershipId)
            {
                return WorkspaceInvitationOutcome.Missing;
            }

            // Never overwrite, reinstate or duplicate a membership, suspended or not.
            if (await db.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == tenantId && m.UserId == recipientId, ct))
            {
                return WorkspaceInvitationOutcome.Missing;
            }

            if (!await RoleMatchesSnapshotAsync(invitation, ct))
            {
                return WorkspaceInvitationOutcome.Missing;
            }

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceMemberships"
                    ("TenantId", "Id", "UserId", "Owner", "OwnerApprovedAfterLockId", "Suspended")
                VALUES ({tenantId}, {membershipId}, {recipientId}, false, NULL, false)
                """, ct);
            if (invitation.RoleId is { } grantedRole)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO auth."WorkspaceRoleAssignments" ("TenantId", "MembershipId", "RoleId", "DelegationApprovedAfterLockId")
                    VALUES ({tenantId}, {membershipId}, {grantedRole}, {invitation.ExpectedRevocationId})
                    """, ct);
            }

            // A policy or trigger may suppress a write. Do not consume the invitation or record an acceptance unless
            // exactly the invited membership and role now exist.
            var stored = await db.Set<WorkspaceMembership>()
                .Where(m => m.TenantId == tenantId && m.UserId == recipientId)
                .Select(m => new
                {
                    m.Id,
                    m.IsOwner,
                    m.IsSuspended,
                    m.OwnerApprovedAfterLockId,
                    Roles = db.Set<WorkspaceRoleAssignment>()
                        .Where(a => a.TenantId == m.TenantId && a.MembershipId == m.Id)
                        .Select(a => a.RoleId).ToList()
                })
                .ToListAsync(ct);
            if (stored is not [{ IsOwner: false, IsSuspended: false, OwnerApprovedAfterLockId: null } membership]
                || membership.Id != membershipId
                || !membership.Roles.SequenceEqual(invitation.RoleId is { } expected ? [expected] : []))
            {
                throw new InvalidOperationException("The accepted membership was not stored.");
            }

            await DeleteLockedAsync(tenantId, invitationId, ct);
            await db.AppendWorkspaceAuditAsync(tenantId, receiptId, membershipId, AcceptedAction, now, ct, invitationId);

            try
            {
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                // Not transient by type, so the execution strategy never repeats a write that may have committed.
                throw new WorkspaceWriteOutcomeUnknownException(exception);
            }

            return WorkspaceInvitationOutcome.Success;

            Task LockRecipientAsync(CancellationToken token) => db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = {recipientId} FOR NO KEY UPDATE""", token);

            Task LockInviterAsync(CancellationToken token) => db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = {inviter.UserId} FOR KEY SHARE""", token);
        }
    }

    /// <summary>
    /// Unbinds, inside the caller's owner-authorized workspace write, every invitation of the workspace bound to
    /// <paramref name="userId"/>, whatever its address, expiry or issuance time. A removed member therefore cannot rejoin
    /// through an invitation that predates the membership or that was sent to an address the account used before.
    /// <para>
    /// Each row is deleted and reinserted with the same identity, address, inviter, role snapshot and deadlines but no
    /// recipient or expected revocation, because row security refuses every update. Like deleting the account, this
    /// unbinds without changing what owners see. Owners see the same list and
    /// duplicate checks before and after, so the removal never reveals which addresses belonged to the removed account,
    /// and no per-invitation receipt is written: the membership removal receipt records the decision.
    /// </para>
    /// </summary>
    /// <param name="db">A context whose open transaction is bound to <paramref name="tenantId"/> and holds the workspace lock.</param>
    /// <param name="tenantId">The workspace.</param>
    /// <param name="ownerMembershipId">The acting owner membership, revalidated by the caller in this transaction.</param>
    /// <param name="userId">The account whose membership is being removed.</param>
    /// <param name="ct">Cancels the statements.</param>
    internal static async Task UnbindRecipientAsync(MyProjectDbContext db, Guid tenantId, Guid ownerMembershipId,
        Guid userId, CancellationToken ct)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A recipient account is required.", nameof(userId));
        }

        await DirectoryTransaction.BindInvitationOwnerAsync(db, tenantId, ownerMembershipId, ct);
        var ids = await db.Set<WorkspaceInvitation>()
            .FromSql($"""
                SELECT * FROM auth."WorkspaceInvitations" WHERE "TenantId" = {tenantId} AND "RecipientUserId" = {userId}
                ORDER BY "Id" FOR UPDATE
                """)
            .Select(i => i.Id)
            .ToArrayAsync(ct);

        // The lock above holds the table against policy DDL. A restrictive policy could hide a bound row from it.
        if (await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (
                SELECT FROM pg_catalog.pg_policy
                WHERE polrelid = 'auth."WorkspaceInvitations"'::regclass AND NOT polpermissive
            ) AS "Value"
            """).SingleAsync(ct))
        {
            throw new InvalidOperationException("Cannot unbind every workspace invitation under a restrictive policy.");
        }

        if (ids.Length > 0)
        {
            // Keep the address and grant snapshot inside PostgreSQL. Reinsert all locked rows in one statement.
            var inserted = await db.Database.ExecuteSqlAsync($"""
                WITH removed AS (
                    DELETE FROM auth."WorkspaceInvitations"
                    WHERE "TenantId" = {tenantId} AND "RecipientUserId" = {userId} AND "Id" = ANY({ids})
                    RETURNING *
                )
                INSERT INTO auth."WorkspaceInvitations" ("TenantId", "Id", "NormalizedEmail", "RecipientUserId",
                    "ExpectedRevocationId", "InviterMembershipId", "WorkspaceName", "RoleId", "RoleName", "RoleRank",
                    "RolePermissions", "CreatedAt", "ExpiresAt")
                SELECT "TenantId", "Id", "NormalizedEmail", NULL, NULL, "InviterMembershipId", "WorkspaceName",
                    "RoleId", "RoleName", "RoleRank", "RolePermissions", "CreatedAt", "ExpiresAt"
                FROM removed
                """, ct);
            if (inserted != ids.Length)
            {
                throw new InvalidOperationException("The locked workspace invitations were not replaced.");
            }

            if (await db.Set<WorkspaceInvitation>()
                    .CountAsync(i => i.TenantId == tenantId && ids.Contains(i.Id) && i.RecipientUserId == null, ct)
                != ids.Length)
            {
                throw new InvalidOperationException("The workspace invitations were not unbound.");
            }
        }

        if (await db.Set<WorkspaceInvitation>().AnyAsync(i => i.TenantId == tenantId && i.RecipientUserId == userId, ct))
        {
            throw new InvalidOperationException("A workspace invitation is still bound to the removed account.");
        }
    }

    /// <summary>
    /// Whether an unexpired invitation is invalid for reasons the member list already shows owners: its
    /// issuing membership is no longer a stored, unsuspended owner, or its role no longer matches the snapshot the
    /// recipient would consent to. Both change only under the workspace lock this transaction holds. Never considers
    /// the recipient or any account state (locks, revocations), so replacing it discloses nothing about accounts.
    /// </summary>
    private async Task<bool> IsOrphanedAsync(WorkspaceInvitation invitation, CancellationToken ct) =>
        !await db.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == invitation.TenantId
            && m.Id == invitation.InviterMembershipId && m.IsOwner && !m.IsSuspended, ct)
        || !await RoleMatchesSnapshotAsync(invitation, ct);

    /// <summary>Whether the invitation's role still has the name, rank and effective grants it was issued with.</summary>
    private async Task<bool> RoleMatchesSnapshotAsync(WorkspaceInvitation invitation, CancellationToken ct)
    {
        if (invitation.RoleId is not { } roleId)
        {
            return true;
        }

        var role = await ReadRoleAsync(invitation.TenantId, roleId, ct);
        return role is not null && string.Equals(role.Name, invitation.RoleName, StringComparison.Ordinal)
            && role.Rank == invitation.RoleRank
            && role.Permissions.SequenceEqual(invitation.RolePermissions ?? [], StringComparer.Ordinal);
    }

    /// <summary>
    /// Runs one owner write. A step returns null to commit, or a rejection, which rolls back the attempt. The rejection
    /// is reported only after the owner was revalidated in the same transaction.
    /// </summary>
    /// <param name="tenantId">The routed workspace.</param>
    /// <param name="actor">The admitted owner membership.</param>
    /// <param name="session">The current request's validated session.</param>
    /// <param name="referencedAccounts">
    /// Reads, without locks, the accounts a new row may reference. They are locked with the actor's account.
    /// </param>
    /// <param name="step">The change, given the account identifiers that were locked.</param>
    /// <param name="cancellationToken">Cancels waits before commit.</param>
    private async Task<WorkspaceInvitationOutcome> OwnerWriteAsync(Guid tenantId, Guid actor, ValidatedSession session,
        Func<CancellationToken, Task<List<Guid>>>? referencedAccounts,
        Func<IReadOnlySet<Guid>, CancellationToken, Task<WorkspaceInvitationOutcome?>> step,
        CancellationToken cancellationToken)
    {
        WorkspaceInvitationOutcome? rejection = null;
        var outcome = await db.ExecuteWorkspaceWriteAsync(tenantId, actor, session, timeProvider,
            authority => authority.IsOwner, referencedAccounts, async (locked, ct) =>
            {
                rejection = await step(locked, ct);
                return rejection is null;
            }, cancellationToken);
        return outcome switch
        {
            WorkspaceWriteOutcome.Success => WorkspaceInvitationOutcome.Success,
            WorkspaceWriteOutcome.Forbidden => WorkspaceInvitationOutcome.Forbidden,
            WorkspaceWriteOutcome.Missing => rejection ?? WorkspaceInvitationOutcome.Missing,
            WorkspaceWriteOutcome.Busy => WorkspaceInvitationOutcome.Busy,
            _ => throw new InvalidOperationException("Unknown workspace write outcome.")
        };
    }

    /// <summary>The request-entry check shared by every owner operation. Revalidated later inside the transaction.</summary>
    private WorkspaceInvitationOutcome Admit(Guid tenantId, Guid expectedMembershipId, out ValidatedSession? session,
        out WorkspaceAuthority? member)
    {
        session = http.HttpContext?.Features.Get<ValidatedSession>();
        member = admission.Authority;
        return session is null || session.UserId == Guid.Empty || session.SessionId == Guid.Empty
            ? WorkspaceInvitationOutcome.Missing
            : Decide(member, tenantId, session.UserId, expectedMembershipId);
    }

    private static WorkspaceInvitationOutcome Decide(WorkspaceAuthority? authority, Guid tenantId, Guid userId,
        Guid expectedMembershipId)
    {
        if (authority is null || authority.TenantId != tenantId || authority.UserId != userId)
        {
            return WorkspaceInvitationOutcome.Missing;
        }

        return authority.IsOwner && authority.MembershipId == expectedMembershipId
            ? WorkspaceInvitationOutcome.Success
            : WorkspaceInvitationOutcome.Forbidden;
    }

    private void RequireOwnTransaction()
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Workspace invitations need a relational database and their own transaction.");
        }
    }

    /// <summary>
    /// One read-only account-scoped snapshot, as the workspace directory reads the inbox. The non-relational test
    /// provider has no scope to bind and reads directly; every other operation requires PostgreSQL.
    /// </summary>
    private async Task<List<T>> ReadAccountAsync<T>(Guid accountId, Func<CancellationToken, Task<List<T>>> load,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational())
        {
            return await load(cancellationToken);
        }

        RequireOwnTransaction();
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await DirectoryTransaction.BindAccountReadAsync(db, accountId, ct);
            var results = await load(ct);
            await transaction.CommitAsync(ct);
            return results;
        }, cancellationToken);
    }

    private async Task DeleteLockedAsync(Guid tenantId, Guid invitationId, CancellationToken ct)
    {
        if (await db.Set<WorkspaceInvitation>()
                .Where(i => i.TenantId == tenantId && i.Id == invitationId)
                .ExecuteDeleteAsync(ct) != 1)
        {
            throw new InvalidOperationException("The locked workspace invitation was not removed.");
        }
    }

    /// <summary>Locks a role of the workspace against deletion, then reads it from a fresh statement.</summary>
    private async Task<RoleSnapshot?> LockAndReadRoleAsync(Guid tenantId, Guid roleId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM auth."WorkspaceRoles" WHERE "TenantId" = {tenantId} AND "Id" = {roleId} FOR KEY SHARE
            """, ct);
        return await ReadRoleAsync(tenantId, roleId, ct);
    }

    /// <summary>
    /// The role's name, rank and effective workspace grants in ordinal order, read through the shared role reader so an
    /// inert stored code is never snapshotted or compared.
    /// </summary>
    private async Task<RoleSnapshot?> ReadRoleAsync(Guid tenantId, Guid roleId, CancellationToken ct) =>
        (await WorkspaceRoleReader.LoadAsync(db, tenantId, roleId, ct)).SingleOrDefault() is { } role
            ? new RoleSnapshot(role.Id, role.Name, role.Rank, role.Permissions.ToArray())
            : null;

    /// <summary>Normalizes an exact address the way account emails are normalized. Never trims or rewrites it.</summary>
    private bool TryNormalizeEmail(string? email, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(email) || email.Length > WorkspaceInvitationConfiguration.MaxEmailLength
            || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || email.IndexOf('@') is var at && (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1))
        {
            return false;
        }

        normalized = normalizer.NormalizeEmail(email);
        return normalized.Length is > 0 and <= WorkspaceInvitationConfiguration.MaxEmailLength;
    }

    private sealed record RoleSnapshot(Guid Id, string Name, int Rank, string[] Permissions);
}
