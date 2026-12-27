using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Audit;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Runs the same deletion transaction for account holders and administrators. The operator gate and
/// serializable isolation protect the last operator across simultaneous deletions, operator demotions
/// and administrative locks of different accounts. A lock wait that runs out fails with a conflict.
/// The audit row commits with the deletion. Callers handle cache, storage and cookies afterwards.
/// </summary>
internal sealed class AccountDeletion(MyProjectDbContext db, UserManager<ApplicationUser> users,
    IPlatformOperatorGuard operators, TimeProvider timeProvider, ILogger logger)
{
    /// <summary>Deletes an account and its non-owner memberships atomically.</summary>
    /// <param name="user">The target of the original request.</param>
    /// <param name="actorId">Account requesting the deletion.</param>
    /// <param name="authorize">Checks the password or hierarchy inside every attempt.</param>
    /// <param name="ct">Request cancellation prior to commit.</param>
    /// <returns>Success only after commit, or the reason the operation was refused.</returns>
    public async Task<Result> ExecuteAsync(ApplicationUser user, Guid actorId,
        Func<ApplicationUser, Task<Result>> authorize, CancellationToken ct)
    {
        var userId = user.Id;
        var self = userId == actorId;
        var auditId = Guid.NewGuid();
        var failure = self ? ErrorMessages.User.DeleteFailed : ErrorMessages.Admin.DeleteFailed;
        var retry = false;
        var commitAttempted = false;
        var strategy = db.Database.CreateExecutionStrategy();

        // An insert already holding a key-share lock can commit after the serializable snapshot.
        // PostgreSQL reports a RESTRICT violation in this case. Retry only that specific FK.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await strategy.ExecuteAsync(DeleteOnceAsync);
            }
            catch (DbUpdateException exception) when (AccountMembershipGuard.IsMembershipAddedConcurrently(exception))
            {
                if (attempt >= AccountMembershipGuard.MaxDeletionAttempts)
                {
                    db.ChangeTracker.Clear();
                    logger.LogWarning("Memberships kept changing during deletion of account {TargetUserId}", userId);
                    return Result.Failure(failure);
                }
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }

        async Task<Result> DeleteOnceAsync()
        {
            try
            {
                return await AttemptDeletionAsync();
            }
            catch (Exception exception) when (!commitAttempted && PlatformOperatorGuard.IsLockTimeout(exception))
            {
                // Rolled back, so the request may be repeated. Once a commit was attempted, only the
                // retry's receipt check may decide the outcome, so the strategy retries instead.
                db.ChangeTracker.Clear();
                logger.LogWarning("Deletion of account {TargetUserId} timed out waiting for a lock", userId);
                return Result.Failure(self ? ErrorMessages.User.DeleteBusy : ErrorMessages.Admin.AccountChangeBusy,
                    ErrorType.Conflict);
            }
        }

        async Task<Result> AttemptDeletionAsync()
        {
            // Keep the receipt and account reads in one snapshot. An earlier commit
            // can still be in flight, so retain its ID across every subsequent retry.
            var beginToken = commitAttempted ? CancellationToken.None : ct;
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, beginToken)
                : await db.Database.BeginTransactionAsync(beginToken);

            // First statement: wait for any other deletion, operator demotion or administrative lock to end
            await operators.SerializeOperatorChangesAsync(beginToken);

            if (retry)
            {
                db.ChangeTracker.Clear();
                // A missing user alone could mean another administrator deleted it after
                // our rollback. Only this request's audit row proves an unacknowledged commit.
                if (commitAttempted && await db.AuditEvents.AnyAsync(e => e.Id == auditId, CancellationToken.None))
                {
                    return Result.Success();
                }

                var current = await users.FindByIdAsync(userId.ToString());
                if (current is null)
                {
                    return self ? Result.Failure(ErrorMessages.User.NotFound)
                        : Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
                }

                user = current;
            }

            retry = true;
            if (self && await db.Set<AdministrativeLock>().AnyAsync(l => l.UserId == actorId, ct))
            {
                return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
            }

            var authorization = await authorize(user);
            if (authorization.IsFailure)
            {
                return authorization;
            }

            var capture = await operators.CaptureForUserDeletionAsync(userId,
                self ? ErrorMessages.User.LastPlatformOperatorCannotDelete : ErrorMessages.Admin.LastPlatformOperatorCannotDelete, ct);
            if (capture.IsFailure)
            {
                return capture;
            }

            var memberships = await new AccountMembershipGuard(db).RemoveForAccountDeletionAsync(userId,
                self ? ErrorMessages.User.WorkspaceOwnerCannotDelete : ErrorMessages.Admin.WorkspaceOwnerCannotDelete, ct);
            if (memberships.IsFailure)
            {
                return memberships;
            }

            var deleted = await users.DeleteAsync(user);
            if (!deleted.Succeeded)
            {
                // Identity can leave the account marked Deleted on a concurrency failure.
                db.ChangeTracker.Clear();
                logger.LogWarning("DeleteAsync failed for account {TargetUserId}: {Errors}",
                    userId, string.Join(", ", deleted.Errors.Select(e => e.Code)));
                return Result.Failure(failure);
            }

            var recheck = await operators.RecheckAsync(capture.Value, ct);
            if (recheck.IsFailure)
            {
                return recheck;
            }

            db.AuditEvents.Add(new AuditEvent
            {
                Id = auditId,
                UserId = actorId,
                Action = self ? AuditActions.AccountDeletion : AuditActions.AdminDeleteUser,
                TargetEntityType = self ? null : AuditTargetTypes.User,
                TargetEntityId = self ? null : userId,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            });
            await db.SaveChangesAsync(ct);

            commitAttempted = true;
            await transaction.CommitAsync(CancellationToken.None);
            return Result.Success();
        }
    }
}
