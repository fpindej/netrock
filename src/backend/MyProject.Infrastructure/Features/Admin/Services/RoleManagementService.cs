using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Features.Admin;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Admin.Extensions;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Identity-backed implementation of <see cref="IRoleManagementService"/> for platform role CRUD,
/// placement and permission management.
/// <para>
/// Platform only: the service reads, creates, edits, ranks, deletes and sets the permissions of
/// <see cref="RoleScope.Platform"/> roles alone (the built-in operator role and custom platform
/// roles). A role of any other scope is stored legacy data: every entry point reports it as not found
/// (<c>roles_role_not_found</c>, the same 404 as a missing id), the placement ignores it, and it never
/// contributes to the caller's authority. Only <see cref="AppPermissions.Platform"/> values are
/// reported, offered or accepted, and the caller's authority is their platform authority
/// (<see cref="IRoleAuthorityResolver.ResolvePlatformAsync"/>): named platform permissions and the
/// rank of their platform roles, never the wildcard.
/// </para>
/// <para>
/// Role authority: updating, deleting or setting the permissions of a role requires the caller's
/// platform rank to be strictly above the role's rank <b>and</b> the caller to hold every platform
/// permission the role grants. A platform-operator role requires the wildcard, which no caller
/// resolved by name holds, so it is never manageable (<see cref="RoleManageAuthority"/>). Rank alone does not
/// protect custom roles, which start at rank 0 until an operator ranks them. A description-only edit
/// of a role the caller holds is exempt, so operators can document their own role. The rule is defined
/// once in <see cref="RoleManageAuthority"/>: the mutations map its failures to error codes, and its
/// read layer, which adds the caller holding <c>platform.roles.manage</c> (which every role mutation
/// endpoint requires), computes <see cref="RoleDetailOutput.CanManage"/>,
/// <see cref="RoleDetailOutput.CanEditDescription"/> and <see cref="RoleDetailOutput.LockReason"/>
/// without logging. Only a refused mutation logs a warning.
/// </para>
/// <para>
/// Rank: a custom role's rank is set on create or update. A new rank must be below the lowest built-in
/// platform rank (<see cref="RoleRankRules"/>, otherwise <c>roles_rank_out_of_range</c>) and strictly
/// below the caller's rank (otherwise <c>roles_rank_insufficient</c>), so a caller can never create or
/// raise a role they could not manage, and no custom role reaches the operator. Rank <c>0</c> on
/// create carries no hierarchy authority and is always allowed. Raising a role above <c>0</c> requires
/// every holder to have a verified email (otherwise <c>roles_rank_requires_verified_holders</c>), the
/// rule role assignment applies to a ranked role. A built-in role's rank is defined in
/// <see cref="AppRoles.Definitions"/> and cannot be changed. The rank is in no token or cache entry
/// (every check resolves it per request), so a rank change rotates no security stamps.
/// </para>
/// <para>
/// Placement: <see cref="GetRolePlacementsAsync"/> and <see cref="SetRolePositionAsync"/> place a
/// platform role relative to the other platform roles through <see cref="RolePlacementCalculator"/>,
/// the same rank rules (<see cref="RoleRankRules.FindViolation(int, int, int)"/>,
/// <see cref="RoleRankRules.RaiseRequiresVerifiedHolders"/>) and authority rule as a rank update. A
/// move runs in one serializable transaction with a single save, writing the concurrency stamp of every
/// role it changes. Known limitation: a rank set by create or update is not serializable, so it can
/// interleave with a move; a role the move does not write can then end up on the same level as one it
/// does. Each change still passes every authority and rank rule on its own, and a stamp conflict on a
/// role both write fails one of them.
/// </para>
/// <para>
/// Caller: every mutation runs in a transaction whose first statement locks the caller's account row
/// (<c>FOR SHARE</c>), then refuses a caller with an administrative lock or without
/// <c>platform.roles.manage</c> (<c>auth_insufficient_permissions</c>, 403) and resolves the caller's
/// authority in that attempt. An administrative lock writes the same row, so it either waits for the
/// mutation to commit or, once committed, fails a serializable attempt, whose retry then reads the lock;
/// no attempt decides on authority an earlier attempt read. This covers a rank-0 create and a
/// description-only edit too. Target roles and their holders are read unfiltered.
/// </para>
/// <para>
/// Names: a concurrent create or rename that takes the same name loses on the unique role name index
/// and reports <c>roles_role_name_taken</c>, like the check that runs first.
/// </para>
/// <para>
/// Audit: every role event is a platform action, so its metadata ends with
/// <c>authorityScope = platform</c> (<see cref="AuditAuthorityScopes.Platform"/>). Every mutation's
/// event commits in the same transaction as the change, so a change never commits without its event
/// and a rolled-back attempt leaves none. The event's id is the request's receipt: a retry after a
/// commit whose acknowledgement was lost finds the receipt of exactly that request (its id, action,
/// actor and role) and reports the committed change, with the metadata of the attempt that committed,
/// instead of applying it again or refusing it as a duplicate or a missing role.
/// </para>
/// </summary>
internal class RoleManagementService(
    RoleManager<ApplicationRole> roleManager,
    MyProjectDbContext dbContext,
    HybridCache hybridCache,
    IRoleAuthorityResolver roleAuthorityResolver,
    TimeProvider timeProvider,
    ILogger<RoleManagementService> logger) : IRoleManagementService
{
    /// <inheritdoc />
    public async Task<Result<RoleDetailOutput>> GetRoleDetailAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var role = await FindPlatformRoleAsync(roleId);
        if (role is null)
        {
            return Result<RoleDetailOutput>.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        var permissions = PlatformGrants(await roleManager.GetGrantedPermissionsAsync(role));
        var isPlatformOperatorRole = RoleAuthorityRules.IsPlatformOperatorRole(role.Scope, role.GrantsAllPermissions);
        var effectivePermissions =
            RolePermissionPolicy.EffectiveForAuthority(role.Scope, role.GrantsAllPermissions, permissions);

        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);

        // The flags describe what the caller can actually change, so they also require the
        // platform.roles.manage permission that every role mutation endpoint demands. Pure: a read never
        // logs a refusal.
        var decision = RoleManageAuthority.Evaluate(caller, role, effectivePermissions);

        // The rank of a system role is fixed, so only a manageable custom role reports a range
        var rankRange = decision.CanManage && !role.IsSystem
                        && RoleRankRules.MaxSettableRank(caller.HierarchyRank) is { } settable
            ? new RankRangeOutput(0, settable.Max, settable.LimitedByCeiling)
            : null;

        bool? hasUnverifiedHolders = rankRange is not null
            ? await HasUnverifiedHolderAsync(role.Id, cancellationToken)
            : null;

        // A platform-operator role's permissions are fixed, so nothing is grantable on it; any other
        // platform role may be granted the platform permissions the caller holds by name
        IReadOnlyList<string> grantablePermissions = decision.CanManage && !isPlatformOperatorRole
            ? AppPermissions.Platform
                .Where(permission => PermissionEvaluator.HoldsAll(caller.Permissions, [permission]))
                .ToList()
            : [];

        var userCount = await dbContext.UserRoles
            .CountAsync(ur => ur.RoleId == roleId, cancellationToken);

        return Result<RoleDetailOutput>.Success(new RoleDetailOutput(
            role.Id,
            role.Name ?? string.Empty,
            role.Description,
            role.IsSystem,
            permissions,
            userCount,
            role.Rank,
            role.Scope,
            isPlatformOperatorRole,
            decision.CanManage,
            decision.CanEditDescription,
            decision.HeldByCaller,
            decision.LockReason,
            decision.MissingPermissions,
            rankRange,
            hasUnverifiedHolders,
            grantablePermissions));
    }

    /// <inheritdoc />
    public async Task<CallerRoleAuthorityOutput> GetCallerAuthorityAsync(Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);

        // Keyed by role id, never by name, so a role that shares a name with a held one never shows
        List<RoleReferenceOutput> highestRoles = [];
        if (caller.RoleIds.Count > 0)
        {
            var roleIds = caller.RoleIds;
            var rank = caller.HierarchyRank;
            var rows = await dbContext.Roles
                .AsNoTracking()
                .Where(r => roleIds.Contains(r.Id) && r.Scope == RoleScope.Platform && r.Rank == rank)
                .Select(r => new { r.Id, r.Name })
                .ToListAsync(cancellationToken);

            highestRoles = rows
                .Select(r => new RoleReferenceOutput(r.Id, r.Name ?? string.Empty))
                .OrderBy(r => r.Name, StringComparer.Ordinal)
                .ToList();
        }

        var newRoleRankRange = RoleRankRules.MaxSettableRank(caller.HierarchyRank) is { } settable
            ? new RankRangeOutput(0, settable.Max, settable.LimitedByCeiling)
            : null;

        return new CallerRoleAuthorityOutput(
            caller.HierarchyRank,
            highestRoles,
            PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformRoles.Manage]),
            newRoleRankRange,
            RoleRankRules.CeilingOrNull(RoleRankRules.TenantRankCeiling));
    }

    /// <inheritdoc />
    public async Task<Result<Guid>> CreateRoleAsync(CreateRoleInput input, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        // The audit event commits with the role, so its id is the receipt a retry looks for
        var receiptId = Guid.NewGuid();
        Guid? attemptedRoleId = null;

        Result<Guid> created;
        try
        {
            created = await dbContext.CommitRoleChangeAsync(async () =>
            {
                // Once a commit was attempted, only the receipt decides the outcome
                var token = attemptedRoleId is null ? cancellationToken : CancellationToken.None;
                var caller = await AuthorizeCallerAsync(callerUserId, token);

                // A retry after a commit whose acknowledgement was lost reports the role it created
                // instead of refusing the request because its own role now holds the name
                if (attemptedRoleId is { } previousRoleId
                    && await HasReceiptAsync(receiptId, AuditActions.AdminCreateRole, callerUserId, previousRoleId, token))
                {
                    return Result<Guid>.Success(previousRoleId);
                }

                attemptedRoleId = null;
                if (caller is null)
                {
                    return Result<Guid>.Failure(CallerRefused, ErrorType.Forbidden);
                }

                if (AppRoles.All.Any(r => string.Equals(r, input.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return Result<Guid>.Failure(ErrorMessages.Roles.SystemRoleNameReserved);
                }

                if (await roleManager.FindByNameAsync(input.Name) is not null)
                {
                    return Result<Guid>.Failure(ErrorMessages.Roles.RoleNameTaken);
                }

                if (input.Rank != 0 && FindRankViolation(caller, input.Rank) is { } rankViolation)
                {
                    return Result<Guid>.Failure(rankViolation);
                }

                var role = new ApplicationRole
                {
                    Name = input.Name,
                    Description = input.Description,
                    Rank = input.Rank,
                    Scope = RoleScope.Platform
                };

                var result = await roleManager.CreateAsync(role);
                if (!result.Succeeded)
                {
                    logger.LogWarning("CreateAsync failed for a custom role requested by '{CallerUserId}': {Errors}",
                        callerUserId, string.Join(", ", result.Errors.Select(e => e.Code)));
                    // The commit saves whatever is still tracked, so a refused change must leave nothing behind
                    dbContext.ChangeTracker.Clear();
                    return Result<Guid>.Failure(IsDuplicateName(result)
                        ? ErrorMessages.Roles.RoleNameTaken
                        : ErrorMessages.Roles.CreateFailed);
                }

                // The rank is recorded only when it carries hierarchy authority, so a default create keeps
                // the metadata shape it always had
                var metadata = input.Rank != 0
                    ? JsonSerializer.Serialize(new { role = input.Name, rank = input.Rank, authorityScope = AuditAuthorityScopes.Platform })
                    : JsonSerializer.Serialize(new { role = input.Name, authorityScope = AuditAuthorityScopes.Platform });
                StageAuditEvent(AttemptEventId(receiptId), AuditActions.AdminCreateRole, callerUserId, role.Id, metadata);

                attemptedRoleId = role.Id;
                return Result<Guid>.Success(role.Id);
            }, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent create or rename took the name between the check and the save
            logger.LogWarning("A custom role requested by '{CallerUserId}' was not created: the name was taken concurrently",
                callerUserId);
            return Result<Guid>.Failure(ErrorMessages.Roles.RoleNameTaken);
        }

        if (created.IsFailure)
        {
            return created;
        }

        logger.LogInformation("Custom platform role '{RoleId}' created at rank {Rank}",
            created.Value, input.Rank);

        return created;
    }

    /// <inheritdoc />
    public async Task<Result> UpdateRoleAsync(Guid roleId, UpdateRoleInput input, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        // The audit event commits with the change, so its id is the receipt a retry looks for
        var receiptId = Guid.NewGuid();
        var attempted = false;

        Result updated;
        try
        {
            updated = await dbContext.CommitRoleChangeAsync(async () =>
            {
                // Once a commit was attempted, only the receipt decides the outcome
                var token = attempted ? CancellationToken.None : cancellationToken;
                var caller = await AuthorizeCallerAsync(callerUserId, token);

                // A retry after a commit whose acknowledgement was lost reports that commit, whose event
                // already holds the previous name and rank, instead of applying it again to the changed row
                if (attempted && await HasReceiptAsync(receiptId, AuditActions.AdminUpdateRole, callerUserId, roleId, token))
                {
                    return Result.Success();
                }

                attempted = false;
                if (caller is null)
                {
                    return Result.Failure(CallerRefused, ErrorType.Forbidden);
                }

                var role = await FindPlatformRoleAsync(roleId);
                if (role is null)
                {
                    return Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
                }

                var newName = input.Name is not null && input.Name != role.Name ? input.Name : null;
                var isRename = newName is not null;
                var newRank = input.Rank is { } requestedRank && requestedRank != role.Rank ? requestedRank : (int?)null;
                var isRankChange = newRank is not null;

                if (isRename && role.IsSystem)
                {
                    return Result.Failure(ErrorMessages.Roles.SystemRoleCannotBeRenamed);
                }

                if (isRankChange && role.IsSystem)
                {
                    return Result.Failure(ErrorMessages.Roles.SystemRoleRankCannotBeChanged);
                }

                // Description-only edits of a role the caller holds are exempt from the authority rule,
                // so a caller at the top rank can still document their own role. The authority rule reads
                // the role's current rank; a new rank must then pass the same bound.
                if (isRename || isRankChange || !RoleManageAuthority.HoldsRole(caller, role))
                {
                    var authorityResult = await EnsureCanManageAsync(caller, role);
                    if (authorityResult.IsFailure)
                    {
                        return authorityResult;
                    }
                }

                if (newRank is { } rankToSet && FindRankViolation(caller, rankToSet) is { } rankViolation)
                {
                    return Result.Failure(rankViolation);
                }

                // A ranked role carries hierarchy authority, which role assignment only hands to users with
                // a verified email, so raising a role above 0 must not hand it to an unverified holder.
                // A concurrent assignment cannot slip past this check: every assignment of a custom role
                // also writes the role's concurrency stamp (AdminService.AssignRoleAsync), so either this
                // check sees the new holder or the role save below fails on the stamp it read. The same
                // stamp keeps an assignment from resting on a rank that a concurrent re-rank raised.
                if (newRank is { } raisedRank && RoleRankRules.RaiseRequiresVerifiedHolders(role.Rank, raisedRank)
                    && await HasUnverifiedHolderAsync(role.Id, cancellationToken))
                {
                    return Result.Failure(ErrorMessages.Roles.RankRequiresVerifiedHolders);
                }

                // Captured before the changes overwrite them, so the audit event keeps both values
                var nameBefore = role.Name;
                var rankBefore = role.Rank;

                if (newName is not null)
                {
                    if (AppRoles.All.Any(r => string.Equals(r, newName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Result.Failure(ErrorMessages.Roles.SystemRoleNameReserved);
                    }

                    if (await roleManager.FindByNameAsync(newName) is not null)
                    {
                        return Result.Failure(ErrorMessages.Roles.RoleNameTaken);
                    }

                    role.Name = newName;
                }

                if (input.Description is not null)
                {
                    role.Description = input.Description;
                }

                if (newRank is { } rank)
                {
                    role.Rank = rank;
                }

                var result = await roleManager.UpdateAsync(role);
                if (!result.Succeeded)
                {
                    logger.LogWarning("UpdateAsync failed for role '{RoleId}': {Errors}",
                        roleId, string.Join(", ", result.Errors.Select(e => e.Code)));
                    // The role is tracked with the refused edits (a validator refusal never saved them, a stamp
                    // conflict left them pending), and the commit saves whatever is still tracked
                    dbContext.ChangeTracker.Clear();
                    return Result.Failure(IsDuplicateName(result)
                        ? ErrorMessages.Roles.RoleNameTaken
                        : ErrorMessages.Roles.UpdateFailed);
                }

                StageAuditEvent(AttemptEventId(receiptId), AuditActions.AdminUpdateRole, callerUserId, roleId,
                    BuildUpdateAuditMetadata(role.Name, isRename ? nameBefore : null,
                        isRankChange ? (role.Rank, rankBefore) : null));

                attempted = true;
                return Result.Success();
            }, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent create or rename took the name between the check and the save
            logger.LogWarning("Role '{RoleId}' was not renamed: the name was taken concurrently", roleId);
            return Result.Failure(ErrorMessages.Roles.RoleNameTaken);
        }

        if (updated.IsFailure)
        {
            return updated;
        }

        logger.LogInformation("Role '{RoleId}' updated", roleId);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> DeleteRoleAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        // The audit event commits with the deletion, so its id is the receipt a retry looks for
        var receiptId = Guid.NewGuid();
        // Set by the attempt that staged the deletion: the role row is gone afterwards
        string? attemptedRoleName = null;
        var attempted = false;

        var deleted = await dbContext.CommitRoleChangeAsync(async () =>
        {
            // Once a commit was attempted, only the receipt decides the outcome
            var token = attempted ? CancellationToken.None : cancellationToken;
            var caller = await AuthorizeCallerAsync(callerUserId, token);

            // A retry after a commit whose acknowledgement was lost reports the deletion instead of
            // reporting the role it deleted as not found
            if (attempted && await HasReceiptAsync(receiptId, AuditActions.AdminDeleteRole, callerUserId, roleId, token))
            {
                return Result.Success();
            }

            attempted = false;
            if (caller is null)
            {
                return Result.Failure(CallerRefused, ErrorType.Forbidden);
            }

            var role = await FindPlatformRoleAsync(roleId);
            if (role is null)
            {
                return Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
            }

            if (role.IsSystem)
            {
                return Result.Failure(ErrorMessages.Roles.SystemRoleCannotBeDeleted);
            }

            var authorityResult = await EnsureCanManageAsync(caller, role);
            if (authorityResult.IsFailure)
            {
                return authorityResult;
            }

            var userCount = await dbContext.UserRoles
                .CountAsync(ur => ur.RoleId == roleId, cancellationToken);

            if (userCount > 0)
            {
                return Result.Failure(ErrorMessages.Roles.RoleHasUsers);
            }

            var result = await roleManager.DeleteAsync(role);
            if (!result.Succeeded)
            {
                logger.LogWarning("DeleteAsync failed for role '{RoleId}': {Errors}",
                    roleId, string.Join(", ", result.Errors.Select(e => e.Code)));
                // A stamp conflict leaves the role marked deleted, and the commit saves whatever is still tracked
                dbContext.ChangeTracker.Clear();
                return Result.Failure(ErrorMessages.Roles.DeleteFailed);
            }

            // The role row is gone after the commit; the name recorded here is the only trace of which role it was
            StageAuditEvent(AttemptEventId(receiptId), AuditActions.AdminDeleteRole, callerUserId, roleId,
                JsonSerializer.Serialize(new { role = role.Name, authorityScope = AuditAuthorityScopes.Platform }));

            attemptedRoleName = role.Name;
            attempted = true;
            return Result.Success();
        }, cancellationToken);

        if (deleted.IsFailure)
        {
            return deleted;
        }

        logger.LogWarning("Custom role '{RoleName}' (ID '{RoleId}') deleted", attemptedRoleName, roleId);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> SetRolePermissionsAsync(Guid roleId, SetRolePermissionsInput input,
        Guid callerUserId, CancellationToken cancellationToken = default)
    {
        // Shared by the stored claims and the audit metadata, so the audit trail records
        // exactly the set the role grants after the change
        var distinctPermissions = input.Permissions.Distinct(StringComparer.Ordinal).ToList();

        // The audit event commits with the change, so its id is the receipt a retry looks for
        var receiptId = Guid.NewGuid();
        (Result Outcome, string? RoleName, IReadOnlyList<Guid> Rotated)? staged = null;

        (Result Outcome, string? RoleName, IReadOnlyList<Guid> Rotated) committed;
        try
        {
            committed = await dbContext.CommitRoleChangeAsync<(Result, string?, IReadOnlyList<Guid>)>(async () =>
            {
                // Once a commit was attempted, only the receipt decides the outcome, so a disconnect must not
                // cancel the check (or skip the cache eviction after it)
                var token = staged is null ? cancellationToken : CancellationToken.None;
                var caller = await AuthorizeCallerAsync(callerUserId, token);

                // A retry after a commit whose acknowledgement was lost reports that commit instead
                // of replacing the claims and rotating the holders again
                if (staged is { } previous
                    && await HasReceiptAsync(receiptId, AuditActions.AdminSetRolePermissions, callerUserId, roleId, token))
                {
                    return previous;
                }

                if (caller is null)
                {
                    return (Result.Failure(CallerRefused, ErrorType.Forbidden), null, []);
                }

                // Read the concurrency token before the claims on every attempt. Updating it even
                // for legacy clients serializes replacements when there are no old rows to delete.
                var current = await dbContext.Roles.SingleOrDefaultAsync(r => r.Id == roleId, cancellationToken);
                if (current is null || current.Scope != RoleScope.Platform)
                {
                    return (Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound), null, []);
                }

                // Replaces every stored permission claim, including values the role does not
                // effectively grant (a tenant-scope permission, an unknown value), which the role
                // detail never returns and so never sends back
                var storedClaims = await dbContext.RoleClaims
                    .Where(rc => rc.RoleId == roleId && rc.ClaimType == AppPermissions.ClaimType)
                    .ToListAsync(cancellationToken);

                // A retry can see a different rank, scope or caller authority even when the
                // client still has the correct claim set. Authorize the rows this attempt will write.
                // The same platform-only set the role detail reports, so the expected permissions a
                // client read back always match
                var grants = PlatformGrants(
                    RolePermissionPolicy.Effective(current.Scope, storedClaims.Select(c => c.ClaimValue)));
                var authorization = await AuthorizePermissionChangeAsync(current, grants, distinctPermissions,
                    caller);
                if (authorization.IsFailure)
                {
                    return (authorization, null, []);
                }

                if (input.ExpectedPermissions is { } expected
                    && !expected.ToHashSet(StringComparer.Ordinal).SetEquals(grants))
                {
                    return (Result.Failure(ErrorMessages.Roles.PermissionsUpdateConflict), null, []);
                }

                current.ConcurrencyStamp = Guid.NewGuid().ToString();
                dbContext.RoleClaims.RemoveRange(storedClaims);

                dbContext.RoleClaims.AddRange(distinctPermissions.Select(permission =>
                    new IdentityRoleClaim<Guid>
                    {
                        RoleId = roleId,
                        ClaimType = AppPermissions.ClaimType,
                        ClaimValue = permission
                    }));

                // The holders' access tokens carry the old permissions, so they re-authenticate
                var rotated = await dbContext.RotateRoleHolderStampsAsync(roleId, cancellationToken);

                StageAuditEvent(AttemptEventId(receiptId), AuditActions.AdminSetRolePermissions, callerUserId, roleId,
                    BuildSetPermissionsAuditMetadata(current.Name, distinctPermissions));

                staged = (Result.Success(), current.Name, rotated);
                return staged.Value;
            }, cancellationToken, IsolationLevel.Serializable);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException ||
            ex is RetryLimitExceededException && IsSerializationConflict(ex))
        {
            // Nothing was committed: the role keeps its previous permissions until a retry succeeds
            logger.LogWarning(
                "Permissions of role '{RoleId}' were not updated: the role's claims or users kept changing concurrently",
                roleId);
            return Result.Failure(ErrorMessages.Roles.PermissionsUpdateConflict);
        }

        if (committed.Outcome.IsFailure)
        {
            return committed.Outcome;
        }

        await hybridCache.EvictUserAuthCachesAsync(committed.Rotated);

        logger.LogInformation("Permissions updated for role '{RoleId}': {PermissionCount} permission(s) granted",
            roleId, distinctPermissions.Count);
        logger.LogInformation(
            "Rotated security stamps for {UserCount} user(s) in role '{RoleId}'", committed.Rotated.Count, roleId);

        return Result.Success();
    }

    /// <summary>Checks authority and requested permissions against one role change attempt.</summary>
    private async Task<Result> AuthorizePermissionChangeAsync(ApplicationRole role,
        IReadOnlyList<string> currentGrants, IReadOnlyList<string> permissions, UserAuthority caller)
    {
        // Only a platform-operator role is fixed: a grants-all flag on a tenant-scope role grants
        // nothing, so such a role is edited like any other tenant-scope role.
        if (RoleAuthorityRules.IsPlatformOperatorRole(role.Scope, role.GrantsAllPermissions))
        {
            return Result.Failure(ErrorMessages.Roles.PlatformOperatorPermissionsFixed);
        }

        var authorityResult = await EnsureCanManageAsync(caller, role, currentGrants);
        if (authorityResult.IsFailure)
        {
            return authorityResult;
        }

        // A platform role grants only platform permissions, so anything else (a tenant-scope or
        // unknown value) is rejected rather than stored inert
        if (permissions.Any(p => !RoleManageAuthority.IsPlatformPermission(p)))
        {
            return Result.Failure(ErrorMessages.Roles.InvalidPermission);
        }

        // Escalation guard: callers cannot grant permissions they don't hold
        return PermissionEscalationGuard.EnsureCallerHoldsAll(caller, permissions,
            ErrorMessages.Roles.CannotGrantUnheldPermission);
    }

    /// <inheritdoc />
    public async Task<Result<RolePlacementsOutput>> GetRolePlacementsAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var catalog = await LoadPlatformCatalogAsync(cancellationToken);
        var role = catalog.FirstOrDefault(entry => entry.Role.Id == roleId)?.Role;
        if (role is null)
        {
            return Result<RolePlacementsOutput>.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);
        var holdsRolesManage = PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformRoles.Manage]);

        // Without platform.roles.manage every place is locked first by that, so the holders are never read
        var unverifiedRoleIds = holdsRolesManage
            ? await LoadRoleIdsWithUnverifiedHoldersAsync(cancellationToken)
            : new HashSet<Guid>();

        var context = BuildPlacementContext(catalog, caller, unverifiedRoleIds);
        var options = RolePlacementCalculator.ListOptions(context, roleId)
            .Select(candidate =>
            {
                var lockReason = RolePlacementCalculator.ToLockReason(candidate.Outcome, holdsRolesManage);
                return new RolePlacementOptionOutput(
                    candidate.Anchor?.Id,
                    candidate.Anchor?.Name,
                    candidate.Placement,
                    lockReason is null,
                    lockReason,
                    candidate.Outcome.IsCurrent,
                    lockReason is null ? candidate.Outcome.Shifts.Count : 0);
            })
            .ToList();

        return Result<RolePlacementsOutput>.Success(new RolePlacementsOutput(role.Id, role.Rank, options));
    }

    /// <inheritdoc />
    public async Task<Result<RolePositionOutput>> SetRolePositionAsync(Guid roleId, SetRolePositionInput input,
        Guid callerUserId, CancellationToken cancellationToken = default)
    {
        // The moved role's audit event commits with the move, so its id is the receipt a retry looks for
        var receiptId = Guid.NewGuid();
        StagedPlacement? attempted = null;

        StagedPlacement staged;
        try
        {
            // Serializable: the placement reads every role's rank and every holder's verification,
            // so a concurrent serializable placement that changes what it read aborts one of them,
            // and the retry recomputes from fresh rows. Each changed role also writes its concurrency
            // stamp, so a concurrent role assignment (which writes the stamp too) or re-rank conflicts.
            staged = await dbContext.CommitRoleChangeAsync(async () =>
            {
                // Once a commit was attempted, only the receipt decides the outcome
                var token = attempted is null ? cancellationToken : CancellationToken.None;
                var caller = await AuthorizeCallerAsync(callerUserId, token);

                // A retry after a commit whose acknowledgement was lost reports that move instead of
                // computing a new one from the rows it already changed
                if (attempted is not null
                    && await HasReceiptAsync(receiptId, AuditActions.AdminUpdateRole, callerUserId, roleId, token))
                {
                    return attempted;
                }

                if (caller is null)
                {
                    return StagedPlacement.Refused(CallerRefused, ErrorType.Forbidden);
                }

                var next = await StagePlacementAsync(roleId, input, caller, callerUserId, receiptId,
                    cancellationToken);
                attempted = next.Changed ? next : null;
                return next;
            }, cancellationToken, IsolationLevel.Serializable);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("Role '{RoleId}' was not placed: the roles kept changing concurrently", roleId);
            return Result<RolePositionOutput>.Failure(ErrorMessages.Roles.PositionConflict);
        }
        catch (RetryLimitExceededException ex) when (IsSerializationConflict(ex))
        {
            logger.LogWarning("Role '{RoleId}' was not placed: the roles kept changing concurrently", roleId);
            return Result<RolePositionOutput>.Failure(ErrorMessages.Roles.PositionConflict);
        }

        if (staged.Result.IsFailure || !staged.Changed)
        {
            return staged.Result;
        }

        var position = staged.Result.Value;
        logger.LogInformation(
            "Role '{RoleId}' placed at rank {Rank}; {RespacedCount} role(s) respaced",
            roleId, position.Rank, position.RespacedRoleIds.Count);

        return staged.Result;
    }

    /// <summary>
    /// One attempt of <see cref="SetRolePositionAsync"/>, run inside its transaction after the caller
    /// gate: reads the role catalog and the holders, applies <see cref="RolePlacementCalculator.Evaluate(RolePlacementContext, Guid, Guid?, RolePlacement)"/>,
    /// stages the new rank and a new concurrency stamp on every changed role, and stages the audit
    /// events of the move (the moved role's under <paramref name="receiptId"/>). Saves nothing itself.
    /// </summary>
    private async Task<StagedPlacement> StagePlacementAsync(Guid roleId, SetRolePositionInput input,
        UserAuthority caller, Guid callerUserId, Guid receiptId, CancellationToken cancellationToken)
    {
        var catalog = await LoadPlatformCatalogAsync(cancellationToken);
        var role = catalog.FirstOrDefault(entry => entry.Role.Id == roleId)?.Role;
        if (role is null)
        {
            return StagedPlacement.Refused(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        var unverifiedRoleIds = await LoadRoleIdsWithUnverifiedHoldersAsync(cancellationToken);
        var context = BuildPlacementContext(catalog, caller, unverifiedRoleIds);
        var outcome = RolePlacementCalculator.Evaluate(context, roleId, input.AnchorRoleId, input.Placement);

        if (outcome.Failure is { } failure)
        {
            var (error, errorType) = ToError(failure);
            logger.LogWarning("Placement of role '{RoleId}' refused: {ErrorCode}", roleId, error.Code);
            return StagedPlacement.Refused(error, errorType);
        }

        if (outcome.IsCurrent)
        {
            // Already there: nothing is written, audited or stamped
            return new StagedPlacement(Result<RolePositionOutput>.Success(new RolePositionOutput(role.Rank, [])),
                false);
        }

        // Defense in depth against a calculator change: never save a move that reorders other roles
        if (!RolePlacementCalculator.PreservesOrder(context.Roles, roleId, outcome.Shifts))
        {
            logger.LogError("Placement of role '{RoleId}' would reorder other roles; nothing was changed", roleId);
            return StagedPlacement.Refused(ErrorMessages.Roles.UpdateFailed, ErrorType.Validation);
        }

        var changes = outcome.Shifts
            .Select(shift => (shift.RoleId, shift.PreviousRank, shift.Rank))
            .Prepend((RoleId: roleId, PreviousRank: role.Rank, outcome.Rank))
            .ToList();
        var changedIds = changes.Select(change => change.RoleId).ToList();
        var tracked = await dbContext.Roles
            .Where(r => changedIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, cancellationToken);

        foreach (var (changedId, previousRank, rank) in changes)
        {
            // The rows this attempt decided on must be the rows it writes; anything else restarts it
            if (!tracked.TryGetValue(changedId, out var entity) || entity.Rank != previousRank
                || entity.Scope != RoleScope.Platform || entity.IsSystem)
            {
                throw new DbUpdateConcurrencyException($"Role '{changedId}' changed while a role was being placed.");
            }

            entity.Rank = rank;
            entity.ConcurrencyStamp = Guid.NewGuid().ToString();
        }

        var respacedRoleIds = outcome.Shifts.Select(shift => shift.RoleId).ToList();
        StageAuditEvent(AttemptEventId(receiptId), AuditActions.AdminUpdateRole, callerUserId, roleId,
            BuildPlacementAuditMetadata(role.Name, (outcome.Rank, role.Rank),
                input.Placement == RolePlacement.NoAuthority ? null : input.AnchorRoleId, input.Placement,
                respacedRoleIds));

        foreach (var shift in outcome.Shifts)
        {
            StageAuditEvent(Guid.NewGuid(), AuditActions.AdminUpdateRole, callerUserId, shift.RoleId,
                BuildRespacedAuditMetadata(tracked[shift.RoleId].Name, (shift.Rank, shift.PreviousRank), roleId));
        }

        return new StagedPlacement(
            Result<RolePositionOutput>.Success(new RolePositionOutput(outcome.Rank, respacedRoleIds)), true);
    }

    /// <summary>
    /// The platform roles of the catalog (<see cref="RoleCatalogReader"/>): the only roles a placement
    /// reads, moves or shifts. A role of any other scope is legacy data that never takes part.
    /// </summary>
    private async Task<IReadOnlyList<RoleCatalogEntry>> LoadPlatformCatalogAsync(CancellationToken cancellationToken)
        => (await RoleCatalogReader.LoadAsync(dbContext, cancellationToken))
            .Where(entry => entry.Role.Scope == RoleScope.Platform)
            .ToList();

    /// <summary>
    /// Builds the calculator's view of the catalog: each role with whether the caller manages it
    /// (<see cref="RoleManageAuthority.EvaluateAuthority"/>) and whether a holder is unverified.
    /// </summary>
    private static RolePlacementContext BuildPlacementContext(IReadOnlyList<RoleCatalogEntry> catalog,
        UserAuthority caller, IReadOnlySet<Guid> unverifiedRoleIds)
        => new(
            catalog.Select(entry => new RolePlacementRole(
                    entry.Role.Id,
                    entry.Role.Name ?? string.Empty,
                    entry.Role.Rank,
                    entry.Role.Scope,
                    entry.Role.IsSystem,
                    RoleManageAuthority.EvaluateAuthority(caller, entry.Role, entry.AuthorityPermissions),
                    unverifiedRoleIds.Contains(entry.Role.Id)))
                .ToList(),
            caller.HierarchyRank,
            RoleRankRules.TenantRankCeiling);

    /// <summary>
    /// The ids of the roles held by at least one user without a verified email, in one query.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> LoadRoleIdsWithUnverifiedHoldersAsync(CancellationToken cancellationToken)
        => (await dbContext.UserRoles
                .Where(ur => dbContext.Users.Any(user => user.Id == ur.UserId && !user.EmailConfirmed))
                .Select(ur => ur.RoleId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

    /// <summary>
    /// Maps a refused placement to the error code of the rule it breaks: the codes the role update
    /// returns for the same rule, plus the placement's own anchor and room codes.
    /// </summary>
    private static (Error Error, ErrorType ErrorType) ToError(RolePlacementFailure failure) => failure switch
    {
        RolePlacementFailure.SystemRoleFixed => (ErrorMessages.Roles.SystemRoleRankCannotBeChanged, ErrorType.Validation),
        RolePlacementFailure.PermissionsNotHeld => (ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden),
        RolePlacementFailure.AnchorNotFound => (ErrorMessages.Roles.PositionAnchorNotFound, ErrorType.Validation),
        RolePlacementFailure.TargetOutOfRange => (ErrorMessages.Roles.RankOutOfRange, ErrorType.Validation),
        RolePlacementFailure.HoldersNotVerified => (ErrorMessages.Roles.RankRequiresVerifiedHolders, ErrorType.Validation),
        RolePlacementFailure.NoRoom => (ErrorMessages.Roles.PositionNoRoom, ErrorType.Validation),
        // Both rank failures, and any failure added later, refuse with the rank error
        _ => (ErrorMessages.Roles.RankInsufficient, ErrorType.Validation)
    };

    /// <summary>
    /// Whether the retrying execution strategy gave up on a PostgreSQL serialization failure or
    /// deadlock, which a concurrent placement or role change causes under serializable isolation.
    /// </summary>
    /// <param name="exception">The exception the strategy threw.</param>
    /// <returns><c>true</c> when the last failure was a serialization conflict.</returns>
    internal static bool IsSerializationConflict(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected
                })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What one placement attempt decided: the result, and whether it staged a change (with its audit events).
    /// </summary>
    private sealed record StagedPlacement(Result<RolePositionOutput> Result, bool Changed)
    {
        /// <summary>A refused attempt: nothing is staged.</summary>
        public static StagedPlacement Refused(Error error, ErrorType errorType)
            => new(Result<RolePositionOutput>.Failure(error, errorType), false);
    }

    /// <inheritdoc />
    public IReadOnlyList<PermissionGroupOutput> GetAllPermissions()
    {
        // Scope is declared per category, so every permission of a group shares it. Only platform
        // categories are listed: a platform role cannot be granted anything else.
        return AppPermissions.ByCategory
            .Where(kvp => kvp.Value[0].Scope == RoleScope.Platform)
            .Select(kvp => new PermissionGroupOutput(
                kvp.Key,
                kvp.Value[0].Scope,
                kvp.Value.Select(p => p.Value).ToList()))
            .ToList();
    }

    /// <summary>
    /// Resolves the caller's platform authority: their platform roles' rank and named platform
    /// permissions. Tenant-scope roles contribute nothing.
    /// </summary>
    private Task<UserAuthority> ResolveCallerAsync(Guid callerUserId, CancellationToken cancellationToken)
        => roleAuthorityResolver.ResolvePlatformAsync(callerUserId, cancellationToken);

    /// <summary>The error of a caller refused by <see cref="AuthorizeCallerAsync"/>, the 403 of the permission check.</summary>
    private static readonly Error CallerRefused = ErrorMessages.Auth.InsufficientPermissions;

    /// <summary>
    /// The caller gate of every role mutation attempt; call it first in the attempt's transaction. Locks the
    /// caller's account row <c>FOR SHARE</c> (on a relational provider), which an administrative lock also writes,
    /// so a lock that has not committed waits for this transaction, and one that committed after a serializable
    /// attempt's snapshot fails the attempt for a retry. Then refuses a caller with an administrative lock or
    /// without <c>platform.roles.manage</c>, and resolves the caller's platform authority for this attempt.
    /// </summary>
    /// <returns>The caller's authority, or <c>null</c> when the caller is refused.</returns>
    private async Task<UserAuthority?> AuthorizeCallerAsync(Guid callerUserId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.IsRelational())
        {
            await dbContext.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = {callerUserId} FOR SHARE""", cancellationToken);
        }

        if (!await dbContext.Set<AdministrativeLock>().AnyAsync(l => l.UserId == callerUserId, cancellationToken))
        {
            var caller = await ResolveCallerAsync(callerUserId, cancellationToken);
            if (PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformRoles.Manage]))
            {
                return caller;
            }
        }

        logger.LogWarning("Role change refused: caller '{CallerUserId}' is locked or lacks the role management permission",
            callerUserId);
        return null;
    }

    /// <summary>
    /// Stages an audit event of a role change in the change's own transaction, so the event commits with
    /// the change or not at all. The fields match <see cref="IAuditService.LogAsync"/>.
    /// </summary>
    private void StageAuditEvent(Guid id, string action, Guid callerUserId, Guid roleId, string metadata)
        => dbContext.AuditEvents.Add(new AuditEvent
        {
            Id = id,
            UserId = callerUserId,
            Action = action,
            TargetEntityType = AuditTargetTypes.Role,
            TargetEntityId = roleId,
            Metadata = metadata,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        });

    /// <summary>
    /// Whether this request's receipt was committed, which marks an earlier attempt of the same request as
    /// committed: the audit event with the request's <paramref name="receiptId"/>, recorded for exactly this
    /// action, actor and role, so no other event can stand in for it. Only a relational provider runs the
    /// attempt in a transaction; without one (the InMemory test provider) a failed save can keep some of its
    /// rows, so the receipt proves nothing.
    /// </summary>
    /// <param name="receiptId">The receipt id the request staged its event under.</param>
    /// <param name="action">The action the request audits.</param>
    /// <param name="callerUserId">The caller who made the request.</param>
    /// <param name="roleId">The role the committed attempt changed (for a create, the role it created).</param>
    /// <param name="cancellationToken">A token to cancel the check.</param>
    private async Task<bool> HasReceiptAsync(Guid receiptId, string action, Guid callerUserId, Guid roleId,
        CancellationToken cancellationToken)
        => dbContext.Database.IsRelational()
           && await dbContext.AuditEvents.AnyAsync(e => e.Id == receiptId
                                                        && e.Action == action
                                                        && e.UserId == callerUserId
                                                        && e.TargetEntityType == AuditTargetTypes.Role
                                                        && e.TargetEntityId == roleId,
               cancellationToken);

    /// <summary>
    /// The id of an attempt's receipt event: the change's <paramref name="receiptId"/> on a relational provider,
    /// where a failed attempt rolls back, and a fresh id otherwise, where a failed save can keep the event row.
    /// </summary>
    private Guid AttemptEventId(Guid receiptId) => dbContext.Database.IsRelational() ? receiptId : Guid.NewGuid();

    /// <summary>Whether Identity refused a role save because another role already has the name.</summary>
    private static bool IsDuplicateName(IdentityResult result)
        => result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateRoleName));

    /// <summary>Whether a save failed on a unique index, here the role name index after a concurrent create or rename.</summary>
    private static bool IsUniqueViolation(DbUpdateException exception)
        => exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    /// <summary>
    /// Finds a role by id for the role API: <c>null</c> when it is missing or is not a platform role,
    /// so stored legacy roles of any other scope read exactly like a missing id.
    /// </summary>
    private async Task<ApplicationRole?> FindPlatformRoleAsync(Guid roleId)
        => await roleManager.FindByIdAsync(roleId.ToString()) is { Scope: RoleScope.Platform } role ? role : null;

    /// <summary>
    /// The platform permissions among a platform role's effective grants, in the given order: the set
    /// the role API reports and compares, since nothing else is effective on a platform request.
    /// </summary>
    private static IReadOnlyList<string> PlatformGrants(IEnumerable<string> effectivePermissions)
        => effectivePermissions.Where(RoleManageAuthority.IsPlatformPermission).ToList();

    /// <summary>
    /// Applies the role authority rule (see the class remarks) to a role loaded for mutation,
    /// reusing the role's effective permissions when the mutation already read them.
    /// </summary>
    private async Task<Result> EnsureCanManageAsync(UserAuthority caller, ApplicationRole role,
        IReadOnlyCollection<string>? effectivePermissions = null)
    {
        effectivePermissions ??= await roleManager.GetEffectivePermissionsAsync(role);
        var result = CheckManageAuthority(caller, role, effectivePermissions);

        if (result.IsFailure)
        {
            logger.LogWarning("Caller lacks authority over role '{RoleId}': {ErrorCode}",
                role.Id, result.Error?.Code);
        }

        return result;
    }

    /// <summary>
    /// The role authority rule (<see cref="RoleManageAuthority.EvaluateAuthority"/>) as a result:
    /// the caller's rank must be strictly above the role's rank, and the caller must hold every
    /// permission the role effectively grants. Status mapping follows the existing checks: a rank
    /// failure is a 400 like the admin user-hierarchy check, unheld permissions are a 403 like the
    /// escalation guard.
    /// </summary>
    private static Result CheckManageAuthority(UserAuthority caller, ApplicationRole role,
        IReadOnlyCollection<string> roleEffectivePermissions)
        => RoleManageAuthority.EvaluateAuthority(caller, role, roleEffectivePermissions) switch
        {
            null => Result.Success(),
            RoleAuthorityFailure.PermissionsNotHeld =>
                Result.Failure(ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden),
            // Both rank failures, and any failure added later, refuse with the rank error
            _ => Result.Failure(ErrorMessages.Roles.RankInsufficient)
        };

    /// <summary>
    /// The rule for a rank set on a custom role (<see cref="RoleRankRules.FindViolation(int, int)"/>):
    /// the rank must be valid for a tenant role (otherwise <c>roles_rank_out_of_range</c>)
    /// and strictly below the caller's rank (otherwise <c>roles_rank_insufficient</c>, the code of
    /// the authority rule the role would then fail), so the caller keeps authority over the role.
    /// Both are validation failures (400) like the rank failure of the authority rule.
    /// </summary>
    /// <returns>The violated rule's error, or <c>null</c> when the caller may set the rank.</returns>
    private static Error? FindRankViolation(UserAuthority caller, int rank)
        => RoleRankRules.FindViolation(caller.HierarchyRank, rank) switch
        {
            null => null,
            RoleRankViolation.OutOfRange => ErrorMessages.Roles.RankOutOfRange,
            _ => ErrorMessages.Roles.RankInsufficient
        };

    /// <summary>
    /// Whether any user holding the role has no verified email.
    /// </summary>
    private Task<bool> HasUnverifiedHolderAsync(Guid roleId, CancellationToken cancellationToken)
        => dbContext.Users.AnyAsync(user => !user.EmailConfirmed
                                            && dbContext.UserRoles.Any(ur => ur.UserId == user.Id && ur.RoleId == roleId),
            cancellationToken);

    /// <summary>
    /// Builds the <see cref="AuditActions.AdminUpdateRole"/> metadata: the role name after the
    /// update under <c>role</c> (which the frontend renders as "Role: X"), then the name before a
    /// rename under <c>previousName</c> and the new and previous rank under <c>rank</c> and
    /// <c>previousRank</c>, each pair only when that value changed, and last <c>authorityScope</c>.
    /// </summary>
    /// <param name="roleName">The role name after the update.</param>
    /// <param name="previousName">The name before a rename, or <c>null</c> when the name did not change.</param>
    /// <param name="rankChange">The new and previous rank, or <c>null</c> when the rank did not change.</param>
    /// <returns>The metadata JSON to store with the audit event.</returns>
    internal static string BuildUpdateAuditMetadata(string? roleName, string? previousName,
        (int Rank, int PreviousRank)? rankChange)
    {
        var metadata = CreateUpdateAuditMetadata(roleName, previousName, rankChange);
        metadata["authorityScope"] = AuditAuthorityScopes.Platform;
        return metadata.ToJsonString();
    }

    /// <summary>
    /// Builds the <see cref="AuditActions.AdminUpdateRole"/> metadata of a role moved by
    /// <see cref="SetRolePositionAsync"/>: the <see cref="BuildUpdateAuditMetadata"/> keys for the
    /// rank change, then the place under <c>anchorRoleId</c> (<c>null</c> for no authority) and
    /// <c>placement</c>, the ids of the roles shifted to make room under <c>respacedRoleIds</c>, and
    /// last <c>authorityScope</c>.
    /// </summary>
    /// <param name="roleName">The moved role's name.</param>
    /// <param name="rankChange">The moved role's new and previous rank.</param>
    /// <param name="anchorRoleId">The anchor role, or <c>null</c> for no authority.</param>
    /// <param name="placement">Where the role was placed relative to the anchor.</param>
    /// <param name="respacedRoleIds">The roles shifted to make room.</param>
    /// <returns>The metadata JSON to store with the audit event.</returns>
    internal static string BuildPlacementAuditMetadata(string? roleName, (int Rank, int PreviousRank) rankChange,
        Guid? anchorRoleId, RolePlacement placement, IEnumerable<Guid> respacedRoleIds)
    {
        var metadata = CreateUpdateAuditMetadata(roleName, null, rankChange);
        metadata["anchorRoleId"] = anchorRoleId;
        metadata["placement"] = placement.ToString();
        metadata["respacedRoleIds"] = new JsonArray(respacedRoleIds.Select(id => (JsonNode?)id).ToArray());
        metadata["authorityScope"] = AuditAuthorityScopes.Platform;
        return metadata.ToJsonString();
    }

    /// <summary>
    /// Builds the <see cref="AuditActions.AdminUpdateRole"/> metadata of a role shifted to make room
    /// for another role's move: the <see cref="BuildUpdateAuditMetadata"/> keys for the rank change,
    /// then the moved role's id under <c>respacedFor</c>, and last <c>authorityScope</c>.
    /// </summary>
    /// <param name="roleName">The shifted role's name.</param>
    /// <param name="rankChange">The shifted role's new and previous rank.</param>
    /// <param name="respacedFor">The role whose move shifted it.</param>
    /// <returns>The metadata JSON to store with the audit event.</returns>
    internal static string BuildRespacedAuditMetadata(string? roleName, (int Rank, int PreviousRank) rankChange,
        Guid respacedFor)
    {
        var metadata = CreateUpdateAuditMetadata(roleName, null, rankChange);
        metadata["respacedFor"] = respacedFor;
        metadata["authorityScope"] = AuditAuthorityScopes.Platform;
        return metadata.ToJsonString();
    }

    /// <summary>
    /// The <see cref="BuildUpdateAuditMetadata"/> keys before <c>authorityScope</c> as a JSON object,
    /// for the builders that add to them.
    /// </summary>
    private static JsonObject CreateUpdateAuditMetadata(string? roleName, string? previousName,
        (int Rank, int PreviousRank)? rankChange)
    {
        var metadata = new JsonObject { ["role"] = roleName };

        if (previousName is not null)
        {
            metadata["previousName"] = previousName;
        }

        if (rankChange is { } change)
        {
            metadata["rank"] = change.Rank;
            metadata["previousRank"] = change.PreviousRank;
        }

        return metadata;
    }

    /// <summary>
    /// Builds the <see cref="AuditActions.AdminSetRolePermissions"/> metadata: the role name under
    /// <c>role</c> (which the frontend renders as "Role: X") and the permissions the role grants
    /// after the change under <c>permissions</c>, in ordinal order so the recorded sets of
    /// successive events are directly comparable, and last <c>authorityScope</c>.
    /// </summary>
    /// <param name="roleName">The name of the role whose permissions were set.</param>
    /// <param name="grantedPermissions">The distinct permissions the role now grants.</param>
    /// <returns>The metadata JSON to store with the audit event.</returns>
    internal static string BuildSetPermissionsAuditMetadata(string? roleName,
        IEnumerable<string> grantedPermissions)
        => JsonSerializer.Serialize(new
        {
            role = roleName,
            permissions = grantedPermissions.Order(StringComparer.Ordinal).ToList(),
            authorityScope = AuditAuthorityScopes.Platform
        });
}
