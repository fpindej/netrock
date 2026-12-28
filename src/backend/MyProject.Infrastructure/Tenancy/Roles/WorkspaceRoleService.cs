using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy.Members;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Roles;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Infrastructure.Tenancy.Roles;

/// <summary>
/// Workspace role administration. Every operation starts from the request's admitted member and its
/// validated session, then revalidates that exact membership inside its own workspace-bound transaction: reads in one
/// read-only snapshot, writes through <see cref="WorkspaceWriteTransaction"/> under the workspace lock that serializes
/// every workspace write. A write commits its receipt with the change, never touches global roles, assignments or
/// ranks, and stores exactly the requested workspace grants.
/// </summary>
internal sealed class WorkspaceRoleService(
    MyProjectDbContext db,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http) : IWorkspaceRoles
{
    /// <summary>Every grant a workspace role may store, in ordinal order.</summary>
    private static readonly IReadOnlyList<string> Grantable =
        RolePermissionPolicy.WorkspaceGrants.Order(StringComparer.Ordinal).ToList().AsReadOnly();

    /// <inheritdoc />
    public async Task<WorkspaceRoleList> ListAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default)
    {
        var readOnly = admission.Authority is { IsOwner: false };
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out _, readOnly);
        if (admitted != WorkspaceRoleOutcome.Success || session is null)
        {
            return new WorkspaceRoleList(admitted, [], []);
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (authority, ct) =>
        {
            var decision = Decide(authority, tenantId, session.UserId, expectedMembershipId, readOnly);
            if (decision != WorkspaceRoleOutcome.Success || authority is null)
            {
                return new WorkspaceRoleList(decision, [], []);
            }

            var roles = await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
            var revision = WorkspaceRoleReader.Revision(tenantId, roles);
            var delegation = new WorkspaceDelegation(authority, roles);
            var inventory = roles.Select(role => role with { AssignmentLock = delegation.RoleLock(role) }).ToArray();
            return new WorkspaceRoleList(WorkspaceRoleOutcome.Success, inventory, readOnly ? [] : Grantable, revision);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WorkspaceRolePlaces> PlacementsAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        CancellationToken cancellationToken = default)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out _);
        if (admitted != WorkspaceRoleOutcome.Success || session is null)
        {
            return new WorkspaceRolePlaces(admitted, "", []);
        }
        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (authority, ct) =>
        {
            var decision = Decide(authority, tenantId, session.UserId, expectedMembershipId, readOnly: false);
            if (decision != WorkspaceRoleOutcome.Success)
            {
                return new WorkspaceRolePlaces(decision, "", []);
            }

            var roles = await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
            if (!roles.Any(r => r.Id == roleId))
            {
                return new WorkspaceRolePlaces(WorkspaceRoleOutcome.NotFound, "", []);
            }

            var context = await PlacementContextAsync(tenantId, roles, ct);
            var options = RolePlacementCalculator.ListOptions(context, roleId).Select(candidate =>
            {
                var reason = RolePlacementCalculator.ToLockReason(candidate.Outcome, holdsRolesManage: true);
                return new RolePlacementOptionOutput(candidate.Anchor?.Id, candidate.Anchor?.Name, candidate.Placement,
                    reason is null, reason, candidate.Outcome.IsCurrent, candidate.Outcome.Shifts.Count);
            }).ToArray();
            return new WorkspaceRolePlaces(WorkspaceRoleOutcome.Success, WorkspaceRoleReader.Revision(tenantId, roles), options);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<WorkspaceRoleOutcome> PositionAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        string expectedRevision, Guid? anchorRoleId, RolePlacement placement, CancellationToken cancellationToken = default) =>
        WriteAsync(tenantId, expectedMembershipId, roleId, async (audit, ct) =>
        {
            if (!Enum.IsDefined(placement) || anchorRoleId == roleId || anchorRoleId == Guid.Empty
                || (placement == RolePlacement.NoAuthority && anchorRoleId is not null)
                || expectedRevision is not { Length: 64 })
            {
                return WorkspaceRoleOutcome.Invalid;
            }
            var roles = await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
            var moved = roles.SingleOrDefault(r => r.Id == roleId);
            if (moved is null || (anchorRoleId is { } anchor && !roles.Any(r => r.Id == anchor)))
            {
                return WorkspaceRoleOutcome.NotFound;
            }
            if (WorkspaceRoleReader.Revision(tenantId, roles) != expectedRevision)
            {
                return WorkspaceRoleOutcome.Stale;
            }

            var context = await PlacementContextAsync(tenantId, roles, ct);
            var result = RolePlacementCalculator.Evaluate(context, roleId, anchorRoleId, placement);
            if (result.Failure is { } failure)
            {
                return failure switch
                {
                    RolePlacementFailure.HoldersNotVerified => WorkspaceRoleOutcome.HoldersNotVerified,
                    RolePlacementFailure.NoRoom or RolePlacementFailure.TargetOutOfRange => WorkspaceRoleOutcome.NoRoom,
                    _ => WorkspaceRoleOutcome.Invalid
                };
            }
            if (result.IsCurrent)
            {
                return null;
            }

            if (!RolePlacementCalculator.PreservesOrder(context.Roles, roleId, result.Shifts, RoleScope.Tenant))
            {
                throw new InvalidOperationException("A workspace move would reorder other roles.");
            }
            var changes = result.Shifts.Append(new RoleRankShift(roleId, moved.Rank, result.Rank)).ToArray();
            var ids = changes.Select(c => c.RoleId).ToArray();
            var ranks = changes.Select(c => c.Rank).ToArray();
            var changed = await db.Database.ExecuteSqlAsync($"""
                UPDATE auth."WorkspaceRoles" r SET "Rank" = p.rank
                FROM unnest({ids}::uuid[], {ranks}::integer[]) AS p(id, rank)
                WHERE r."TenantId" = {tenantId} AND r."Id" = p.id
                """, ct);
            if (changed != changes.Length)
            {
                throw new InvalidOperationException("The entire workspace level change must be saved.");
            }
            await audit("workspace_role.repositioned", ct);
            foreach (var shift in result.Shifts)
            {
                await db.AppendWorkspaceAuditAsync(tenantId, Guid.NewGuid(), expectedMembershipId,
                    "workspace_role.repositioned", timeProvider.GetUtcNow().UtcDateTime, ct, shift.RoleId);
            }
            return null;
        }, cancellationToken);

    private async Task<RolePlacementContext> PlacementContextAsync(Guid tenantId, List<WorkspaceRoleView> roles,
        CancellationToken ct)
    {
        var unverified = await (from a in db.Set<WorkspaceRoleAssignment>()
                                join m in db.Set<WorkspaceMembership>()
                                    on new { a.TenantId, a.MembershipId } equals new { m.TenantId, MembershipId = m.Id }
                                where a.TenantId == tenantId
                                    && !db.Users.Any(u => u.Id == m.UserId && u.EmailConfirmed && u.InvitedAt == null)
                                select a.RoleId).Distinct().ToHashSetAsync(ct);
        await WorkspaceRoleReader.RequireCompleteCatalogAsync(db, ct);
        var ladder = roles.Select(r => new RolePlacementRole(r.Id, r.Name, r.Rank, RoleScope.Tenant,
            false, null, unverified.Contains(r.Id))).ToArray();
        // Give imported ranks the same room as new ones, independent of any platform ceiling.
        var ceiling = (int)Math.Min(int.MaxValue, (long)roles.Max(r => r.Rank) + 1024);
        return new RolePlacementContext(ladder, ceiling, ceiling, Scope: RoleScope.Tenant);
    }

    /// <inheritdoc />
    public async Task<WorkspaceRoleCreated> CreateAsync(Guid tenantId, Guid expectedMembershipId, string name,
        IReadOnlyList<string> permissions, CancellationToken cancellationToken = default)
    {
        if (!WorkspaceRoleName.TryNormalize(name, out var display, out var normalized)
            || !TryGrants(permissions, out var grants))
        {
            return new WorkspaceRoleCreated(Rejected(tenantId, expectedMembershipId), null);
        }

        var roleId = Guid.NewGuid();
        var outcome = await WriteAsync(tenantId, expectedMembershipId, roleId, async (audit, ct) =>
        {
            if (await IsNameTakenAsync(tenantId, normalized, null, ct))
            {
                return WorkspaceRoleOutcome.NameTaken;
            }

            // The lowest rank: creating a role never places it above anyone. Owners gain nothing from it.
            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceRoles" ("TenantId", "Id", "Name", "NormalizedName", "Rank")
                VALUES ({tenantId}, {roleId}, {display}, {normalized}, 0)
                """, ct);
            if (inserted != 1)
            {
                throw new InvalidOperationException("The workspace role was not stored.");
            }
            await StoreGrantsAsync(tenantId, roleId, grants, ct);
            await audit("workspace_role.created", ct);
            return null;
        }, cancellationToken);

        return new WorkspaceRoleCreated(outcome, outcome == WorkspaceRoleOutcome.Success ? roleId : null);
    }

    /// <inheritdoc />
    public Task<WorkspaceRoleOutcome> RenameAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        WorkspaceRoleState expected, string name, CancellationToken cancellationToken = default)
    {
        if (!WorkspaceRoleName.TryNormalize(name, out var display, out var normalized) || !IsState(expected))
        {
            return Task.FromResult(Rejected(tenantId, expectedMembershipId));
        }

        return WriteAsync(tenantId, expectedMembershipId, roleId, async (audit, ct) =>
        {
            var current = await LockAndReadAsync(tenantId, roleId, forDelete: false, ct);
            if (current is null)
            {
                return WorkspaceRoleOutcome.NotFound;
            }

            // A repeated request after a lost response finds its own result and records nothing new.
            if (string.Equals(current.Name, display, StringComparison.Ordinal))
            {
                return null;
            }

            if (!Matches(current, expected))
            {
                return WorkspaceRoleOutcome.Stale;
            }

            if (await IsNameTakenAsync(tenantId, normalized, roleId, ct))
            {
                return WorkspaceRoleOutcome.NameTaken;
            }

            var changed = await db.Set<WorkspaceRole>()
                .Where(r => r.TenantId == tenantId && r.Id == roleId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Name, display).SetProperty(r => r.NormalizedName, normalized), ct);
            if (changed != 1)
            {
                throw new InvalidOperationException("The locked workspace role was not renamed.");
            }
            await audit("workspace_role.renamed", ct);
            return null;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<WorkspaceRoleOutcome> SetPermissionsAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        WorkspaceRoleState expected, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default)
    {
        if (!TryGrants(permissions, out var grants) || !IsState(expected))
        {
            return Task.FromResult(Rejected(tenantId, expectedMembershipId));
        }

        return WriteAsync(tenantId, expectedMembershipId, roleId, async (audit, ct) =>
        {
            var current = await LockAndReadAsync(tenantId, roleId, forDelete: false, ct);
            if (current is null)
            {
                return WorkspaceRoleOutcome.NotFound;
            }

            if (SameGrants(current.Permissions, grants))
            {
                return null;
            }

            if (!Matches(current, expected))
            {
                return WorkspaceRoleOutcome.Stale;
            }

            if (grants.Contains(AppPermissions.WorkspaceMembers.Manage))
            {
                var catalog = await WorkspaceRoleReader.LoadAsync(db, tenantId, null, ct);
                if (expected.Rank is null || expected.Revision != WorkspaceRoleReader.Revision(tenantId, catalog))
                {
                    return WorkspaceRoleOutcome.Stale;
                }
            }

            // Keep requested grants in place and remove obsolete or inert rows.
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM auth."WorkspaceRolePermissions" WHERE "TenantId" = {tenantId} AND "RoleId" = {roleId}
                AND NOT ("Permission" = ANY({grants}::text[]))
                """, ct);
            await StoreGrantsAsync(tenantId, roleId, grants, ct);
            await audit("workspace_role.permissions_changed", ct);
            return null;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<WorkspaceRoleOutcome> DeleteAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        WorkspaceRoleState expected, CancellationToken cancellationToken = default)
    {
        if (!IsState(expected))
        {
            return Task.FromResult(Rejected(tenantId, expectedMembershipId));
        }

        return WriteAsync(tenantId, expectedMembershipId, roleId, async (audit, ct) =>
        {
            // FOR UPDATE conflicts with the key-share lock an assignment insert takes on the role, so no holder can
            // appear between the check and the delete.
            var current = await LockAndReadAsync(tenantId, roleId, forDelete: true, ct);
            if (current is null)
            {
                return WorkspaceRoleOutcome.NotFound;
            }

            if (!Matches(current, expected))
            {
                return WorkspaceRoleOutcome.Stale;
            }

            if (current.HolderCount > 0)
            {
                return WorkspaceRoleOutcome.Assigned;
            }

            // The assignment FK also protects holders hidden by a restrictive SELECT policy.
            // Permission rows cascade only after PostgreSQL accepts the role deletion.
            try
            {
                var deleted = await db.Set<WorkspaceRole>()
                    .Where(r => r.TenantId == tenantId && r.Id == roleId)
                    .ExecuteDeleteAsync(ct);
                if (deleted != 1)
                {
                    throw new InvalidOperationException("The locked workspace role was not deleted.");
                }
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.RestrictViolation or PostgresErrorCodes.ForeignKeyViolation
                && ex.ConstraintName == WorkspaceRoleAssignment.RoleConstraint)
            {
                return WorkspaceRoleOutcome.Assigned;
            }

            await audit("workspace_role.deleted", ct);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="step"/> under the workspace write transaction for the admitted owner. A step returns null to
    /// commit, or a rejection, which rolls back the attempt and is reported instead of the helper's missing outcome.
    /// The step records its change through the receipt callback, which reuses one receipt identifier on every attempt.
    /// </summary>
    private async Task<WorkspaceRoleOutcome> WriteAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        Func<Func<string, CancellationToken, Task>, CancellationToken, Task<WorkspaceRoleOutcome?>> step,
        CancellationToken cancellationToken)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out var member);
        if (admitted != WorkspaceRoleOutcome.Success || session is null || member is null)
        {
            return admitted;
        }

        // Set only as the last action of a rejecting step, so a retried attempt never inherits it.
        WorkspaceRoleOutcome? rejection = null;
        var actor = member.MembershipId;
        var eventId = Guid.NewGuid();
        var outcome = await db.ExecuteWorkspaceWriteAsync(tenantId, actor, session, timeProvider,
            authority => authority.IsOwner,
            async ct =>
            {
                var result = await step((action, token) => db.AppendWorkspaceAuditAsync(tenantId, eventId, actor, action,
                    timeProvider.GetUtcNow().UtcDateTime, token, roleId), ct);
                rejection = result;
                return result is null;
            }, cancellationToken);

        return outcome switch
        {
            WorkspaceWriteOutcome.Success => WorkspaceRoleOutcome.Success,
            WorkspaceWriteOutcome.Missing => rejection ?? WorkspaceRoleOutcome.Missing,
            WorkspaceWriteOutcome.Forbidden => WorkspaceRoleOutcome.Forbidden,
            WorkspaceWriteOutcome.Busy => WorkspaceRoleOutcome.Busy,
            _ => throw new InvalidOperationException("Unknown workspace write outcome.")
        };
    }

    /// <summary>The request-entry check shared by every operation. Revalidated later inside the transaction.</summary>
    private WorkspaceRoleOutcome Admit(Guid tenantId, Guid expectedMembershipId, out ValidatedSession? session,
        out WorkspaceAuthority? member, bool readOnly = false)
    {
        session = http.HttpContext?.Features.Get<ValidatedSession>();
        member = admission.Authority;
        return session is null
            ? WorkspaceRoleOutcome.Missing
            : Decide(member, tenantId, session.UserId, expectedMembershipId, readOnly);
    }

    private WorkspaceRoleOutcome Rejected(Guid tenantId, Guid expectedMembershipId)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out _, out _);
        return admitted == WorkspaceRoleOutcome.Success ? WorkspaceRoleOutcome.Invalid : admitted;
    }

    private static WorkspaceRoleOutcome Decide(WorkspaceAuthority? authority, Guid tenantId, Guid userId,
        Guid expectedMembershipId, bool readOnly)
    {
        if (authority is null || authority.TenantId != tenantId || authority.UserId != userId)
        {
            return WorkspaceRoleOutcome.Missing;
        }

        // An owner read must still be an owner read after waiting. A reader never gets
        // management controls, even if promoted while loading the page.
        var allowed = readOnly
            ? authority.HasPermission(tenantId, userId, expectedMembershipId, AppPermissions.Roles.View)
                || (!authority.IsOwner && authority.CanManageMembers && authority.MembershipId == expectedMembershipId)
            : authority.IsOwner && authority.MembershipId == expectedMembershipId;
        return allowed ? WorkspaceRoleOutcome.Success : WorkspaceRoleOutcome.Forbidden;
    }

    /// <summary>Locks one role of the workspace, then reads it from a fresh statement after the wait.</summary>
    /// <param name="tenantId">The routed workspace.</param>
    /// <param name="roleId">The role to lock.</param>
    /// <param name="forDelete"><c>FOR UPDATE</c> before a delete, otherwise <c>FOR NO KEY UPDATE</c>.</param>
    /// <param name="ct">Cancels the wait and the read.</param>
    private async Task<WorkspaceRoleView?> LockAndReadAsync(Guid tenantId, Guid roleId, bool forDelete,
        CancellationToken ct)
    {
        await (forDelete
            ? db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."WorkspaceRoles" WHERE "TenantId" = {tenantId} AND "Id" = {roleId} FOR UPDATE
                """, ct)
            : db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."WorkspaceRoles" WHERE "TenantId" = {tenantId} AND "Id" = {roleId} FOR NO KEY UPDATE
                """, ct));
        return (await WorkspaceRoleReader.LoadAsync(db, tenantId, roleId, ct)).SingleOrDefault();
    }

    private Task<bool> IsNameTakenAsync(Guid tenantId, string normalized, Guid? exceptRoleId, CancellationToken ct) =>
        db.Set<WorkspaceRole>().AnyAsync(r =>
            r.TenantId == tenantId && r.NormalizedName == normalized && (exceptRoleId == null || r.Id != exceptRoleId), ct);

    private async Task StoreGrantsAsync(Guid tenantId, Guid roleId, string[] grants, CancellationToken ct)
    {
        if (grants.Length > 0)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceRolePermissions" ("TenantId", "RoleId", "Permission")
                SELECT {tenantId}, {roleId}, grant_code FROM unnest({grants}::text[]) AS grant_code
                ON CONFLICT ("TenantId", "RoleId", "Permission") DO NOTHING
                """, ct);
        }

        // Verify both creates and replacements before recording success.
        var stored = (await WorkspaceRoleReader.LoadAsync(db, tenantId, roleId, ct)).Single();
        if (!SameGrants(stored.Permissions, grants))
        {
            throw new InvalidOperationException("The workspace grants do not match the requested change.");
        }
    }

    /// <summary>Accepts only distinct grants from the workspace allowlist. Never filters a request silently.</summary>
    private static bool TryGrants(IReadOnlyList<string>? permissions, out string[] grants)
    {
        grants = [];
        if (permissions is null || permissions.Any(p => p is null || !RolePermissionPolicy.WorkspaceGrants.Contains(p))
            || permissions.Distinct(StringComparer.Ordinal).Count() != permissions.Count)
        {
            return false;
        }

        grants = permissions.Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    private static bool IsState(WorkspaceRoleState? expected) =>
        expected is { Name: not null, Permissions: not null } && expected.Permissions.All(p => p is not null);

    private static bool Matches(WorkspaceRoleView current, WorkspaceRoleState expected) =>
        string.Equals(current.Name, expected.Name, StringComparison.Ordinal)
        && (expected.Rank is null || current.Rank == expected.Rank)
        && SameGrants(current.Permissions, expected.Permissions);

    private static bool SameGrants(IReadOnlyList<string> current, IReadOnlyList<string> other) =>
        current.ToHashSet(StringComparer.Ordinal).SetEquals(other);
}
