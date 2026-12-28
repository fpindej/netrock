using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Members;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Invitations;
using MyProject.Infrastructure.Tenancy.Roles;
using MyProject.Shared;

namespace MyProject.Infrastructure.Tenancy.Members;

/// <summary>
/// Workspace administration. Every operation starts from the request's admitted administrator and its
/// validated session, then revalidates that exact membership inside its own workspace-bound transaction: reads in one
/// read-only snapshot, writes through <see cref="WorkspaceWriteTransaction"/> under the workspace lock that serializes
/// every workspace write. A write then locks the target membership (<c>FOR UPDATE</c>, which waits for the target's
/// own in-flight writes and for an account deletion), rereads it, refuses owners and the caller's own membership,
/// compares it with the caller's view and commits its receipt with the change. A role change that adds a grant also
/// requires the member's account to be verified at grant time (see <see cref="IsVerifiedAccountAsync"/>); removals
/// never do. Nothing here changes an account, its sessions or security stamp: workspace authority is reread on every
/// request and every write. Removal also unbinds
/// every invitation of the workspace bound to the removed account in the same transaction
/// (<see cref="WorkspaceInvitationService.UnbindRecipientAsync"/>), so no earlier invitation can readmit it.
/// </summary>
internal sealed class WorkspaceMemberService(
    MyProjectDbContext db,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http) : IWorkspaceMembers
{
    /// <inheritdoc />
    public async Task<WorkspaceMemberList> ListAsync(Guid tenantId, Guid expectedMembershipId, int pageNumber,
        int pageSize, CancellationToken cancellationToken = default)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out _);
        if (admitted == WorkspaceMemberOutcome.Success
            && (pageNumber < 1 || pageSize is < 1 or > WorkspaceMemberLimits.MaxPageSize
                || (long)(pageNumber - 1) * pageSize > int.MaxValue))
        {
            admitted = WorkspaceMemberOutcome.Invalid;
        }

        if (admitted != WorkspaceMemberOutcome.Success || session is null)
        {
            return new WorkspaceMemberList(admitted, [], 0, pageNumber, pageSize);
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (authority, ct) =>
        {
            var decision = Decide(authority, tenantId, session.UserId, expectedMembershipId);
            if (decision != WorkspaceMemberOutcome.Success || authority is null)
            {
                return new WorkspaceMemberList(decision, [], 0, pageNumber, pageSize);
            }

            var memberships = db.Set<WorkspaceMembership>().AsNoTracking().Where(m => m.TenantId == tenantId);
            var total = await memberships.CountAsync(ct);
            var rows = await (
                    from m in memberships
                    join u in db.Users on m.UserId equals u.Id
                    let verified = u.EmailConfirmed && u.InvitedAt == null
                    orderby m.IsOwner descending, m.Id
                    select new
                    {
                        m.Id,
                        Email = verified ? u.Email : null,
                        Verified = verified,
                        m.IsOwner,
                        m.IsSuspended,
                        m.SuspendedByDelegate,
                        Roles = db.Set<WorkspaceRoleAssignment>()
                            .Where(a => a.TenantId == tenantId && a.MembershipId == m.Id)
                            .Select(a => a.RoleId)
                            .ToList()
                    })
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            var catalog = authority.IsOwner ? [] : await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
            var delegation = new WorkspaceDelegation(authority, catalog);
            var protectedIds = authority.IsOwner ? [] : await ProtectedMembershipsAsync(tenantId, ct);
            if (!authority.IsOwner)
            {
                await WorkspaceRoleReader.RequireCompleteCatalogAsync(db, ct);
            }
            var members = rows.Select(r =>
            {
                var reason = delegation.MemberLock(r.Id, r.IsOwner, protectedIds.Contains(r.Id) || (r.IsSuspended && !r.SuspendedByDelegate), r.Roles);
                return new WorkspaceMemberView(r.Id, r.Email is null ? null : PiiMasker.MaskEmail(r.Email),
                    r.IsOwner, r.IsSuspended, r.Roles.Order().ToArray(), reason is null, reason is null && r.Verified, reason);
            }).ToList();
            return new WorkspaceMemberList(WorkspaceMemberOutcome.Success, members, total, pageNumber, pageSize);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<WorkspaceMemberOutcome> SetRolesAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, IReadOnlyList<Guid> roleIds, CancellationToken cancellationToken = default)
    {
        if (!TryRoles(roleIds, out var requested) || !IsState(expected))
        {
            return Task.FromResult(Rejected(tenantId, expectedMembershipId));
        }

        return WriteAsync(tenantId, expectedMembershipId, membershipId, expected, Change.Roles, requested, async (current, _, audit, ct) =>
        {
            if (SameRoles(current.RoleIds, requested))
            {
                return null;
            }
            if (!Matches(current, expected))
            {
                return WorkspaceMemberOutcome.Stale;
            }
            if (requested.Except(current.RoleIds).Any() && !await IsVerifiedAccountAsync(current.UserId, ct))
            {
                return WorkspaceMemberOutcome.VerificationRequired;
            }

            await ReplaceAssignmentsAsync(tenantId, membershipId, current.UserId, current.RoleIds, requested, ct);
            await audit("workspace_member.roles_changed", ct);
            return null;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<WorkspaceMemberOutcome> SuspendAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, CancellationToken cancellationToken = default) =>
        SetSuspendedAsync(tenantId, expectedMembershipId, membershipId, expected, true, cancellationToken);

    /// <inheritdoc />
    public Task<WorkspaceMemberOutcome> ResumeAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, CancellationToken cancellationToken = default) =>
        SetSuspendedAsync(tenantId, expectedMembershipId, membershipId, expected, false, cancellationToken);

    /// <inheritdoc />
    public Task<WorkspaceMemberOutcome> RemoveAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, CancellationToken cancellationToken = default)
    {
        if (!IsState(expected))
        {
            return Task.FromResult(Rejected(tenantId, expectedMembershipId));
        }

        return WriteAsync(tenantId, expectedMembershipId, membershipId, expected, Change.Remove, [], async (current, actor, audit, ct) =>
        {
            if (!Matches(current, expected))
            {
                return WorkspaceMemberOutcome.Stale;
            }

            // Before the membership goes, while the account still holds it: an invitation bound to this account, sent
            // before it joined or to an address it used earlier, must never readmit it.
            await WorkspaceInvitationService.UnbindRecipientAsync(db, tenantId, actor.MembershipId, current.UserId, ct);

            // The assignment foreign key cascades as a referential action, which row security does not filter, so
            // assignments hidden from this login go with the membership instead of surviving it.
            var deleted = await db.Set<WorkspaceMembership>()
                .Where(m => m.TenantId == tenantId && m.Id == membershipId && !m.IsOwner)
                .ExecuteDeleteAsync(ct);
            if (deleted != 1
                || await db.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == tenantId && m.Id == membershipId, ct)
                || await db.Set<WorkspaceRoleAssignment>().AnyAsync(a => a.TenantId == tenantId && a.MembershipId == membershipId, ct))
            {
                throw new InvalidOperationException("The locked workspace membership was not removed.");
            }

            await audit("workspace_member.removed", ct);
            return null;
        }, cancellationToken);
    }

    private Task<WorkspaceMemberOutcome> SetSuspendedAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, bool suspended, CancellationToken cancellationToken)
    {
        if (!IsState(expected))
        {
            return Task.FromResult(Rejected(tenantId, expectedMembershipId));
        }

        return WriteAsync(tenantId, expectedMembershipId, membershipId, expected, Change.Suspension, [], async (current, actor, audit, ct) =>
        {
            // A repeated request after a lost response finds its own result and records nothing new.
            if (current.IsSuspended == suspended)
            {
                return null;
            }

            if (!Matches(current, expected))
            {
                return WorkspaceMemberOutcome.Stale;
            }

            var changed = await db.Set<WorkspaceMembership>()
                .Where(m => m.TenantId == tenantId && m.Id == membershipId && !m.IsOwner && m.IsSuspended != suspended)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, suspended)
                    .SetProperty(m => m.SuspendedByDelegate, suspended && !actor.IsOwner), ct);
            if (changed != 1
                || !await db.Set<WorkspaceMembership>().AnyAsync(m =>
                    m.TenantId == tenantId && m.Id == membershipId && !m.IsOwner && m.IsSuspended == suspended && m.SuspendedByDelegate == (suspended && !actor.IsOwner), ct))
            {
                throw new InvalidOperationException("The locked workspace membership was not updated.");
            }

            await audit(suspended ? "workspace_member.suspended" : "workspace_member.resumed", ct);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Whether the member's account is verified (confirmed address, no pending invitation) at grant time. Holds the
    /// account row <c>FOR SHARE</c> until the commit, so a change to its verification is ordered before or after the
    /// grant. <c>NOWAIT</c>, because the workspace and target locks are already held and accounts are locked before them
    /// everywhere else: a busy account row fails the attempt as busy instead of waiting out of order. A missing or
    /// hidden account is not verified.
    /// </summary>
    private async Task<bool> IsVerifiedAccountAsync(Guid userId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM auth."Users" WHERE "Id" = {userId} FOR SHARE NOWAIT""", ct);
        return await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.EmailConfirmed && u.InvitedAt == null, ct);
    }

    /// <summary>Write only the difference and verify the resulting local grants before recording success.</summary>
    private async Task ReplaceAssignmentsAsync(Guid tenantId, Guid membershipId, Guid userId, IReadOnlyList<Guid> current,
        Guid[] requested, CancellationToken ct)
    {
        var remove = current.Except(requested).ToArray();
        var add = requested.Except(current).ToArray();
        if (remove.Length > 0 && await db.Set<WorkspaceRoleAssignment>()
                .Where(a => a.TenantId == tenantId && a.MembershipId == membershipId && remove.Contains(a.RoleId))
                .ExecuteDeleteAsync(ct) != remove.Length)
        {
            throw new InvalidOperationException("Could not remove every revoked workspace role.");
        }
        if (add.Length > 0)
        {
            // Only new assignments acknowledge an incident. The account is locked FOR SHARE
            // by IsVerifiedAccountAsync. An assignment during a lock cannot restore delegation.
            var incident = await db.Set<OwnershipRevocation>().Where(r => r.UserId == userId
                    && !db.Set<AdministrativeLock>().Any(l => l.UserId == userId))
                .Select(r => (Guid?)r.LockId).SingleOrDefaultAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceRoleAssignments" ("TenantId", "MembershipId", "RoleId", "DelegationApprovedAfterLockId")
                SELECT {tenantId}, {membershipId}, unnest({add}::uuid[]), {incident}
                """, ct);
        }
        if (!SameRoles(await ReadRolesAsync(tenantId, membershipId, ct), requested))
        {
            throw new InvalidOperationException("The workspace roles do not match the requested change.");
        }
    }

    private enum Change { Roles, Suspension, Remove }

    /// <summary>
    /// Runs <paramref name="step"/> under the workspace write transaction for the admitted administrator, after locking and
    /// rereading the target. A step receives the target, the revalidated acting membership and a receipt callback,
    /// and returns null to commit, or a rejection, which rolls back the attempt and is reported instead of the helper's
    /// missing outcome. Its receipt callback reuses one identifier on every attempt.
    /// </summary>
    private async Task<WorkspaceMemberOutcome> WriteAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, Change change, Guid[] requested,
        Func<TargetState, WorkspaceAuthority, Func<string, CancellationToken, Task>, CancellationToken, Task<WorkspaceMemberOutcome?>> step,
        CancellationToken cancellationToken)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out var member);
        if (admitted != WorkspaceMemberOutcome.Success || session is null || member is null)
        {
            return admitted;
        }

        // Removal unbinds invitations and permanently deletes assignments. It remains an owner operation.
        if (change == Change.Remove && !member.IsOwner)
        {
            return WorkspaceMemberOutcome.Forbidden;
        }
        var actor = member.MembershipId;
        if (membershipId == Guid.Empty)
        {
            return WorkspaceMemberOutcome.NotFound;
        }

        // Set only as the last action of a rejecting step, so a retried attempt never inherits it.
        WorkspaceMemberOutcome? rejection = null;
        var eventId = Guid.NewGuid();
        var outcome = await db.ExecuteGovernanceWriteAsync(tenantId, actor, session, timeProvider,
            authority => authority.IsOwner == member.IsOwner && (change == Change.Remove ? authority.IsOwner : authority.CanManageMembers),
            async (authority, ct) =>
            {
                var result = await LockedStepAsync(authority, ct);
                rejection = result;
                return result is null;
            }, cancellationToken);

        return outcome switch
        {
            WorkspaceWriteOutcome.Success => WorkspaceMemberOutcome.Success,
            WorkspaceWriteOutcome.Missing => rejection ?? WorkspaceMemberOutcome.Missing,
            WorkspaceWriteOutcome.Forbidden => WorkspaceMemberOutcome.Forbidden,
            WorkspaceWriteOutcome.Busy => WorkspaceMemberOutcome.Busy,
            _ => throw new InvalidOperationException("Unknown workspace write outcome.")
        };

        async Task<WorkspaceMemberOutcome?> LockedStepAsync(WorkspaceAuthority authority, CancellationToken ct)
        {
            // The caller's own membership is held FOR SHARE by the transaction; never manage it.
            if (membershipId == actor)
            {
                return WorkspaceMemberOutcome.Protected;
            }

            var current = await LockAndReadAsync(tenantId, membershipId, ct);
            if (current is null)
            {
                return WorkspaceMemberOutcome.NotFound;
            }

            // The stored flag, not recoverability: a revoked or suspended owner stays out of reach.
            if (current.IsOwner)
            {
                return WorkspaceMemberOutcome.Protected;
            }

            if (!authority.IsOwner || expected.RoleRevision is not null || change == Change.Roles)
            {
                var catalog = await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
                var delegation = new WorkspaceDelegation(authority, catalog);
                var protectedMembership = !authority.IsOwner && ((current.IsSuspended && !current.SuspendedByDelegate)
                    || (await ProtectedMembershipsAsync(tenantId, ct)).Contains(membershipId));
                await WorkspaceRoleReader.RequireCompleteCatalogAsync(db, ct);
                if (catalog.Count(r => requested.Contains(r.Id)) != requested.Length)
                {
                    return WorkspaceMemberOutcome.Invalid;
                }
                var reason = delegation.MemberLock(membershipId, current.IsOwner, protectedMembership, current.RoleIds.Union(requested));
                if (reason is not null)
                {
                    return reason switch
                    {
                        WorkspaceManagementLock.Level => WorkspaceMemberOutcome.LevelProtected,
                        WorkspaceManagementLock.Grants => WorkspaceMemberOutcome.GrantsProtected,
                        WorkspaceManagementLock.Delegation => WorkspaceMemberOutcome.DelegationProtected,
                        _ => WorkspaceMemberOutcome.Protected
                    };
                }
                var delegates = catalog.Any(r => requested.Contains(r.Id) && r.Permissions.Contains(AppPermissions.WorkspaceMembers.Manage));
                if ((!authority.IsOwner || delegates || expected.RoleRevision is not null)
                    && expected.RoleRevision != WorkspaceRoleReader.Revision(tenantId, catalog))
                {
                    return WorkspaceMemberOutcome.Stale;
                }
            }

            return await step(current, authority, (action, token) => db.AppendWorkspaceAuditAsync(tenantId, eventId, actor, action,
                timeProvider.GetUtcNow().UtcDateTime, token, membershipId), ct);
        }
    }

    // A transfer receipt is mandatory, shares the offer ID and timestamp, and names the recipient.
    // Avoid opening owner-only nomination scope in a delegate transaction. An unresolved receipt
    // protects the recipient for the offer lifetime even if a later account incident invalidates it.
    private async Task<HashSet<Guid>> ProtectedMembershipsAsync(Guid tenantId, CancellationToken ct)
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime - WorkspaceProvisioningService.OfferLifetime;
        var events = db.Set<WorkspaceAuditEvent>().Where(e => e.TenantId == tenantId);
        // A recovered workspace's replaced owners stay under owner control, even after unlock.
        return await events.Where(e => e.TargetId != null && (e.Action == "workspace.owner_replaced"
                || (e.Action == WorkspaceOwnershipTransferService.OfferedAction && e.OccurredAt > cutoff
                && !events.Any(end => end.TargetId == e.Id &&
                    (end.Action == WorkspaceOwnershipTransferService.WithdrawnAction
                     || end.Action == WorkspaceOwnerTransferAcceptance.AcceptedAction)))))
            .Select(e => e.TargetId!.Value).ToHashSetAsync(ct);
    }

    /// <summary>The request-entry check shared by every operation. Revalidated later inside the transaction.</summary>
    private WorkspaceMemberOutcome Admit(Guid tenantId, Guid expectedMembershipId, out ValidatedSession? session,
        out WorkspaceAuthority? member)
    {
        session = http.HttpContext?.Features.Get<ValidatedSession>();
        member = admission.Authority;
        return session is null
            ? WorkspaceMemberOutcome.Missing
            : Decide(member, tenantId, session.UserId, expectedMembershipId);
    }

    private WorkspaceMemberOutcome Rejected(Guid tenantId, Guid expectedMembershipId)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out _, out _);
        return admitted == WorkspaceMemberOutcome.Success ? WorkspaceMemberOutcome.Invalid : admitted;
    }

    private static WorkspaceMemberOutcome Decide(WorkspaceAuthority? authority, Guid tenantId, Guid userId,
        Guid expectedMembershipId)
    {
        if (authority is null || authority.TenantId != tenantId || authority.UserId != userId)
        {
            return WorkspaceMemberOutcome.Missing;
        }

        return authority.CanManageMembers && authority.MembershipId == expectedMembershipId
            ? WorkspaceMemberOutcome.Success
            : WorkspaceMemberOutcome.Forbidden;
    }

    /// <summary>
    /// Locks one membership of the workspace with <c>FOR UPDATE</c>, then reads it from fresh statements after the
    /// wait. Untracked, so nothing the context tracks can mask committed state.
    /// </summary>
    private async Task<TargetState?> LockAndReadAsync(Guid tenantId, Guid membershipId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = {tenantId} AND "Id" = {membershipId} FOR UPDATE
            """, ct);
        var row = await db.Set<WorkspaceMembership>().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.Id == membershipId)
            .Select(m => new { m.UserId, m.IsOwner, m.IsSuspended, m.SuspendedByDelegate })
            .SingleOrDefaultAsync(ct);
        return row is null
            ? null
            : new TargetState(row.UserId, row.IsOwner, row.IsSuspended, row.SuspendedByDelegate, await ReadRolesAsync(tenantId, membershipId, ct));
    }

    private async Task<Guid[]> ReadRolesAsync(Guid tenantId, Guid membershipId, CancellationToken ct) =>
        (await db.Set<WorkspaceRoleAssignment>().AsNoTracking()
            .Where(a => a.TenantId == tenantId && a.MembershipId == membershipId)
            .Select(a => a.RoleId)
            .ToListAsync(ct))
        .Order()
        .ToArray();

    /// <summary>Accepts only distinct, nonempty identifiers within the limit. Never filters a request silently.</summary>
    private static bool TryRoles(IReadOnlyList<Guid>? roleIds, out Guid[] roles)
    {
        roles = [];
        if (roleIds is null || roleIds.Count > WorkspaceMemberLimits.MaxRoles || roleIds.Contains(Guid.Empty)
            || roleIds.Distinct().Count() != roleIds.Count)
        {
            return false;
        }

        roles = roleIds.Order().ToArray();
        return true;
    }

    private static bool IsState(WorkspaceMemberState? expected) =>
        expected is { RoleIds: not null } && expected.RoleIds.Count <= WorkspaceMemberLimits.MaxRoles;

    private static bool Matches(TargetState current, WorkspaceMemberState expected) =>
        current.IsSuspended == expected.IsSuspended && SameRoles(current.RoleIds, expected.RoleIds);

    // Exact sets: a repeated identifier in the caller's view never matches a stored set without it.
    private static bool SameRoles(IReadOnlyList<Guid> current, IReadOnlyList<Guid> other) =>
        current.Count == other.Count && current.ToHashSet().SetEquals(other);

    /// <summary>The target membership as read after its lock.</summary>
    /// <param name="UserId">The member's account. Used server-side only, never returned to the owner.</param>
    /// <param name="IsOwner">The stored ownership flag.</param>
    /// <param name="IsSuspended">The stored suspension flag.</param>
    /// <param name="SuspendedByDelegate">Whether a delegate may lift the current suspension.</param>
    /// <param name="RoleIds">Visible assignments in ascending order.</param>
    private sealed record TargetState(Guid UserId, bool IsOwner, bool IsSuspended, bool SuspendedByDelegate, IReadOnlyList<Guid> RoleIds);
}
