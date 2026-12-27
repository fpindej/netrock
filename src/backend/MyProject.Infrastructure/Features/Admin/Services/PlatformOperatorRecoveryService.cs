using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Features.Admin;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Database-backed <see cref="IPlatformOperatorRecoveryService"/>. Independent of account administration: no rank
/// check applies, and ordinary unlock keeps refusing operators.
/// <para>
/// Every attempt runs READ COMMITTED behind the platform operator gate, then locks both account rows in ID order
/// (<c>FOR NO KEY UPDATE</c>, which blocks stamp and lockout changes but not token or session inserts) and the
/// caller's session row (<c>FOR SHARE</c>, like a refresh, which blocks revocation). Only then does it read the clock
/// and decide, so every check sees the state the commit will be judged against. No cycle can form: refresh and sign-in
/// share the session lock and take only key-share locks on accounts, ungated revocation and stamp rotation run each
/// statement in its own transaction, and the only transactional revocation (administrative lock) holds the gate and
/// takes the account row before sessions, in the same order as here.
/// </para>
/// <para>
/// The release, lockout reset and audit event are saved together. A retry after an attempted commit first looks for
/// that exact audit event, so an unknown commit outcome never runs the recovery twice or reports a saved one as failed.
/// </para>
/// </summary>
internal sealed class PlatformOperatorRecoveryService(
    MyProjectDbContext dbContext,
    IPlatformOperatorGuard platformOperatorGuard,
    IHttpContextAccessor httpContextAccessor,
    HybridCache hybridCache,
    TimeProvider timeProvider,
    ILogger<PlatformOperatorRecoveryService> logger) : IPlatformOperatorRecoveryService
{
    /// <summary>How recent the caller's verified sign-in must be. The age must be strictly less.</summary>
    internal static readonly TimeSpan SignInFreshness = TimeSpan.FromMinutes(15);

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<LockedPlatformOperatorOutput>>> GetLockedOperatorsAsync(
        CancellationToken cancellationToken = default)
    {
        if (httpContextAccessor.HttpContext?.Features.Get<ValidatedSession>() is not { } caller)
        {
            return Result<IReadOnlyList<LockedPlatformOperatorOutput>>.Failure(
                ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
        }

        var account = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == caller.UserId,
            cancellationToken);
        var session = await dbContext.Set<UserSession>().AsNoTracking().SingleOrDefaultAsync(
            s => s.Id == caller.SessionId, cancellationToken);
        var authorized = await AuthorizeCallerAsync(caller, account, session, cancellationToken);
        if (authorized.IsFailure)
        {
            return Result<IReadOnlyList<LockedPlatformOperatorOutput>>.Failure(
                authorized.Error ?? ErrorMessages.OperatorRecovery.NotEligible, authorized.ErrorType ?? ErrorType.Forbidden);
        }

        var locked = await (
                from l in RecoverableLocks()
                join e in dbContext.AuditEvents on l.LockId equals e.Id
                where l.UserId != caller.UserId
                orderby e.CreatedAt, l.UserId
                select new LockedPlatformOperatorOutput(l.UserId, l.LockId, e.CreatedAt))
            .ToListAsync(cancellationToken);

        return Result<IReadOnlyList<LockedPlatformOperatorOutput>>.Success(locked);
    }

    /// <inheritdoc />
    public async Task<Result> RecoverAsync(Guid userId, Guid lockId, CancellationToken cancellationToken = default)
    {
        if (httpContextAccessor.HttpContext?.Features.Get<ValidatedSession>() is not { } caller)
        {
            return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
        }

        if (caller.UserId == userId)
        {
            return Result.Failure(ErrorMessages.OperatorRecovery.SelfAction);
        }

        var receiptId = Guid.NewGuid();
        var commitAttempted = false;
        var strategy = dbContext.Database.CreateExecutionStrategy();
        Result result;
        try
        {
            result = await strategy.ExecuteAsync(async () =>
            {
                try
                {
                    return await AttemptAsync();
                }
                catch (Exception exception) when (!commitAttempted && PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // Rolled back, so the request may be repeated. Once a commit was attempted, only the
                    // retry's receipt check may decide the outcome, so the strategy retries instead.
                    logger.LogWarning("Recovering platform operator '{TargetUserId}' timed out waiting for a lock",
                        userId);
                    return Result.Failure(ErrorMessages.Admin.AccountChangeBusy, ErrorType.Conflict);
                }
            });
        }
        catch (Exception) when (commitAttempted)
        {
            // The database may have committed even though the outcome could not be verified.
            await EvictUserCacheAsync(userId);
            throw;
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }

        if (result.IsSuccess)
        {
            logger.LogWarning("Platform operator '{TargetUserId}' was recovered by operator '{CallerUserId}'",
                userId, caller.UserId);
            await EvictUserCacheAsync(userId);
        }

        return result;

        async Task<Result> AttemptAsync()
        {
            dbContext.ChangeTracker.Clear();
            // Only commit verification outlives the request.
            var token = commitAttempted ? CancellationToken.None : cancellationToken;
            await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);

            // Wait for any lock, deletion or demotion to end; READ COMMITTED then reads its outcome.
            await platformOperatorGuard.SerializeOperatorChangesAsync(token);
            var accounts = await dbContext.Users
                .FromSql($"""
                    SELECT * FROM auth."Users" WHERE "Id" IN ({caller.UserId}, {userId}) ORDER BY "Id" FOR NO KEY UPDATE
                    """)
                .ToListAsync(token);
            var session = await dbContext.Set<UserSession>()
                .FromSql($"""SELECT * FROM auth."Sessions" WHERE "Id" = {caller.SessionId} FOR SHARE""")
                .AsNoTracking()
                .SingleOrDefaultAsync(token);

            if (commitAttempted && await dbContext.AuditEvents.AnyAsync(e => e.Id == receiptId
                    && e.Action == AuditActions.AdminRecoverPlatformOperator && e.UserId == caller.UserId
                    && e.TargetEntityType == AuditTargetTypes.User && e.TargetEntityId == userId
                    && e.Metadata == RecoveryMetadata(lockId), token))
            {
                return Result.Success();
            }

            var authorized = await AuthorizeCallerAsync(caller, accounts.SingleOrDefault(u => u.Id == caller.UserId),
                session, token);
            if (authorized.IsFailure)
            {
                return authorized;
            }

            var target = accounts.SingleOrDefault(u => u.Id == userId);
            var incident = target is null
                ? null
                : await RecoverableLocks().SingleOrDefaultAsync(l => l.UserId == userId && l.LockId == lockId, token);
            if (target is null || incident is null)
            {
                // Unknown, unlocked, relocked or no longer an operator: never an ordinary unlock.
                return Result.Failure(ErrorMessages.OperatorRecovery.LockNotFound, ErrorType.NotFound);
            }

            dbContext.Remove(incident);
            target.LockoutEnd = null;
            target.AccessFailedCount = 0;
            target.ConcurrencyStamp = Guid.NewGuid().ToString();
            dbContext.AuditEvents.Add(new AuditEvent
            {
                Id = receiptId,
                Action = AuditActions.AdminRecoverPlatformOperator,
                UserId = caller.UserId,
                TargetEntityType = AuditTargetTypes.User,
                TargetEntityId = userId,
                Metadata = RecoveryMetadata(lockId),
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            });
            await dbContext.SaveChangesAsync(token);

            commitAttempted = true;
            await transaction.CommitAsync(CancellationToken.None);
            return Result.Success();
        }
    }

    // A missing or mismatched ownership revocation could silently restore compromised ownership on unlock.
    // Require the same incident evidence for discovery and release, even for an account with no memberships.
    private IQueryable<AdministrativeLock> RecoverableLocks() =>
        dbContext.Set<AdministrativeLock>()
            .Where(l => dbContext.Set<OwnershipRevocation>().Any(r => r.UserId == l.UserId && r.LockId == l.LockId))
            .Where(l => dbContext.AuditEvents.Any(e => e.Id == l.LockId && e.Action == AuditActions.AdminLockUser
                && e.TargetEntityType == AuditTargetTypes.User && e.TargetEntityId == l.UserId))
            .Where(l => dbContext.Users.Any(u => u.Id == l.UserId && u.EmailConfirmed && u.InvitedAt == null))
            .Where(l => dbContext.UserRoles.Any(ur => ur.UserId == l.UserId && dbContext.Roles
                .Where(RoleAuthorityRules.IsPlatformOperatorRoleExpression).Any(r => r.Id == ur.RoleId)));

    /// <summary>
    /// Decides whether the caller may recover operators, from <paramref name="account"/> and <paramref name="session"/>
    /// as just read. The clock is read here, after every wait of the caller.
    /// </summary>
    private async Task<Result> AuthorizeCallerAsync(ValidatedSession caller, ApplicationUser? account,
        UserSession? session, CancellationToken cancellationToken)
    {
        if (account is null)
        {
            return Result.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }

        var utcNow = timeProvider.GetUtcNow();
        if (session is null || session.UserId != caller.UserId || session.RevokedAt is not null
            || session.ExpiresAt <= utcNow.UtcDateTime || string.IsNullOrEmpty(account.SecurityStamp)
            || !string.Equals(caller.SecurityStampHash, HashHelper.Sha256(account.SecurityStamp), StringComparison.Ordinal))
        {
            return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
        }

        // Sign-in throttling does not count: an outsider could trigger it to block recovery.
        if (!await platformOperatorGuard.IsEligibleOperatorAsync(caller.UserId, cancellationToken))
        {
            return Result.Failure(ErrorMessages.OperatorRecovery.NotEligible, ErrorType.Forbidden);
        }

        // Refresh never moves the proof, and external sign-ins have none.
        var age = utcNow.UtcDateTime - session.VerifiedSignInAt;
        return age is { } verifiedAge && verifiedAge >= TimeSpan.Zero && verifiedAge < SignInFreshness
            ? Result.Success()
            : Result.Failure(ErrorMessages.OperatorRecovery.ReauthenticationRequired, ErrorType.Forbidden);
    }

    private static string RecoveryMetadata(Guid lockId) =>
        JsonSerializer.Serialize(new { lockId, authorityScope = AuditAuthorityScopes.Platform });

    private async Task EvictUserCacheAsync(Guid userId)
    {
        try
        {
            await hybridCache.RemoveAsync(CacheKeys.User(userId), CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Cache eviction failed after recovering platform operator '{TargetUserId}'",
                userId);
        }
    }
}
