using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>The outcome of one platform assistant write.</summary>
internal enum PlatformAssistantOutcome
{
    /// <summary>The write committed.</summary>
    Success,

    /// <summary>No validated session, or the session is no longer current. Nothing changed.</summary>
    Unauthenticated,

    /// <summary>The account no longer holds the required platform permission. Nothing changed.</summary>
    Forbidden,

    /// <summary>The write refused the operation. Nothing changed.</summary>
    Refused,

    /// <summary>A lock wait timed out. The attempt rolled back, so the caller may repeat the request.</summary>
    Busy
}

/// <summary>
/// Runs one short platform assistant write in its own transaction and authorizes it from the database, never from the
/// permission claims of the access token. Each attempt of the retrying execution strategy begins a fresh READ COMMITTED
/// transaction, bounds every lock wait and takes, in this order: the caller's account and session, the current
/// assignments, roles and permission claims, then the
/// assistant settings row (<c>FOR SHARE</c>, which holds off switch and configuration changes until the commit).
/// <para>
/// The locks decide nothing. After the last wait, separate statements read the session and stamp, then the caller's
/// current global roles, then the settings, each from a snapshot that includes everything committed while the attempt
/// waited. No directory scope is bound, so no workspace row is visible. The write must not call a provider.
/// </para>
/// </summary>
internal sealed class PlatformAssistantAccess(
    MyProjectDbContext db, IHttpContextAccessor http, IRoleAuthorityResolver roles, TimeProvider clock)
{
    /// <summary>Authorize <paramref name="permission"/> live and commit <paramref name="write"/> under the locks.</summary>
    /// <param name="permission">The platform permission the operation requires.</param>
    /// <param name="write">
    /// Applies the change with set-based statements. Receives the account ID and the current settings row, or
    /// <c>null</c> when none exists. Returns <c>false</c> to refuse, which rolls back. Must not save tracked changes
    /// or start a transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels waits before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome of the single committed or rejected attempt.</returns>
    /// <exception cref="WorkspaceWriteOutcomeUnknownException">The commit failed and may have succeeded.</exception>
    internal async Task<PlatformAssistantOutcome> WriteAsync(string permission,
        Func<Guid, AssistantSetting?, CancellationToken, Task<bool>> write,
        CancellationToken cancellationToken)
    {
        if (AppPermissions.GetScope(permission) != RoleScope.Platform)
        {
            throw new ArgumentException("A platform assistant write requires a platform permission.", nameof(permission));
        }
        if (http.HttpContext?.Features.Get<ValidatedSession>() is not { } session
            || session.UserId == Guid.Empty || session.SessionId == Guid.Empty)
        {
            return PlatformAssistantOutcome.Unauthenticated;
        }
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("A platform assistant write needs a relational database and its own transaction.");
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            try
            {
                return await AttemptAsync(session, ct);
            }
            catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
            {
                // The attempt rolled back before any commit, so the caller may repeat the request.
                return PlatformAssistantOutcome.Busy;
            }
        }, cancellationToken);

        async Task<PlatformAssistantOutcome> AttemptAsync(ValidatedSession caller, CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = {caller.UserId} FOR SHARE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {caller.SessionId} FOR SHARE""", ct);
            // Serialize the decision with removal of a role or replacement of its claims. Re-read the
            // actual authority separately below so a wait cannot preserve a stale permission.
            await db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."UserRoles" ur JOIN auth."Roles" r ON r."Id" = ur."RoleId"
                WHERE ur."UserId" = {caller.UserId} ORDER BY r."Id" FOR SHARE OF ur, r;
                SELECT 1 FROM auth."RoleClaims" c JOIN auth."UserRoles" ur ON ur."RoleId" = c."RoleId"
                WHERE ur."UserId" = {caller.UserId} ORDER BY c."Id" FOR SHARE OF c
                """, ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "AssistantSettings" WHERE "Id" = {AssistantSetting.SingletonId} FOR SHARE""", ct);

            if (!await db.IsSessionCurrentAsync(caller, clock, ct))
            {
                return PlatformAssistantOutcome.Unauthenticated;
            }

            var authority = await roles.ResolvePlatformAsync(caller.UserId, ct);
            if (!authority.Permissions.Contains(permission))
            {
                return PlatformAssistantOutcome.Forbidden;
            }

            var setting = await db.Set<AssistantSetting>().AsNoTracking()
                .SingleOrDefaultAsync(s => s.Id == AssistantSetting.SingletonId, ct);
            if (!await write(caller.UserId, setting, ct))
            {
                return PlatformAssistantOutcome.Refused;
            }

            try
            {
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                // Not transient by type, so the execution strategy never repeats a reservation that may have committed.
                throw new WorkspaceWriteOutcomeUnknownException(exception);
            }

            return PlatformAssistantOutcome.Success;
        }
    }
}
