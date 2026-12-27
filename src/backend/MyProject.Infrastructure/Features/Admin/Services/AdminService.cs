using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Features.Admin;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Admin.Extensions;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Extensions;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Identity-backed implementation of <see cref="IAdminService"/> for administrative user and role management.
/// <para>
/// All mutation operations enforce role hierarchy: the caller must have a strictly higher role rank
/// than the target user, and so does reading another user's audit trail. Self-action protection and
/// the platform-operator lockout guard (<see cref="IPlatformOperatorGuard"/>) are applied at this layer
/// to ensure consistent enforcement regardless of the consumer (controller, background job, etc.).
/// </para>
/// <para>
/// Lock and 2FA disable revoke refresh tokens and rotate the security stamp. Lock commits
/// the lockout and revocation together. Deletion removes the account and its refresh tokens.
/// Role changes rotate only the stamp, in the same commit as the change and its audit receipt, allowing
/// clients to refresh their access tokens. Every mutation rechecks the caller's live grant, not only the
/// one the endpoint saw when the request arrived.
/// </para>
/// </summary>
internal class AdminService(
    UserManager<ApplicationUser> userManager,
    RoleManager<ApplicationRole> roleManager,
    MyProjectDbContext dbContext,
    HybridCache hybridCache,
    TimeProvider timeProvider,
    ITemplatedEmailSender templatedEmailSender,
    EmailTokenService emailTokenService,
    IAuditService auditService,
    IRoleAuthorityResolver roleAuthorityResolver,
    IPlatformOperatorGuard platformOperatorGuard,
    IFileStorageService fileStorageService,
    IOptions<AuthenticationOptions> authenticationOptions,
    IOptions<EmailOptions> emailOptions,
    ILogger<AdminService> logger) : IAdminService
{
    private readonly EmailOptions _emailOptions = emailOptions.Value;
    private readonly AuthenticationOptions.EmailTokenOptions _emailTokenOptions = authenticationOptions.Value.EmailToken;

    /// <inheritdoc />
    public async Task<AdminUserListOutput> GetUsersAsync(int pageNumber, int pageSize, bool canViewPii,
        string? search = null, AdminUserSort? sort = null, bool pendingInvitationsOnly = false,
        CancellationToken cancellationToken = default)
    {
        var query = dbContext.Users.AsNoTracking().MatchingAdminSearch(search, canViewPii);

        if (pendingInvitationsOnly)
        {
            query = query.Where(user => user.InvitedAt != null);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var users = sort == AdminUserSort.Newest
            ? await GetNewestPageAsync(query, pageNumber, pageSize, cancellationToken)
            : await query
                .OrderedForAdminList(canViewPii)
                .Paginate(pageNumber, pageSize)
                .ToListAsync(cancellationToken);

        var userOutputs = await MapUsersToOutputsAsync(users, cancellationToken);

        return new AdminUserListOutput(userOutputs, totalCount, pageNumber, pageSize);
    }

    /// <inheritdoc />
    public async Task<Result<AdminUserOutput>> GetUserByIdAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());

        if (user is null)
        {
            return Result<AdminUserOutput>.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        var output = (await MapUsersToOutputsAsync([user], cancellationToken)).Single();
        return Result<AdminUserOutput>.Success(output);
    }

    /// <inheritdoc />
    public async Task<Result> AssignRoleAsync(Guid callerUserId, Guid userId, AssignRoleInput input,
        CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByNameAsync(input.Role);
        if (role is not { Scope: RoleScope.Platform })
        {
            return Result.Failure(ErrorMessages.Admin.RoleNotFound);
        }

        return await AssignResolvedRoleAsync(callerUserId, userId, role, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> AssignRoleByIdAsync(Guid callerUserId, Guid userId, Guid roleId,
        CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByIdAsync(roleId.ToString());
        if (role is not { Scope: RoleScope.Platform })
        {
            return Result.Failure(ErrorMessages.Admin.RoleNotFound, ErrorType.NotFound);
        }

        return await AssignResolvedRoleAsync(callerUserId, userId, role, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> RemoveRoleAsync(Guid callerUserId, Guid userId, string role,
        CancellationToken cancellationToken = default)
    {
        var roleEntity = await roleManager.FindByNameAsync(role);
        if (roleEntity is not { Scope: RoleScope.Platform })
        {
            return Result.Failure(ErrorMessages.Admin.RoleNotFound);
        }

        return await RemoveResolvedRoleAsync(callerUserId, userId, roleEntity, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> RemoveRoleByIdAsync(Guid callerUserId, Guid userId, Guid roleId,
        CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByIdAsync(roleId.ToString());
        if (role is not { Scope: RoleScope.Platform })
        {
            return Result.Failure(ErrorMessages.Admin.RoleNotFound, ErrorType.NotFound);
        }

        return await RemoveResolvedRoleAsync(callerUserId, userId, role, cancellationToken);
    }

    /// <summary>
    /// Assigns an already resolved role to a user. Every check and the write key on the role's id,
    /// never its name: a custom role can be renamed at runtime, and Identity's name-based
    /// <c>AddToRoleAsync</c> resolves the name again inside the store, where a concurrent rename could
    /// make it find no role or a different one. The assignment row is staged by
    /// <c>(UserId, RoleId)</c> and saved by <see cref="UserManager{TUser}.UpdateAsync"/>, which also
    /// checks and rotates the user's concurrency stamp exactly as <c>AddToRoleAsync</c> does.
    /// <para>
    /// Each attempt of the retrying execution strategy runs in one READ COMMITTED transaction that
    /// first locks the caller's and the target's accounts in id order (<c>FOR NO KEY UPDATE</c>, which
    /// holds off an administrative lock, deletion and stamp rotations of either account), then
    /// re-evaluates the caller's live authority: no administrative lock, the
    /// <c>platform.users.assign_roles</c> grant, hierarchy, role rank and escalation. The assignment,
    /// the role stamp, the target's new security stamp and the audit receipt commit together, and the
    /// authority is checked once more right before the commit. A retry after a commit attempt looks
    /// for the receipt once it holds both accounts, so a lost commit acknowledgement never repeats or
    /// misreports the change.
    /// </para>
    /// </summary>
    private async Task<Result> AssignResolvedRoleAsync(Guid callerUserId, Guid userId, ApplicationRole role,
        CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());

        if (user is null)
        {
            return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        var roleId = role.Id;
        var auditId = Guid.NewGuid();
        var isRetry = false;
        var commitAttempted = false;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        Result assignment;
        try
        {
            assignment = await strategy.ExecuteAsync(AttemptAssignmentAsync);
        }
        catch (Exception) when (commitAttempted)
        {
            // The database may have committed even if the outcome could not be verified
            await EvictAuthCachesAfterUncertainCommitAsync(userId);
            throw;
        }
        finally
        {
            // Nothing a rejected or failed attempt staged (the row, the stamps, the receipt) may reach a later save
            dbContext.ChangeTracker.Clear();
        }

        if (assignment.IsFailure)
        {
            return assignment;
        }

        logger.LogInformation("Role '{RoleId}' assigned to user '{TargetUserId}' by admin '{CallerUserId}'",
            roleId, userId, callerUserId);

        await InvalidateAuthCachesAsync(userId);

        return Result.Success();

        async Task<Result> AttemptAssignmentAsync()
        {
            var token = commitAttempted ? CancellationToken.None : cancellationToken;
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
                : await dbContext.Database.BeginTransactionAsync(token);

            // First statement, also on a retry: it waits out an in-flight commit before the receipt check
            await LockAccountsAsync(callerUserId, userId, token);

            if (commitAttempted && await dbContext.AuditEvents.AnyAsync(e => e.Id == auditId, CancellationToken.None))
            {
                return Result.Success();
            }

            if (isRetry)
            {
                // A failed attempt leaves the tracker dirty (rotated stamps, staged rows), and a
                // first attempt keeps the role read before it so a concurrent rename is still caught
                dbContext.ChangeTracker.Clear();
                var reloadedUser = await userManager.FindByIdAsync(userId.ToString());
                if (reloadedUser is null)
                {
                    return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
                }

                var reloadedRole = await roleManager.FindByIdAsync(roleId.ToString());
                if (reloadedRole is not { Scope: RoleScope.Platform })
                {
                    return Result.Failure(ErrorMessages.Admin.RoleNotFound, ErrorType.NotFound);
                }

                user = reloadedUser;
                role = reloadedRole;
            }

            isRetry = true;

            var authority = await AuthorizeAssignmentAsync(callerUserId, user, role, token);
            if (authority.IsFailure)
            {
                return authority;
            }

            if (await HoldsRoleAsync(userId, roleId, token))
            {
                return Result.Failure(ErrorMessages.Admin.RoleAlreadyAssigned);
            }

            // Any role that carries hierarchy authority (a stored rank above 0, ranked custom roles
            // included) needs a verified email; unranked custom roles are permission bundles only
            if (role.Rank > 0 && !user.EmailConfirmed)
            {
                return Result.Failure(ErrorMessages.Admin.EmailVerificationRequired);
            }

            // Save the role stamp with the assignment. Even a built-in role with a fixed rank
            // can gain permissions between the escalation check and this write. A concurrent
            // change must invalidate the checked grant and require a fresh decision.
            role.ConcurrencyStamp = Guid.NewGuid().ToString();
            dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
            // Invalidate access tokens carrying the old roles in the same commit; refresh tokens stay
            user.SecurityStamp = SecurityStampRotationExtensions.NewSecurityStamp();
            StageRoleChangeReceipt(auditId, AuditActions.AdminAssignRole, callerUserId, userId, role);

            IdentityResult result;
            try
            {
                result = await userManager.UpdateAsync(user);
            }
            catch (DbUpdateException ex) when (ex.InnerException is not PostgresException { IsTransient: true })
            {
                // A concurrent identical assignment (primary key) or a vanished user or role (foreign
                // key); stale user and role stamps surface as a failed IdentityResult instead
                logger.LogWarning(ex, "Saving role '{RoleId}' for user '{TargetUserId}' failed", roleId, userId);
                return Result.Failure(ErrorMessages.Admin.RoleAssignFailed);
            }

            if (!result.Succeeded)
            {
                logger.LogWarning("Assigning role '{RoleId}' failed for user '{TargetUserId}': {Errors}",
                    roleId, userId, string.Join(", ", result.Errors.Select(e => e.Code)));
                return Result.Failure(ErrorMessages.Admin.RoleAssignFailed);
            }

            // The save can wait on the target's other writers. Recheck while everything can still roll back.
            var recheck = await AuthorizeAssignmentAsync(callerUserId, user, role, token);
            if (recheck.IsFailure)
            {
                return recheck;
            }

            commitAttempted = true;
            // Not cancellable: a commit cancelled by a client disconnect can still be saved
            await transaction.CommitAsync(CancellationToken.None);
            return Result.Success();
        }
    }

    /// <summary>
    /// Checks everything an assignment needs from the caller: no administrative lock, the
    /// <c>platform.users.assign_roles</c> grant, a rank above the target and the role, and every
    /// permission the role effectively grants. Runs inside every attempt, so a grant lost while the
    /// request waited is never used.
    /// </summary>
    private async Task<Result> AuthorizeAssignmentAsync(Guid callerUserId, ApplicationUser user, ApplicationRole role,
        CancellationToken cancellationToken)
    {
        var hierarchy = await EnforceHierarchyAsync(callerUserId, user, cancellationToken,
            AppPermissions.PlatformUsers.AssignRoles);
        if (hierarchy.IsFailure)
        {
            return hierarchy;
        }

        if (UserAssignmentAuthority.EvaluateRoleRank(hierarchy.Value, role.Rank) is not null)
        {
            return Result.Failure(ErrorMessages.Admin.RoleAssignAboveRank);
        }

        // Every assignment is escalation-checked: any role's permission set can be expanded at
        // runtime, so system roles are not exempt. Callers holding the target's
        // permissions (or the wildcard) pass; roles granting nothing pass unconditionally.
        return await EnforceRolePermissionEscalationAsync(role, hierarchy.Value);
    }

    /// <summary>
    /// Removes an already resolved role from a user. The membership checks and the delete key on the
    /// role's id, never its name, so a concurrent rename cannot redirect the removal to another role
    /// (a removal writes no role stamp that would catch it). The assignment row is deleted by
    /// <c>(UserId, RoleId)</c> and saved by <see cref="UserManager{TUser}.UpdateAsync"/>, which also
    /// checks and rotates the user's concurrency stamp exactly as <c>RemoveFromRoleAsync</c> does.
    /// The removal, the target's new security stamp and the audit receipt commit together.
    /// </summary>
    private async Task<Result> RemoveResolvedRoleAsync(Guid callerUserId, Guid userId, ApplicationRole role,
        CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());

        if (user is null)
        {
            return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        if (callerUserId == userId)
        {
            return Result.Failure(ErrorMessages.Admin.RoleSelfRemove);
        }

        var roleId = role.Id;
        var auditId = Guid.NewGuid();

        // Lockout invariant: removing this one assignment may not leave zero platform
        // operators (a user holding two operator roles may still drop one). Startup validation
        // keeps every platform-operator definition at the highest rank of all roles, so for
        // every seeded operator role (today only Superuser) the rank gate above fires first; the
        // guard is defense in depth for a stored operator row outside the definitions, such as a
        // hand-edited platform-operator role below the top rank.
        //
        // Capture, mutation and re-check share one transaction so two concurrent removals
        // against the last two platform operators cannot jointly leave zero holders, and a
        // target that becomes an operator concurrently cannot slip past a stale capture.
        // Serializable is required: at READ COMMITTED a reader neither blocks on nor sees a
        // concurrent uncommitted delete of a different row, so both re-checks could still
        // pass; under serializable isolation Postgres aborts one transaction as transient and
        // the retrying execution strategy re-runs it, where the fresh capture fails with the
        // stable error code. The InMemory test provider is not relational and ignores
        // transactions, hence the provider guard.
        var isRetry = false;
        var commitAttempted = false;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        Result removal;
        try
        {
            removal = await strategy.ExecuteAsync(async () =>
            {
                try
                {
                    return await AttemptRemovalAsync();
                }
                catch (Exception exception) when (!commitAttempted && PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // Rolled back, so the request may be repeated. Once a commit was attempted, only the
                    // retry's receipt check may decide the outcome, so the strategy retries instead.
                    logger.LogWarning("Removing role '{RoleId}' from user '{TargetUserId}' timed out waiting for a lock",
                        roleId, userId);
                    return Result.Failure(ErrorMessages.Admin.AccountChangeBusy, ErrorType.Conflict);
                }
            });
        }
        catch (Exception) when (commitAttempted)
        {
            // The database may have committed even if the outcome could not be verified
            await EvictAuthCachesAfterUncertainCommitAsync(userId);
            throw;
        }
        finally
        {
            // Nothing a rejected or failed attempt staged (the deletion, the stamps, the receipt) may reach a later save
            dbContext.ChangeTracker.Clear();
        }

        if (removal.IsFailure)
        {
            return removal;
        }

        logger.LogInformation("Role '{RoleId}' removed from user '{TargetUserId}' by admin '{CallerUserId}'",
            roleId, userId, callerUserId);

        await InvalidateAuthCachesAsync(userId);

        return Result.Success();

        async Task<Result> AttemptRemovalAsync()
        {
            var token = commitAttempted ? CancellationToken.None : cancellationToken;
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, token)
                : await dbContext.Database.BeginTransactionAsync(token);

            // First statement: wait for any other deletion, operator demotion or administrative lock to end,
            // including an earlier attempt's commit whose acknowledgement was lost
            await platformOperatorGuard.SerializeOperatorChangesAsync(token);

            // Only this request's receipt proves an unacknowledged commit: a missing assignment alone
            // could mean another administrator removed it after this request's rollback
            if (commitAttempted && await dbContext.AuditEvents.AnyAsync(e => e.Id == auditId, CancellationToken.None))
            {
                return Result.Success();
            }

            if (isRetry)
            {
                // A failed attempt leaves the change tracker dirty (Identity rotated the
                // tracked user's ConcurrencyStamp and staged row changes that were rolled
                // back), so retry from a clean tracker and freshly loaded rows.
                dbContext.ChangeTracker.Clear();
                var reloadedUser = await userManager.FindByIdAsync(userId.ToString());
                if (reloadedUser is null)
                {
                    return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
                }

                var reloadedRole = await roleManager.FindByIdAsync(roleId.ToString());
                if (reloadedRole is not { Scope: RoleScope.Platform })
                {
                    return Result.Failure(ErrorMessages.Admin.RoleNotFound, ErrorType.NotFound);
                }

                user = reloadedUser;
                role = reloadedRole;
            }

            isRetry = true;

            // Re-evaluate the caller and target inside every serializable attempt, after the gate:
            // the caller may have been locked or lost the grant while this request waited
            var authority = await AuthorizeRemovalAsync(callerUserId, user, role, token);
            if (authority.IsFailure)
            {
                return authority;
            }

            var assignment = await dbContext.UserRoles
                .SingleOrDefaultAsync(ur => ur.UserId == userId && ur.RoleId == roleId, token);
            if (assignment is null)
            {
                return Result.Failure(ErrorMessages.Admin.RoleNotAssigned);
            }

            var operatorCapture = await platformOperatorGuard.CaptureForRoleRemovalAsync(userId, roleId,
                ErrorMessages.Admin.LastRoleHolder, token);
            if (operatorCapture.IsFailure)
            {
                return operatorCapture;
            }

            dbContext.UserRoles.Remove(assignment);
            // Invalidate access tokens carrying the old roles in the same commit; refresh tokens stay
            user.SecurityStamp = SecurityStampRotationExtensions.NewSecurityStamp();
            StageRoleChangeReceipt(auditId, AuditActions.AdminRemoveRole, callerUserId, userId, role);
            var result = await userManager.UpdateAsync(user);
            if (!result.Succeeded)
            {
                logger.LogWarning("Removing role '{RoleId}' failed for user '{TargetUserId}': {Errors}",
                    roleId, userId, string.Join(", ", result.Errors.Select(e => e.Code)));
                return Result.Failure(ErrorMessages.Admin.RoleRemoveFailed);
            }

            var recheck = await platformOperatorGuard.RecheckAsync(operatorCapture.Value, token);
            if (recheck.IsFailure)
            {
                return recheck;
            }

            commitAttempted = true;
            // Not cancellable: a commit cancelled by a client disconnect can still be saved
            await transaction.CommitAsync(CancellationToken.None);
            return Result.Success();
        }
    }

    /// <summary>
    /// Checks everything a removal needs from the caller: no administrative lock, the
    /// <c>platform.users.assign_roles</c> grant and a rank above the target and the role.
    /// </summary>
    private async Task<Result> AuthorizeRemovalAsync(Guid callerUserId, ApplicationUser user, ApplicationRole role,
        CancellationToken cancellationToken)
    {
        var hierarchy = await EnforceHierarchyAsync(callerUserId, user, cancellationToken,
            AppPermissions.PlatformUsers.AssignRoles);
        if (hierarchy.IsFailure)
        {
            return hierarchy;
        }

        return UserAssignmentAuthority.EvaluateRoleRank(hierarchy.Value, role.Rank) is null
            ? Result.Success()
            : Result.Failure(ErrorMessages.Admin.RoleRemoveAboveRank);
    }

    /// <summary>
    /// Locks the caller's and the target's accounts in id order (<c>FOR NO KEY UPDATE</c>) for the rest of the
    /// transaction. An administrative lock, a deletion or a stamp rotation of either account (a permission change
    /// on one of the caller's roles rotates the caller's stamp) waits for this transaction, or this one waits for
    /// it and then reads its outcome. A no-op on the non-relational test provider.
    /// <para>
    /// With <paramref name="forUpdate"/> both rows are locked <c>FOR UPDATE</c> instead, in the same id order, which also
    /// holds off every new refresh token and two-factor challenge of either account until the commit (see
    /// <see cref="RefreshTokenRevocationExtensions"/>), so a session revocation in this transaction is complete.
    /// </para>
    /// </summary>
    private async Task LockAccountsAsync(Guid callerUserId, Guid userId, CancellationToken cancellationToken,
        bool forUpdate = false)
    {
        if (!dbContext.Database.IsRelational())
        {
            return;
        }

        var accounts = new[] { callerUserId, userId }.Distinct().ToArray();
        if (forUpdate)
        {
            await dbContext.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({accounts}) ORDER BY "Id" FOR UPDATE""",
                cancellationToken);
            return;
        }

        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({accounts}) ORDER BY "Id" FOR NO KEY UPDATE""",
            cancellationToken);
    }

    /// <summary>
    /// Stages the audit receipt of a role change in its transaction, so the change never commits without it and
    /// a retry can tell an unacknowledged commit from a rollback by its id.
    /// </summary>
    private void StageRoleChangeReceipt(Guid auditId, string action, Guid callerUserId, Guid userId, ApplicationRole role) =>
        dbContext.AuditEvents.Add(new AuditEvent
        {
            Id = auditId,
            UserId = callerUserId,
            Action = action,
            TargetEntityType = AuditTargetTypes.User,
            TargetEntityId = userId,
            Metadata = JsonSerializer.Serialize(new { role = role.Name, roleId = role.Id }),
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        });

    /// <summary>
    /// Evicts the auth caches of a user whose change may have committed without acknowledgement, logging instead
    /// of throwing so the original exception is preserved.
    /// </summary>
    private async Task EvictAuthCachesAfterUncertainCommitAsync(Guid userId)
    {
        try
        {
            await InvalidateAuthCachesAsync(userId);
        }
        catch (Exception cacheError)
        {
            logger.LogError(cacheError, "Cache eviction failed after an uncertain change of {TargetUserId}", userId);
        }
    }

    /// <summary>
    /// Whether the user holds the role, matched by role id so a rename never changes the answer.
    /// </summary>
    private Task<bool> HoldsRoleAsync(Guid userId, Guid roleId, CancellationToken cancellationToken)
        => dbContext.UserRoles.AnyAsync(ur => ur.UserId == userId && ur.RoleId == roleId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// An administrative lock revokes sessions (refresh tokens, two-factor challenges and session records) and records the
    /// audit event in one transaction.
    /// Automatic lockouts after failed sign-ins leave existing sessions intact.
    /// The sole eligible platform operator is never locked, whatever rank the operator role was given.
    /// </remarks>
    public Task<Result> LockUserAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default) =>
        ChangeLockAsync(callerUserId, userId, locking: true, cancellationToken);

    /// <inheritdoc />
    public Task<Result> UnlockUserAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default) =>
        ChangeLockAsync(callerUserId, userId, locking: false, cancellationToken);

    private async Task<Result> ChangeLockAsync(Guid callerUserId, Guid userId, bool locking,
        CancellationToken cancellationToken)
    {
        Guid? firstLockId = null;
        var observedLock = false;
        var auditId = Guid.NewGuid();
        ApplicationUser? changedUser = null;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        Result lockResult;
        try
        {
            lockResult = await strategy.ExecuteAsync(async () =>
            {
                try
                {
                    return await AttemptLockChangeAsync();
                }
                catch (Exception exception) when (changedUser is null && PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // Rolled back, so the request may be repeated. Once a commit was attempted, only the
                    // retry's receipt check may decide the outcome, so the strategy retries instead.
                    logger.LogWarning("Changing the lock of user '{TargetUserId}' timed out waiting for a lock", userId);
                    return Result.Failure(ErrorMessages.Admin.AccountChangeBusy, ErrorType.Conflict);
                }
            });

            async Task<Result> AttemptLockChangeAsync()
            {
                dbContext.ChangeTracker.Clear();
                var token = changedUser is null ? cancellationToken : CancellationToken.None;
                await using var transaction = dbContext.Database.IsRelational()
                    ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
                    : await dbContext.Database.BeginTransactionAsync(token);

                // Wait for any deletion, operator demotion or other administrative lock to end. READ COMMITTED
                // then reads their outcome in every later statement, including the token revocation below.
                await platformOperatorGuard.SerializeOperatorChangesAsync(token);
                var user = await dbContext.LockUserRowAsync(userId, token);

                // Wait out any in-flight commit before checking the receipt. An intervening
                // unlock or stamp change must never cause a successful lock to run twice.
                if (changedUser is not null && await dbContext.AuditEvents.AnyAsync(e => e.Id == auditId, token))
                {
                    return Result.Success();
                }

                // Only commit verification outlives the request. A fresh attempt can
                // still respect cancellation before changing the account.
                var active = await dbContext.Set<AdministrativeLock>().SingleOrDefaultAsync(
                    l => l.UserId == userId, cancellationToken);
                var authorized = await AuthorizeLockAsync(callerUserId, user, locking, active is not null, cancellationToken);
                if (authorized.IsFailure || user is null)
                {
                    return authorized;
                }

                if (observedLock && firstLockId != active?.LockId)
                {
                    // A retry must not release a later incident or undo an intervening recovery.
                    return Result.Failure(locking ? ErrorMessages.Admin.LockFailed : ErrorMessages.Admin.UnlockFailed);
                }

                firstLockId = active?.LockId;
                observedLock = true;
                var utcNow = timeProvider.GetUtcNow();
                if (locking)
                {
                    if (active is null)
                    {
                        dbContext.Add(new AdministrativeLock { UserId = userId, LockId = auditId });
                    }
                    else
                    {
                        active.LockId = auditId;
                    }

                    // Invalidate every prior ownership in the same commit, without enumerating workspaces.
                    // An account unlock only clears the active incident. This marker survives it.
                    var revocation = await dbContext.Set<OwnershipRevocation>().SingleOrDefaultAsync(
                        r => r.UserId == userId, cancellationToken);
                    if (revocation is null)
                    {
                        dbContext.Add(new OwnershipRevocation { UserId = userId, LockId = auditId });
                    }
                    else
                    {
                        revocation.LockId = auditId;
                    }

                    // Keep the existing Identity and client lockout signal alongside the incident record.
                    user.LockoutEnd = utcNow.AddYears(100);
                    user.SecurityStamp = SecurityStampRotationExtensions.NewSecurityStamp();
                }
                else
                {
                    if (active is not null)
                    {
                        dbContext.Remove(active);
                    }

                    user.LockoutEnd = null;
                    user.AccessFailedCount = 0;
                }

                user.ConcurrencyStamp = Guid.NewGuid().ToString();
                dbContext.AuditEvents.Add(new AuditEvent
                {
                    Id = auditId,
                    Action = locking ? AuditActions.AdminLockUser : AuditActions.AdminUnlockUser,
                    Metadata = !locking && firstLockId is { } lockId ? JsonSerializer.Serialize(new { lockId }) : null,
                    UserId = callerUserId,
                    TargetEntityType = AuditTargetTypes.User,
                    TargetEntityId = userId,
                    CreatedAt = utcNow.UtcDateTime
                });
                await dbContext.SaveChangesAsync(cancellationToken);
                if (locking)
                {
                    await dbContext.InvalidateUserRefreshTokensAsync(userId, logger);
                    await dbContext.InvalidateTwoFactorChallengesAsync(userId);
                    await dbContext.RevokeUserSessionRecordsAsync(userId, utcNow.UtcDateTime);
                }

                // Revocation can wait on a concurrent token refresh. Recheck grants
                // after the wait, while all writes can still roll back together.
                var recheck = await AuthorizeLockAsync(callerUserId, user, locking, active is not null, cancellationToken);
                if (recheck.IsFailure)
                {
                    return recheck;
                }

                changedUser = user;
                await transaction.CommitAsync(CancellationToken.None);
                return Result.Success();
            }
        }
        catch (Exception) when (changedUser is not null)
        {
            // The database may have committed even if the outcome could not be verified.
            // Evict the profile and legacy stamp, but preserve the original exception.
            try
            {
                await InvalidateAuthCachesAsync(userId);
            }
            catch (Exception cacheError)
            {
                logger.LogError(cacheError, "Cache eviction failed after uncertain lock of {TargetUserId}", userId);
            }

            throw;
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }

        if (lockResult.IsFailure || changedUser is null)
        {
            return lockResult;
        }

        if (!locking)
        {
            logger.LogInformation("User '{TargetUserId}' has been unlocked by admin '{CallerUserId}'",
                userId, callerUserId);
            await InvalidateUserCacheAsync(userId);
            return Result.Success();
        }

        logger.LogWarning("User '{TargetUserId}' has been locked out by admin '{CallerUserId}'",
            userId, callerUserId);

        try
        {
            await InvalidateAuthCachesAsync(userId);
        }
        finally
        {
            // The owner is notified even if cache eviction throws
            await SendAdminLockEmailAsync(changedUser);
        }

        return Result.Success();
    }

    private async Task InvalidateAuthCachesAsync(Guid userId)
    {
        try
        {
            await hybridCache.RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
        }
        finally
        {
            await InvalidateUserCacheAsync(userId);
        }
    }

    // Before reconciliation a legacy administrative lock can exist without an incident.
    // Never release a duration longer than the configured throttle through ordinary operator unlock.
    private bool NeedsIncidentReview(ApplicationUser user, bool hasIncident, DateTimeOffset now) =>
        hasIncident || user.LockoutEnd - now > userManager.Options.Lockout.DefaultLockoutTimeSpan;

    /// <summary>Rechecks authority for each lock or unlock attempt and again before commit.</summary>
    private async Task<Result> AuthorizeLockAsync(Guid callerUserId, ApplicationUser? user, bool locking, bool hasIncident,
        CancellationToken cancellationToken)
    {
        if (user is null)
        {
            return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        if (callerUserId == user.Id)
        {
            return Result.Failure(locking ? ErrorMessages.Admin.LockSelfAction : ErrorMessages.Admin.HierarchyInsufficient);
        }

        var hierarchy = await EnforceHierarchyAsync(callerUserId, user, cancellationToken,
            AppPermissions.PlatformUsers.Manage);
        if (!hierarchy.IsSuccess)
        {
            return hierarchy;
        }

        if (!locking)
        {
            // Recovering an administratively locked operator requires a separate, audited peer action.
            return NeedsIncidentReview(user, hasIncident, timeProvider.GetUtcNow())
                && await platformOperatorGuard.IsOperatorAsync(user.Id, cancellationToken)
                ? Result.Failure(ErrorMessages.Admin.OperatorUnlockRequiresRecovery)
                : Result.Success();
        }

        if (!user.LockoutEnabled)
        {
            logger.LogWarning("Lock failed for user '{TargetUserId}': lockout is not enabled for the account", user.Id);
            return Result.Failure(ErrorMessages.Admin.LockFailed);
        }

        // Defense in depth below the rank gate: a stored operator role can sit below the caller's rank
        return await platformOperatorGuard.CheckAdministrativeLockAsync(user.Id,
            ErrorMessages.Admin.LastPlatformOperatorCannotLock, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> DeleteUserAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());

        if (user is null)
        {
            return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        if (callerUserId == userId)
        {
            return Result.Failure(ErrorMessages.Admin.DeleteSelfAction);
        }

        var hadAvatar = false;
        var deletion = new AccountDeletion(dbContext, userManager, platformOperatorGuard, timeProvider, logger);
        var deletionResult = await deletion.ExecuteAsync(user, callerUserId, async target =>
        {
            hadAvatar = target.HasAvatar;
            return await EnforceHierarchyAsync(callerUserId, target, cancellationToken,
                AppPermissions.PlatformUsers.Manage);
        }, cancellationToken);
        if (deletionResult.IsFailure)
        {
            return deletionResult;
        }

        logger.LogWarning("User '{TargetUserId}' has been deleted by admin '{CallerUserId}'",
            userId, callerUserId);

        // Committed deletion removes refresh tokens and makes the account lookup fail.
        // Invalidate the legacy stamp key for deployments with a shared cache during upgrade.
        await hybridCache.RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);

        // Clean up avatar from storage if present (best-effort, never blocks the response)
        if (hadAvatar)
        {
            var avatarDeleteResult = await fileStorageService.DeleteAsync($"avatars/{userId}.webp", CancellationToken.None);
            if (!avatarDeleteResult.IsSuccess)
            {
                logger.LogWarning("Failed to delete avatar for user {TargetUserId} during admin deletion: {Error}",
                    userId, avatarDeleteResult.Error);
            }
        }

        await InvalidateUserCacheAsync(userId);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AdminRoleOutput>> GetRolesAsync(Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var caller = await roleAuthorityResolver.ResolvePlatformAsync(callerUserId, cancellationToken);
        var catalog = await RoleCatalogReader.LoadAsync(dbContext, cancellationToken);

        // Reported like every other reader: only the permissions each role effectively grants. The
        // flags come from the same pure rule as the role detail, so the two always agree.
        return catalog
            .Select(entry =>
            {
                var role = entry.Role;
                var decision = RoleManageAuthority.Evaluate(caller, role, entry.AuthorityPermissions);

                return new AdminRoleOutput(
                    role.Id,
                    role.Name ?? string.Empty,
                    role.Description,
                    role.IsSystem,
                    entry.UserCount,
                    entry.Permissions,
                    role.Rank,
                    role.Scope,
                    RoleAuthorityRules.IsPlatformOperatorRole(role.Scope, role.GrantsAllPermissions),
                    decision.CanManage,
                    decision.CanEditDescription,
                    decision.HeldByCaller,
                    decision.LockReason,
                    decision.MissingPermissions);
            })
            .ToList();
    }

    /// <inheritdoc />
    public async Task<Result<UserRoleAssignmentOutput>> GetUserRoleAssignmentAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result<UserRoleAssignmentOutput>.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        // Use the same platform-only ranks and grants as the mutations.
        var caller = await roleAuthorityResolver.ResolvePlatformAsync(callerUserId, cancellationToken);
        var target = await roleAuthorityResolver.ResolvePlatformAsync(userId, cancellationToken);
        var catalog = await RoleCatalogReader.LoadAsync(dbContext, cancellationToken);

        var isSelf = callerUserId == userId;
        var relation = UserAssignmentAuthority.Relate(isSelf, caller, target);
        var outranks = relation == UserHierarchyRelation.CallerOutranks;
        var canAssignRoles = PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformUsers.AssignRoles]);
        // Missing permissions name the role's permissions, which only platform.roles.view holders may list
        var canViewRoles = PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformRoles.View]);

        // Matched by role id against the resolved authority, never by name, so a role that shares a
        // name with a held one is never reported as held
        var heldRoleIds = target.RoleIds.ToHashSet();

        var callerHighestRoles = HighestRoles(caller);
        var targetHighestRoles = HighestRoles(target);

        var currentRoles = catalog
            .Where(entry => heldRoleIds.Contains(entry.Role.Id))
            .Select(entry =>
            {
                var role = entry.Role;
                var decision = UserAssignmentAuthority.EvaluateRemove(caller, target, isSelf, role.Rank);
                return new AssignedRoleOutput(role.Id, role.Name ?? string.Empty, role.Rank, role.Scope,
                    role.IsSystem, decision.Allowed, decision.LockReason);
            })
            .ToList();

        IReadOnlyList<AssignableRoleOutput> assignableRoles = canAssignRoles
            ? catalog
                .Where(entry => !heldRoleIds.Contains(entry.Role.Id))
                .Select(entry =>
                {
                    var role = entry.Role;
                    var decision = UserAssignmentAuthority.EvaluateAssign(caller, target, isSelf, role.Rank,
                        entry.AuthorityPermissions, user.EmailConfirmed, canViewRoles);
                    return new AssignableRoleOutput(role.Id, role.Name ?? string.Empty, role.Rank, role.Scope,
                        role.IsSystem, decision.Allowed, decision.LockReason, decision.MissingPermissions);
                })
                .ToList()
            : [];

        return Result<UserRoleAssignmentOutput>.Success(new UserRoleAssignmentOutput(
            relation,
            caller.HierarchyRank,
            target.HierarchyRank,
            callerHighestRoles,
            targetHighestRoles,
            outranks && PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformUsers.Manage]),
            outranks && canAssignRoles,
            outranks && PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformUsers.ManageTwoFactor]),
            // The rule GetUserAuditTrailAsync applies
            isSelf || outranks,
            currentRoles,
            assignableRoles));

        // The roles held at the authority's rank, by id like every other match here. An empty
        // authority holds no roles, so it names none.
        List<RoleReferenceOutput> HighestRoles(UserAuthority authority)
        {
            var roleIds = authority.RoleIds.ToHashSet();
            return catalog
                .Where(entry => roleIds.Contains(entry.Role.Id) && entry.Role.Rank == authority.HierarchyRank)
                .Select(entry => new RoleReferenceOutput(entry.Role.Id, entry.Role.Name ?? string.Empty))
                .OrderBy(role => role.Name, StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The confirmation and its audit receipt commit together, under the caller's live authority
    /// (<see cref="ChangeManagedAccountAsync"/>).
    /// </remarks>
    public async Task<Result> VerifyEmailAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default)
    {
        var auditId = Guid.NewGuid();
        var (outcome, _) = await ChangeManagedAccountAsync(callerUserId, userId, AppPermissions.PlatformUsers.Manage,
            revokesSessions: false, ConfirmAsync, () => HasReceiptAsync(auditId), cancellationToken);
        if (outcome.IsFailure)
        {
            return outcome;
        }

        logger.LogInformation("Email for user '{TargetUserId}' manually verified by admin '{CallerUserId}'",
            userId, callerUserId);

        await InvalidateUserCacheAsync(userId);

        return Result.Success();

        async Task<Result> ConfirmAsync(ApplicationUser user, CancellationToken token)
        {
            if (user.EmailConfirmed)
            {
                return Result.Failure(ErrorMessages.Auth.EmailAlreadyVerified);
            }

            var confirmationToken = await userManager.GenerateEmailConfirmationTokenAsync(user);
            var confirmResult = await userManager.ConfirmEmailAsync(user, confirmationToken);
            if (!confirmResult.Succeeded)
            {
                logger.LogWarning("ConfirmEmailAsync failed for user '{TargetUserId}': {Errors}",
                    userId, string.Join(", ", confirmResult.Errors.Select(e => e.Code)));
                return Result.Failure(ErrorMessages.Admin.EmailVerificationFailed);
            }

            StageAccountChangeReceipt(auditId, AuditActions.AdminVerifyEmail, callerUserId, userId, metadata: null);
            await dbContext.SaveChangesAsync(token);
            return Result.Success();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The reset token is stored under the caller's live authority (<see cref="ChangeManagedAccountAsync"/>); the
    /// email and the audit event follow the commit.
    /// </remarks>
    public async Task<Result> SendPasswordResetAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default)
    {
        string? opaqueToken = null;
        var (outcome, user) = await ChangeManagedAccountAsync(callerUserId, userId,
            AppPermissions.PlatformUsers.Manage, revokesSessions: false, StoreTokenAsync, TokenStoredAsync,
            cancellationToken);
        if (outcome.IsFailure || user is null || opaqueToken is null)
        {
            return outcome;
        }

        var email = user.Email ?? user.UserName ?? string.Empty;
        var resetUrl = $"{_emailOptions.FrontendBaseUrl.TrimEnd('/')}/reset-password?token={opaqueToken}";

        var model = new AdminResetPasswordModel(resetUrl, _emailTokenOptions.Lifetime.ToHumanReadable());
        // Not cancellable: a send cancelled while the mail server accepts the message would skip the audit event
        await templatedEmailSender.SendSafeAsync(EmailTemplateNames.AdminResetPassword, model, email,
            CancellationToken.None);

        logger.LogInformation("Password reset email sent for user '{TargetUserId}' by admin '{CallerUserId}'",
            userId, callerUserId);

        await auditService.LogAsync(AuditActions.AdminSendPasswordReset, userId: callerUserId,
            targetEntityType: AuditTargetTypes.User, targetEntityId: userId, ct: CancellationToken.None);

        return Result.Success();

        async Task<Result> StoreTokenAsync(ApplicationUser target, CancellationToken token)
        {
            var identityToken = await userManager.GeneratePasswordResetTokenAsync(target);
            opaqueToken = await emailTokenService.CreateAsync(target.Id, identityToken, EmailTokenPurpose.PasswordReset,
                token);
            return Result.Success();
        }

        // A retry after an unacknowledged commit reuses the stored token instead of minting a second one
        Task<bool> TokenStoredAsync()
        {
            if (opaqueToken is null)
            {
                return Task.FromResult(false);
            }

            var hash = HashHelper.Sha256(opaqueToken);
            return dbContext.EmailTokens.AnyAsync(t => t.Token == hash, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Disabling two-factor authentication, resetting the authenticator key, revoking every session (refresh tokens,
    /// open two-factor challenges and session records) and the audit receipt commit together, under the caller's
    /// live authority (<see cref="ChangeManagedAccountAsync"/>). Cache eviction and the owner's email follow the commit.
    /// </remarks>
    public async Task<Result> DisableTwoFactorAsync(Guid callerUserId, Guid userId, string? reason,
        CancellationToken cancellationToken = default)
    {
        if (callerUserId == userId)
        {
            return await userManager.FindByIdAsync(userId.ToString()) is null
                ? Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound)
                : Result.Failure(ErrorMessages.Admin.DisableTwoFactorSelfAction);
        }

        var auditId = Guid.NewGuid();
        var (outcome, user) = await ChangeManagedAccountAsync(callerUserId, userId,
            AppPermissions.PlatformUsers.ManageTwoFactor, revokesSessions: true, DisableAsync,
            () => HasReceiptAsync(auditId), cancellationToken);
        if (outcome.IsFailure || user is null)
        {
            return outcome;
        }

        logger.LogWarning("Two-factor authentication disabled for user '{TargetUserId}' by admin '{CallerUserId}'",
            userId, callerUserId);

        try
        {
            await InvalidateAuthCachesAsync(userId);
        }
        finally
        {
            // The owner is notified even if cache eviction throws
            var email = user.Email ?? user.UserName ?? string.Empty;
            var model = new AdminDisableTwoFactorModel(user.UserName ?? email, reason);
            await templatedEmailSender.SendSafeAsync(EmailTemplateNames.AdminDisableTwoFactor, model, email,
                CancellationToken.None);
        }

        return Result.Success();

        async Task<Result> DisableAsync(ApplicationUser target, CancellationToken token)
        {
            if (!await userManager.GetTwoFactorEnabledAsync(target))
            {
                return Result.Failure(ErrorMessages.Admin.TwoFactorNotEnabled);
            }

            // Both rotate the security stamp, which invalidates access tokens in the same commit
            var disableResult = await userManager.SetTwoFactorEnabledAsync(target, false);
            if (!disableResult.Succeeded)
            {
                logger.LogWarning("SetTwoFactorEnabledAsync (disable) failed for user '{TargetUserId}': {Errors}",
                    userId, string.Join(", ", disableResult.Errors.Select(e => e.Code)));
                return Result.Failure(ErrorMessages.Admin.DisableTwoFactorFailed);
            }

            var resetResult = await userManager.ResetAuthenticatorKeyAsync(target);
            if (!resetResult.Succeeded)
            {
                logger.LogWarning("ResetAuthenticatorKeyAsync failed for user '{TargetUserId}': {Errors}",
                    userId, string.Join(", ", resetResult.Errors.Select(e => e.Code)));
                return Result.Failure(ErrorMessages.Admin.DisableTwoFactorFailed);
            }

            // The target's row is locked FOR UPDATE, so every session issued before the lock is read and revoked
            // here, and every later issuance waits for the commit and sees the rotated stamp
            await dbContext.InvalidateUserRefreshTokensAsync(userId, logger);
            await dbContext.InvalidateTwoFactorChallengesAsync(userId);
            await dbContext.RevokeUserSessionRecordsAsync(userId, timeProvider.GetUtcNow().UtcDateTime);

            var metadata = reason is not null ? JsonSerializer.Serialize(new { reason }) : null;
            StageAccountChangeReceipt(auditId, AuditActions.AdminDisableTwoFactor, callerUserId, userId, metadata);
            await dbContext.SaveChangesAsync(token);
            return Result.Success();
        }
    }

    /// <summary>
    /// Changes another user's account under the caller's live authority. Each attempt of the retrying execution
    /// strategy opens a READ COMMITTED transaction, locks the caller's and the target's rows first
    /// (<see cref="LockAccountsAsync"/>), so a concurrent administrative lock, deletion or grant change of either
    /// account commits before (and is read) or waits for this one. It then reloads the target and checks the caller's
    /// administrative lock, rank and <paramref name="requiredPermission"/> (<see cref="EnforceHierarchyAsync"/>)
    /// before <paramref name="applyAsync"/> writes, and again after it, since its writes can wait on other
    /// transactions. A retry after an unacknowledged commit asks <paramref name="isCommittedAsync"/> after the locks,
    /// which wait out an in-flight commit, so the change is never applied twice. Email, audit events logged through
    /// <see cref="IAuditService"/> and cache eviction belong to the caller, after this returns.
    /// </summary>
    /// <param name="callerUserId">The acting administrator.</param>
    /// <param name="userId">The account to change.</param>
    /// <param name="requiredPermission">The grant the endpoint required, checked again live.</param>
    /// <param name="revokesSessions">Locks both rows <c>FOR UPDATE</c> so the change can revoke sessions completely.</param>
    /// <param name="applyAsync">Validates and saves the change inside the transaction.</param>
    /// <param name="isCommittedAsync">Whether an earlier attempt's commit already saved the change.</param>
    /// <param name="cancellationToken">Cancels a fresh attempt; commit verification is not cancellable.</param>
    /// <returns>The outcome and, on success, the changed user (no longer tracked).</returns>
    private async Task<(Result Outcome, ApplicationUser? User)> ChangeManagedAccountAsync(Guid callerUserId,
        Guid userId, string requiredPermission, bool revokesSessions,
        Func<ApplicationUser, CancellationToken, Task<Result>> applyAsync, Func<Task<bool>> isCommittedAsync,
        CancellationToken cancellationToken)
    {
        ApplicationUser? changedUser = null;
        var commitAttempted = false;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        Result outcome;
        try
        {
            outcome = await strategy.ExecuteAsync(AttemptAsync);
        }
        catch (Exception) when (commitAttempted)
        {
            // The database may have committed even if the outcome could not be verified
            await EvictAuthCachesAfterUncertainCommitAsync(userId);
            throw;
        }
        finally
        {
            // Nothing a rejected or failed attempt staged may reach a later save
            dbContext.ChangeTracker.Clear();
        }

        return (outcome, outcome.IsSuccess ? changedUser : null);

        async Task<Result> AttemptAsync()
        {
            var token = commitAttempted ? CancellationToken.None : cancellationToken;
            dbContext.ChangeTracker.Clear();
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
                : await dbContext.Database.BeginTransactionAsync(token);

            await LockAccountsAsync(callerUserId, userId, token, revokesSessions);

            var user = await userManager.FindByIdAsync(userId.ToString());
            if (user is null)
            {
                return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
            }

            if (commitAttempted && await isCommittedAsync())
            {
                changedUser = user;
                return Result.Success();
            }

            var authority = await EnforceHierarchyAsync(callerUserId, user, token, requiredPermission);
            if (authority.IsFailure)
            {
                return authority;
            }

            var applied = await applyAsync(user, token);
            if (applied.IsFailure)
            {
                return applied;
            }

            var recheck = await EnforceHierarchyAsync(callerUserId, user, token, requiredPermission);
            if (recheck.IsFailure)
            {
                return recheck;
            }

            changedUser = user;
            commitAttempted = true;
            // Not cancellable: a commit cancelled by a client disconnect can still be saved
            await transaction.CommitAsync(CancellationToken.None);
            return Result.Success();
        }
    }

    /// <summary>
    /// Stages the audit receipt of an account change in its transaction, so the change never commits without it and
    /// a retry can tell an unacknowledged commit from a rollback by its id.
    /// </summary>
    private void StageAccountChangeReceipt(Guid auditId, string action, Guid callerUserId, Guid userId,
        string? metadata) =>
        dbContext.AuditEvents.Add(new AuditEvent
        {
            Id = auditId,
            UserId = callerUserId,
            Action = action,
            TargetEntityType = AuditTargetTypes.User,
            TargetEntityId = userId,
            Metadata = metadata,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        });

    /// <summary>Whether the audit receipt with this id was committed. Not cancellable: it verifies a commit.</summary>
    private Task<bool> HasReceiptAsync(Guid auditId) =>
        dbContext.AuditEvents.AnyAsync(e => e.Id == auditId, CancellationToken.None);

    /// <inheritdoc />
    /// <remarks>
    /// The caller's administrative lock and live <c>platform.users.manage</c> grant are checked before anything is
    /// read, and again inside every attempt of the account-creation transaction, after the caller's row is locked and
    /// before the commit.
    /// </remarks>
    public async Task<Result<Guid>> CreateUserAsync(Guid callerUserId, CreateUserInput input,
        CancellationToken cancellationToken = default)
    {
        // Before the email lookup, so a caller without authority learns nothing about registered addresses
        var gate = await EnforceCallerAuthorityAsync(callerUserId, AppPermissions.PlatformUsers.Manage,
            cancellationToken);
        if (gate.IsFailure)
        {
            return Result<Guid>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }

        var existingUser = await userManager.FindByEmailAsync(input.Email);
        if (existingUser is not null)
        {
            return Result<Guid>.Failure(ErrorMessages.Admin.EmailAlreadyRegistered);
        }

        var tempPassword = GenerateTemporaryPassword();

        var enrolment = new InitialWorkspaceEnrolment();
        Guid? committingUserId = null;
        Result<ApplicationUser> creation;
        try
        {
            creation = await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                dbContext.ChangeTracker.Clear();
                var token = committingUserId is null ? cancellationToken : CancellationToken.None;

                var user = new ApplicationUser
                {
                    UserName = input.Email,
                    Email = input.Email,
                    EmailConfirmed = true,
                    FirstName = input.FirstName,
                    LastName = input.LastName,
                    LockoutEnabled = true,
                    InvitedAt = timeProvider.GetUtcNow().UtcDateTime
                };

                await using var transaction = await dbContext.Database.BeginTransactionAsync(token);
                // First statement: an administrative lock or grant change of the caller commits before (and is read
                // below) or waits for this transaction. It also waits out an in-flight commit of an earlier attempt.
                await LockAccountsAsync(callerUserId, callerUserId, token);

                // A lost commit acknowledgement can trigger a retry after the account was saved.
                if (committingUserId is { } previousUserId
                    && await userManager.FindByIdAsync(previousUserId.ToString()) is { } committedUser)
                {
                    return Result<ApplicationUser>.Success(committedUser);
                }

                var authority = await EnforceCallerAuthorityAsync(callerUserId, AppPermissions.PlatformUsers.Manage,
                    token);
                if (authority.IsFailure)
                {
                    return Result<ApplicationUser>.Failure(ErrorMessages.Auth.InsufficientPermissions,
                        ErrorType.Forbidden);
                }

                // Before any Identity write, so the workspace scope precedes every savepoint of this transaction.
                var initialWorkspace = await dbContext.BindInitialWorkspaceAsync(token);

                var createResult = await userManager.CreateAsync(user, tempPassword);
                if (!createResult.Succeeded)
                {
                    logger.LogWarning("CreateAsync failed for admin-created user: {ErrorCodes}",
                        string.Join(", ", createResult.Errors.Select(e => e.Code)));
                    return Result<ApplicationUser>.Failure(ErrorMessages.Admin.CreateUserFailed);
                }

                if (initialWorkspace is { } workspaceId && !await enrolment.TryCompleteAsync(
                        dbContext, workspaceId, user.Id, timeProvider.GetUtcNow().UtcDateTime, token))
                {
                    logger.LogWarning("Administrative account creation gave up waiting for the workspace lock, rolling back");
                    return Result<ApplicationUser>.Failure(ErrorMessages.Admin.CreateUserFailed);
                }

                // The inserts can wait on other transactions (a concurrent account with the same email, the
                // workspace). Recheck while everything can still roll back.
                var recheck = await EnforceCallerAuthorityAsync(callerUserId, AppPermissions.PlatformUsers.Manage,
                    token);
                if (recheck.IsFailure)
                {
                    return Result<ApplicationUser>.Failure(ErrorMessages.Auth.InsufficientPermissions,
                        ErrorType.Forbidden);
                }

                committingUserId = user.Id;
                // Finish the commit and follow-up work even if the client disconnects.
                await transaction.CommitAsync(CancellationToken.None);

                return Result<ApplicationUser>.Success(user);
            });
        }
        catch
        {
            dbContext.ChangeTracker.Clear();
            throw;
        }

        if (creation.IsFailure)
        {
            dbContext.ChangeTracker.Clear();
            return Result<Guid>.Failure(creation.Error ?? ErrorMessages.Admin.CreateUserFailed,
                creation.ErrorType ?? ErrorType.Validation);
        }

        var createdUser = creation.Value;

        // Audit first (LogAsync never throws): the account is committed even if storing the invitation token throws
        await auditService.LogAsync(AuditActions.AdminCreateUser, userId: callerUserId,
            targetEntityType: AuditTargetTypes.User, targetEntityId: createdUser.Id, ct: CancellationToken.None);
        logger.LogInformation("User '{TargetUserId}' created via admin invitation by admin '{CallerUserId}'",
            createdUser.Id, callerUserId);

        // Send invitation email with password reset link
        var identityToken = await userManager.GeneratePasswordResetTokenAsync(createdUser);
        var opaqueToken = await emailTokenService.CreateAsync(createdUser.Id, identityToken, EmailTokenPurpose.PasswordReset, CancellationToken.None);
        var setPasswordUrl = $"{_emailOptions.FrontendBaseUrl.TrimEnd('/')}/reset-password?token={opaqueToken}&invited=1";

        var invitationModel = new InvitationModel(setPasswordUrl, _emailTokenOptions.Lifetime.ToHumanReadable());
        await templatedEmailSender.SendSafeAsync(EmailTemplateNames.Invitation, invitationModel, input.Email, CancellationToken.None);

        return Result<Guid>.Success(createdUser.Id);
    }

    /// <summary>
    /// Checks the caller's own authority where there is no target account: no administrative lock and the live
    /// <paramref name="requiredPermission"/> grant, the caller-side half of <see cref="EnforceHierarchyAsync"/>.
    /// </summary>
    private async Task<Result> EnforceCallerAuthorityAsync(Guid callerUserId, string requiredPermission,
        CancellationToken cancellationToken)
    {
        if (await dbContext.Set<AdministrativeLock>().AnyAsync(l => l.UserId == callerUserId, cancellationToken))
        {
            return Result.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }

        var callerAuthority = await roleAuthorityResolver.ResolvePlatformAsync(callerUserId, cancellationToken);
        return PermissionEvaluator.HoldsAll(callerAuthority.Permissions, [requiredPermission])
            ? Result.Success()
            : Result.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
    }

    /// <inheritdoc />
    public async Task<Result<AuditEventListOutput>> GetUserAuditTrailAsync(Guid callerUserId, Guid userId,
        int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        // Existence is always checked first, so ids of deleted users or other entities never
        // return events, not even to the caller themselves.
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result<AuditEventListOutput>.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
        }

        if (userId != callerUserId)
        {
            var hierarchyResult = await EnforceHierarchyAsync(callerUserId, user, cancellationToken);
            if (hierarchyResult.IsFailure)
            {
                // Reading is not a mutation: a caller who does not outrank the target is denied
                // access (403) rather than rejected as an invalid request.
                return Result<AuditEventListOutput>.Failure(ErrorMessages.Admin.HierarchyInsufficient,
                    ErrorType.Forbidden);
            }
        }

        var events = await auditService.GetUserAuditEventsAsync(userId, pageNumber, pageSize, cancellationToken);
        return Result<AuditEventListOutput>.Success(events);
    }

    /// <summary>
    /// Verifies that the caller has a strictly higher role rank than the target user
    /// (<see cref="UserAssignmentAuthority.EvaluateHierarchy"/>). Both authorities come from
    /// <see cref="IRoleAuthorityResolver"/> for platform roles only, so roles are matched by id
    /// and never by name. With <paramref name="requiredPermission"/>, the caller must also hold that
    /// permission now. On success the result carries the caller's authority so the rank and
    /// escalation gates at the call sites do not have to resolve it again.
    /// </summary>
    private async Task<Result<UserAuthority>> EnforceHierarchyAsync(Guid callerUserId, ApplicationUser targetUser,
        CancellationToken cancellationToken, string? requiredPermission = null)
    {
        // The caller may have been locked after session validation while waiting for the gate.
        // Keep the target's full authority for the rank check, even when the target is locked.
        if (await dbContext.Set<AdministrativeLock>().AnyAsync(l => l.UserId == callerUserId, cancellationToken))
        {
            return Result<UserAuthority>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }

        var callerAuthority = await roleAuthorityResolver.ResolvePlatformAsync(callerUserId, cancellationToken);
        var targetAuthority = await roleAuthorityResolver.ResolvePlatformAsync(targetUser.Id, cancellationToken);

        if (UserAssignmentAuthority.EvaluateHierarchy(callerAuthority, targetAuthority) is not null)
        {
            return Result<UserAuthority>.Failure(ErrorMessages.Admin.HierarchyInsufficient);
        }

        // The endpoint checked the grant when the request arrived. Check the live grant again, so a caller
        // who lost it since (a role or permission change, a demotion) cannot finish the change.
        if (requiredPermission is not null
            && !PermissionEvaluator.HoldsAll(callerAuthority.Permissions, [requiredPermission]))
        {
            return Result<UserAuthority>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }

        return Result<UserAuthority>.Success(callerAuthority);
    }

    /// <summary>
    /// Verifies that the caller holds everything the target role grants
    /// (<see cref="UserAssignmentAuthority.EvaluateEscalation"/>). A platform-operator role
    /// carries no stored permission claims, so assigning it hands out wildcard access; the
    /// caller must therefore hold the wildcard themselves. For other roles the permissions their
    /// stored claims effectively grant are required (platform-scope permissions on a tenant-scope
    /// role and unknown values grant nothing, so they are not required); roles granting nothing
    /// are allowed unconditionally.
    /// </summary>
    private async Task<Result> EnforceRolePermissionEscalationAsync(ApplicationRole targetRole, UserAuthority caller)
    {
        var requiredPermissions = await roleManager.GetEffectivePermissionsAsync(targetRole);

        return UserAssignmentAuthority.EvaluateEscalation(caller, requiredPermissions) is null
            ? Result.Success()
            : Result.Failure(ErrorMessages.Admin.RoleAssignEscalation, ErrorType.Forbidden);
    }

    /// <summary>
    /// Emails the owner that an administrator locked the account. Sign-in answers a locked account like a wrong
    /// password, so this email is the owner's only signal. Never throws, and is not cancellable: the lock is already
    /// committed, so a client abort must not suppress the notice. Skipped with a warning if the user has no email.
    /// </summary>
    /// <param name="user">The locked user.</param>
    private async Task SendAdminLockEmailAsync(ApplicationUser user)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            logger.LogWarning("Cannot send admin lock email: user '{TargetUserId}' has no email address", user.Id);
            return;
        }

        await templatedEmailSender.SendSafeAsync(EmailTemplateNames.AdminLockAccount, new AdminLockAccountModel(),
            user.Email, CancellationToken.None);
    }

    /// <summary>
    /// Reads one page of users, newest first, with accounts of unknown creation time last. PostgreSQL sorts NULL first
    /// in descending order and cannot use the index when the order moves it last, so the two groups are read
    /// separately: the first from the index on the creation time, the second only when the first does not fill the page.
    /// </summary>
    private static async Task<List<ApplicationUser>> GetNewestPageAsync(IQueryable<ApplicationUser> query,
        int pageNumber, int pageSize, CancellationToken cancellationToken)
    {
        if (PaginationExtensions.GetPageWindow(pageNumber, pageSize) is not { } window)
        {
            return [];
        }

        var (offset, size) = window;
        var known = query.Where(u => u.CreatedAt != null);
        var page = await known
            .OrderByDescending(u => u.CreatedAt)
            .ThenByDescending(u => u.Id)
            .Skip(offset)
            .Take(size)
            .ToListAsync(cancellationToken);

        if (page.Count == size)
        {
            return page;
        }

        var skipUnknown = offset > 0 && page.Count == 0 ? offset - await known.CountAsync(cancellationToken) : 0;
        page.AddRange(await query
            .Where(u => u.CreatedAt == null)
            .OrderBy(u => u.Id)
            .Skip(Math.Max(0, skipUnknown))
            .Take(size - page.Count)
            .ToListAsync(cancellationToken));

        return page;
    }

    private async Task<IReadOnlyList<AdminUserOutput>> MapUsersToOutputsAsync(
        IReadOnlyList<ApplicationUser> users, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var userIds = users.Select(u => u.Id).ToList();

        var locked = await dbContext.Set<AdministrativeLock>()
            .Where(l => userIds.Contains(l.UserId))
            .Select(l => l.UserId)
            .ToHashSetAsync(cancellationToken);
        var assignments = await dbContext.UserRoles
            .Where(ur => userIds.Contains(ur.UserId))
            .Join(dbContext.Roles.Where(r => r.Scope == RoleScope.Platform), ur => ur.RoleId, r => r.Id,
                (ur, r) => new { ur.UserId, RoleName = r.Name ?? string.Empty, r.Scope, r.GrantsAllPermissions })
            .ToListAsync(cancellationToken);
        var userRolesMap = assignments.ToLookup(x => x.UserId, x => x.RoleName);
        // Same operator test as peer recovery discovery, without its evidence checks: a locked operator whose
        // incident evidence is incomplete still must not be offered an ordinary unlock.
        var operators = assignments
            .Where(x => RoleAuthorityRules.IsPlatformOperatorRole(x.Scope, x.GrantsAllPermissions))
            .Select(x => x.UserId)
            .ToHashSet();

        return users.Select(user =>
        {
            var roles = userRolesMap[user.Id].ToList();
            var administrativelyLocked = locked.Contains(user.Id);
            var isLockedOut = administrativelyLocked || user.LockoutEnd > now;

            return new AdminUserOutput(
                Id: user.Id,
                UserName: user.UserName ?? string.Empty,
                FirstName: user.FirstName,
                LastName: user.LastName,
                PhoneNumber: user.PhoneNumber,
                Bio: user.Bio,
                HasAvatar: user.HasAvatar,
                Roles: roles,
                EmailConfirmed: user.EmailConfirmed,
                LockoutEnabled: user.LockoutEnabled,
                LockoutEnd: user.LockoutEnd,
                AccessFailedCount: user.AccessFailedCount,
                IsLockedOut: isLockedOut,
                IsTwoFactorEnabled: user.TwoFactorEnabled,
                RequiresOperatorRecovery: operators.Contains(user.Id) && NeedsIncidentReview(user, administrativelyLocked, now),
                CreatedAt: user.CreatedAt);
        }).ToList();
    }

    private async Task InvalidateUserCacheAsync(Guid userId)
    {
        await hybridCache.RemoveAsync(CacheKeys.User(userId));
    }

    /// <summary>
    /// Generates a cryptographically random temporary password that satisfies default ASP.NET Identity complexity rules.
    /// </summary>
    private static string GenerateTemporaryPassword()
    {
        const string upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        const string lower = "abcdefghijklmnopqrstuvwxyz";
        const string digits = "0123456789";
        const string special = "!@#$%^&*";
        const string all = upper + lower + digits + special;

        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);

        var password = new char[32];
        // Ensure at least one of each required category
        password[0] = upper[randomBytes[0] % upper.Length];
        password[1] = lower[randomBytes[1] % lower.Length];
        password[2] = digits[randomBytes[2] % digits.Length];
        password[3] = special[randomBytes[3] % special.Length];

        for (var i = 4; i < 32; i++)
        {
            password[i] = all[randomBytes[i] % all.Length];
        }

        // Shuffle to avoid predictable prefix
        Span<byte> shuffleBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(shuffleBytes);
        for (var i = password.Length - 1; i > 0; i--)
        {
            var j = shuffleBytes[i] % (i + 1);
            (password[i], password[j]) = (password[j], password[i]);
        }

        return new string(password);
    }
}
