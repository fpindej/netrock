using System.Data;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// The commit of a workspace write failed with an unknown outcome. It may have committed, so the write is never
/// repeated: the caller must report a server error and let the person check the result.
/// </summary>
internal sealed class WorkspaceWriteOutcomeUnknownException(Exception innerException)
    : Exception("The workspace write may or may not have committed.", innerException);

/// <summary>
/// Runs one member write in its own workspace-scoped transaction. Each attempt of the retrying execution strategy
/// begins a fresh READ COMMITTED transaction, binds the workspace, bounds every lock wait and takes, in this order:
/// the actor's account (<c>FOR KEY SHARE</c>, which conflicts only with the <c>FOR UPDATE</c> of an administrative
/// lock or deletion), the actor's session (<c>FOR SHARE</c>, which holds off revocation), the workspace
/// (shared for member data, exclusive for governance changes) and the admitted membership
/// (<c>FOR SHARE</c>, which holds off demotion, suspension and removal). There is no global gate.
/// <para>
/// The lock statements decide nothing. After the last wait, separate statements read the session and stamp
/// and then the workspace authority, each from a snapshot that includes everything committed while the attempt waited.
/// A stamp change or email change on the account is a non-key update that the key-share lock does not block,
/// so such a change committed after that re-read and before the commit is ordered after this write.
/// </para>
/// <para>
/// Only private member data and quota reservations may share the workspace lock. They still conflict with
/// suspension, deletion and governance changes. Never upgrade the shared lock to modify the directory.
/// </para>
/// </summary>
internal static class WorkspaceWriteTransaction
{
    /// <summary>How long any single lock wait of an attempt may last before it fails as <see cref="WorkspaceWriteOutcome.Busy"/>.</summary>
    internal const int LockTimeoutMilliseconds = 5000;

    /// <summary>Bounds every lock wait of the current transaction to <see cref="LockTimeoutMilliseconds"/>.</summary>
    internal static readonly string LockTimeoutSql = "SET LOCAL lock_timeout = " + LockTimeoutMilliseconds;

    /// <param name="db">A unit of work without an open transaction.</param>
    extension(MyProjectDbContext db)
    {
        /// <summary>Check the original proof of the locked, revalidated session after all waits.</summary>
        internal async Task<bool> HasRecentSignInAsync(ValidatedSession session, TimeProvider timeProvider, CancellationToken ct)
        {
            var verifiedAt = await db.Set<UserSession>()
                .Where(s => s.Id == session.SessionId && s.UserId == session.UserId)
                .Select(s => s.VerifiedSignInAt).SingleOrDefaultAsync(ct);
            return UserSession.IsRecentProof(verifiedAt, timeProvider.GetUtcNow());
        }

        /// <summary>
        /// Locks, revalidates the session and authority, applies <paramref name="write"/> and commits, on every attempt.
        /// </summary>
        /// <param name="tenantId">The routed workspace, never a value from a request body.</param>
        /// <param name="membershipId">The membership admitted for this request. A rejoined membership never matches.</param>
        /// <param name="session">The current request's validated session.</param>
        /// <param name="timeProvider">Clock for session expiry, read after every wait.</param>
        /// <param name="isAllowed">The operation's rule, applied to the current authority of the exact membership.</param>
        /// <param name="write">
        /// Applies the change with set-based statements that the attempt's transaction covers. Returns <c>false</c> when
        /// the target no longer exists. Must not call <c>SaveChanges</c> or start a transaction.
        /// </param>
        /// <param name="cancellationToken">Cancels waits before the commit. The commit itself is not cancellable.</param>
        /// <returns>The outcome of the single committed or rejected attempt.</returns>
        /// <exception cref="WorkspaceWriteOutcomeUnknownException">The commit failed and may have succeeded.</exception>
        public Task<WorkspaceWriteOutcome> ExecuteWorkspaceWriteAsync(Guid tenantId, Guid membershipId,
            ValidatedSession session, TimeProvider timeProvider, Func<WorkspaceAuthority, bool> isAllowed,
            Func<CancellationToken, Task<bool>> write, CancellationToken cancellationToken) =>
            db.ExecuteWorkspaceWriteAsync(tenantId, membershipId, session, timeProvider, isAllowed,
                null, (_, ct) => write(ct), cancellationToken);

        /// <summary>
        /// Lock referenced accounts in ID order with the actor before acquiring the session or workspace.
        /// Resolve candidates on every attempt. The caller must recheck their eligibility under the locks.
        /// </summary>
        internal Task<WorkspaceWriteOutcome> ExecuteWorkspaceWriteAsync(Guid tenantId, Guid membershipId,
            ValidatedSession session, TimeProvider timeProvider, Func<WorkspaceAuthority, bool> isAllowed,
            Func<CancellationToken, Task<List<Guid>>>? referencedAccounts,
            Func<IReadOnlySet<Guid>, CancellationToken, Task<bool>> write, CancellationToken cancellationToken) =>
            db.ExecuteLockedAsync(tenantId, membershipId, session, timeProvider, isAllowed, referencedAccounts,
                (_, accounts, ct) => write(accounts, ct), shared: false, cancellationToken);

        /// <summary>Run a governance change with the authority reloaded under the exclusive workspace lock.</summary>
        internal Task<WorkspaceWriteOutcome> ExecuteGovernanceWriteAsync(Guid tenantId, Guid membershipId,
            ValidatedSession session, TimeProvider timeProvider, Func<WorkspaceAuthority, bool> isAllowed,
            Func<WorkspaceAuthority, CancellationToken, Task<bool>> write, CancellationToken cancellationToken) =>
            db.ExecuteLockedAsync(tenantId, membershipId, session, timeProvider, isAllowed, null,
                (authority, _, ct) => write(authority, ct), shared: false, cancellationToken);

        /// <summary>
        /// Serialize a private write with governance changes without serializing unrelated members.
        /// The callback receives fresh grants on each attempt and may only change private data or usage counters.
        /// </summary>
        internal Task<WorkspaceWriteOutcome> ExecuteMemberDataWriteAsync(Guid tenantId, Guid membershipId,
            ValidatedSession session, TimeProvider timeProvider, Func<WorkspaceAuthority, bool> isAllowed,
            Func<WorkspaceAuthority, CancellationToken, Task<bool>> write, CancellationToken cancellationToken) =>
            db.ExecuteLockedAsync(tenantId, membershipId, session, timeProvider, isAllowed, null,
                (authority, _, ct) => write(authority, ct), shared: true, cancellationToken);

        private async Task<WorkspaceWriteOutcome> ExecuteLockedAsync(Guid tenantId, Guid membershipId,
            ValidatedSession session, TimeProvider timeProvider, Func<WorkspaceAuthority, bool> isAllowed,
            Func<CancellationToken, Task<List<Guid>>>? referencedAccounts,
            Func<WorkspaceAuthority, IReadOnlySet<Guid>, CancellationToken, Task<bool>> write,
            bool shared, CancellationToken cancellationToken)
        {
            if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
            {
                throw new InvalidOperationException("A workspace write needs a relational database and its own transaction.");
            }

            if (tenantId == Guid.Empty || membershipId == Guid.Empty || session.UserId == Guid.Empty
                || session.SessionId == Guid.Empty)
            {
                return WorkspaceWriteOutcome.Missing;
            }

            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                try
                {
                    return await AttemptAsync(ct);
                }
                catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // The attempt rolled back before any commit, so the caller may repeat the request.
                    return WorkspaceWriteOutcome.Busy;
                }
            }, cancellationToken);

            async Task<WorkspaceWriteOutcome> AttemptAsync(CancellationToken ct)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, ct);
                await db.Database.ExecuteSqlRawAsync(LockTimeoutSql, ct);

                var accounts = new HashSet<Guid> { session.UserId };
                if (referencedAccounts is not null)
                {
                    accounts.UnionWith(await referencedAccounts(ct));
                }
                var ids = accounts.ToArray();
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR KEY SHARE""", ct);
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {session.SessionId} FOR SHARE""", ct);
                if (shared)
                {
                    await db.Database.ExecuteSqlAsync(
                        $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR SHARE""", ct);
                }
                else
                {
                    await db.Database.ExecuteSqlAsync(
                        $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
                }
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = {tenantId} AND "Id" = {membershipId}
                    FOR SHARE
                    """, ct);

                if (!await db.IsSessionCurrentAsync(session, timeProvider, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var authority = await db.ReadBoundWorkspaceAuthorityAsync(session.UserId, tenantId, ct);
                if (authority is null || authority.TenantId != tenantId || authority.UserId != session.UserId)
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                if (authority.MembershipId != membershipId || !isAllowed(authority))
                {
                    return WorkspaceWriteOutcome.Forbidden;
                }

                if (!await write(authority, accounts, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                try
                {
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    // Not transient by type, so the execution strategy never repeats a write that may have committed.
                    throw new WorkspaceWriteOutcomeUnknownException(exception);
                }

                return WorkspaceWriteOutcome.Success;
            }
        }

        /// <summary>
        /// Mirrors request session validation inside a write attempt, after its locks: the session is the account's,
        /// unrevoked and unexpired, the account is not administratively locked and its stamp still matches the token.
        /// Reads projected scalars, so nothing tracked can mask a committed revocation.
        /// </summary>
        /// <param name="session">The current request's validated session.</param>
        /// <param name="timeProvider">Clock for session expiry, read after every wait.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>Whether the session is still current.</returns>
        internal async Task<bool> IsSessionCurrentAsync(ValidatedSession session, TimeProvider timeProvider,
            CancellationToken cancellationToken)
        {
            var binding = await (
                from s in db.Set<UserSession>()
                join u in db.Users on s.UserId equals u.Id
                where s.Id == session.SessionId && s.UserId == session.UserId && s.RevokedAt == null
                    && !db.Set<AdministrativeLock>().Any(l => l.UserId == u.Id)
                select new { s.ExpiresAt, u.SecurityStamp })
                .SingleOrDefaultAsync(cancellationToken);

            return binding is { SecurityStamp.Length: > 0 }
                && binding.ExpiresAt > timeProvider.GetUtcNow().UtcDateTime
                && string.Equals(session.SecurityStampHash, HashHelper.Sha256(binding.SecurityStamp),
                    StringComparison.Ordinal);
        }
    }
}
