using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Runs the same deletion transaction for account holders and administrators. Serializable
/// isolation protects the last operator across simultaneous deletions of different accounts.
/// Only the caller performs audit, cache, storage and cookie cleanup after a confirmed commit.
/// </summary>
internal sealed class AccountDeletion(MyProjectDbContext db, UserManager<ApplicationUser> users,
    IPlatformOperatorGuard operators, ILogger logger)
{
    /// <summary>Deletes an account and its non-owner memberships atomically.</summary>
    /// <param name="user">The target of the original request.</param>
    /// <param name="self">Selects the existing self-service or admin error contract.</param>
    /// <param name="authorize">Checks the password or hierarchy inside every attempt.</param>
    /// <param name="ct">Request cancellation prior to commit.</param>
    /// <returns>Success only after commit, or the reason the operation was refused.</returns>
    public async Task<Result> ExecuteAsync(ApplicationUser user, bool self,
        Func<ApplicationUser, Task<Result>> authorize, CancellationToken ct)
    {
        var userId = user.Id;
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
        }

        async Task<Result> DeleteOnceAsync()
        {
            if (retry)
            {
                db.ChangeTracker.Clear();
                var current = await users.FindByIdAsync(userId.ToString());
                if (current is null)
                {
                    // A retry can follow a successful commit whose acknowledgement was lost.
                    if (commitAttempted)
                    {
                        return Result.Success();
                    }

                    return self ? Result.Failure(ErrorMessages.User.NotFound)
                        : Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);
                }

                user = current;
            }

            retry = true;
            commitAttempted = false;
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
                : await db.Database.BeginTransactionAsync(ct);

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
                logger.LogWarning("DeleteAsync failed for account {TargetUserId}: {Errors}",
                    userId, string.Join(", ", deleted.Errors.Select(e => e.Code)));
                return Result.Failure(failure);
            }

            var recheck = await operators.RecheckAsync(capture.Value, ct);
            if (recheck.IsFailure)
            {
                return recheck;
            }

            commitAttempted = true;
            await transaction.CommitAsync(CancellationToken.None);
            return Result.Success();
        }
    }
}
