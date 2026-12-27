using System.Collections.Frozen;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The first workspace write, run by the restricted runtime login against the forced row security artifact. Every
/// attempt locks the account, session, workspace and membership, then decides from state read after the last wait,
/// so a revocation, lock, demotion or suspension committed while it waited rejects it, also on a retry.
/// </summary>
public sealed class WorkspaceRenamePostgresTests
{
    private const string Stamp = "member-stamp";
    private const string NewName = "Renamed";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _coOwner = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Guid _membershipId = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    public enum Change
    {
        None,
        Demotion,
        MembershipSuspension,
        Rejoin,
        WorkspaceSuspension,
        SessionRevocation,
        StampRotation,
        AdministrativeLock,
        RevokedOwnership
    }

    [PostgresFact]
    public async Task PrivateWrites_ShareTheWorkspaceLock_ButExcludeGovernance()
    {
        await using var database = await SeedAsync();
        await using var first = Runtime(database);
        await using var second = Runtime(database);
        await using var owner = Runtime(database);
        var session = new ValidatedSession(_member, _sessionId, HashHelper.Sha256(Stamp));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = first.ExecuteMemberDataWriteAsync(_a, _membershipId, session, _clock,
            _ => true, async (member, ct) =>
            {
                Assert.Equal(_membershipId, member.MembershipId);
                entered.SetResult();
                await release.Task.WaitAsync(Timeout, ct);
                return true;
            }, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            Assert.Equal(WorkspaceWriteOutcome.Success, await second.ExecuteMemberDataWriteAsync(_a,
                _membershipId, session, _clock, _ => true, (_, _) => Task.FromResult(true), CancellationToken.None));
            var rename = RenameAsync(owner);
            var waiting = await WaitUntilRuntimeBlocksAsync(database);
            Assert.Contains("FOR NO KEY UPDATE", waiting, StringComparison.Ordinal);
            release.SetResult();
            Assert.Equal(WorkspaceWriteOutcome.Success, await rename.WaitAsync(Timeout));
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal(WorkspaceWriteOutcome.Success, await pending.WaitAsync(Timeout));
        }
    }

    [PostgresFact]
    public async Task Rename_LiveOwner_RenamesOnlyTheRoutedWorkspaceAndClearsScope()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);

        Assert.Equal(WorkspaceWriteOutcome.Success, await RenameAsync(db));

        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(new[] { (_a, NewName), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task Rename_AuditRejected_RollsBackTheNameAndReleasesScope()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync(
            """ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> 'workspace.renamed')""");
        await using var db = Runtime(database, reuseScope: true);

        var error = await Assert.ThrowsAsync<PostgresException>(() => RenameAsync(db));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.False(await db.Set<Workspace>().AnyAsync());
        Assert.False(await admin.Set<WorkspaceAuditEvent>().AnyAsync());
        Assert.Equal(new[] { (_a, "A"), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresTheory]
    [InlineData(Change.Demotion, nameof(WorkspaceWriteOutcome.Forbidden))]
    [InlineData(Change.MembershipSuspension, nameof(WorkspaceWriteOutcome.Missing))]
    [InlineData(Change.Rejoin, nameof(WorkspaceWriteOutcome.Forbidden))]
    [InlineData(Change.WorkspaceSuspension, nameof(WorkspaceWriteOutcome.Missing))]
    [InlineData(Change.SessionRevocation, nameof(WorkspaceWriteOutcome.Missing))]
    [InlineData(Change.StampRotation, nameof(WorkspaceWriteOutcome.Missing))]
    [InlineData(Change.AdministrativeLock, nameof(WorkspaceWriteOutcome.Missing))]
    [InlineData(Change.RevokedOwnership, nameof(WorkspaceWriteOutcome.Missing))]
    public async Task Rename_ChangedBeforeRequest_IsRejectedWithoutWriting(Change change, string expected)
    {
        await using var database = await SeedAsync();
        await using (var blocker = await Blocker.BeginAsync(database))
        {
            await ApplyAsync(blocker, change);
            await blocker.CommitAsync();
        }

        await using var db = Runtime(database);
        Assert.Equal(Enum.Parse<WorkspaceWriteOutcome>(expected), await RenameAsync(db));
        Assert.Equal(new[] { (_a, "A"), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task Rename_ExpiredSessionOrForeignTenant_IsMissing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(WorkspaceWriteOutcome.Missing, await RenameAsync(db, tenantId: _b));
        _clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(WorkspaceWriteOutcome.Missing, await RenameAsync(db));
        Assert.Equal(new[] { (_a, "A"), (_b, "B") }.Order(), await NamesAsync(database));
    }

    /// <summary>
    /// Each change holds, through its own statements only, a row lock that one of the rename's locks conflicts with, so the rename is observed waiting before the change commits
    /// and must decide from the committed result.
    /// </summary>
    [PostgresTheory]
    [InlineData(Change.None, nameof(WorkspaceWriteOutcome.Success), "auth.\"WorkspaceMemberships\"", "FOR SHARE")]
    [InlineData(Change.Demotion, nameof(WorkspaceWriteOutcome.Forbidden), "auth.\"WorkspaceMemberships\"", "FOR SHARE")]
    [InlineData(Change.MembershipSuspension, nameof(WorkspaceWriteOutcome.Missing), "auth.\"WorkspaceMemberships\"", "FOR SHARE")]
    [InlineData(Change.Rejoin, nameof(WorkspaceWriteOutcome.Forbidden), "auth.\"WorkspaceMemberships\"", "FOR SHARE")]
    [InlineData(Change.WorkspaceSuspension, nameof(WorkspaceWriteOutcome.Missing), "auth.\"Workspaces\"", "FOR NO KEY UPDATE")]
    [InlineData(Change.SessionRevocation, nameof(WorkspaceWriteOutcome.Missing), "auth.\"Sessions\"", "FOR SHARE")]
    [InlineData(Change.AdministrativeLock, nameof(WorkspaceWriteOutcome.Missing), "auth.\"Users\"", "FOR KEY SHARE")]
    public async Task Rename_ChangeCommittedWhileWaiting_DecidesFromCommittedState(Change change,
        string expected, string lockedTable, string lockMode)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var blocker = await Blocker.BeginAsync(database);
        await ApplyAsync(blocker, change);

        var rename = RenameAsync(db);
        var waiting = await WaitUntilRuntimeBlocksAsync(database);
        Assert.False(rename.IsCompleted);
        Assert.Contains(lockedTable, waiting, StringComparison.Ordinal);
        Assert.EndsWith(lockMode, waiting.TrimEnd(), StringComparison.Ordinal);
        await blocker.CommitAsync();

        var outcome = Enum.Parse<WorkspaceWriteOutcome>(expected);
        Assert.Equal(outcome, await rename.WaitAsync(Timeout));
        await using var verify = Admin(database);
        Assert.Equal(outcome == WorkspaceWriteOutcome.Success ? 1 : 0, await verify.Set<WorkspaceAuditEvent>().CountAsync());
        var name = outcome == WorkspaceWriteOutcome.Success ? NewName : "A";
        Assert.Equal(new[] { (_a, name), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task Rename_UnrelatedWorkspaceLocked_DoesNotWait()
    {
        await using var database = await SeedAsync();
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_b}' FOR UPDATE;
            SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = '{_b}' FOR UPDATE
            """);

        await using var db = Runtime(database);
        Assert.Equal(WorkspaceWriteOutcome.Success, await RenameAsync(db).WaitAsync(Timeout));
        await blocker.CommitAsync();
        Assert.Equal(new[] { (_a, NewName), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task Rename_WorkspaceHeldPastTimeout_IsBusyAndRollsBack()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, reuseScope: true);
        await using var blocker = await Blocker.BeginAsync(database);
        await blocker.ExecuteAsync($"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = '{_a}' FOR UPDATE""");

        var watch = Stopwatch.StartNew();
        Assert.Equal(WorkspaceWriteOutcome.Busy, await RenameAsync(db).WaitAsync(Timeout));
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds - 100),
            TimeSpan.FromMilliseconds(WorkspaceWriteTransaction.LockTimeoutMilliseconds * 2 - 500));

        // The account and session locks taken before the wait were released by the rollback.
        await blocker.ExecuteAsync($"""
            SELECT 1 FROM auth."Users" WHERE "Id" = '{_member}' FOR UPDATE NOWAIT;
            SELECT 1 FROM auth."Sessions" WHERE "Id" = '{_sessionId}' FOR UPDATE NOWAIT
            """);
        await blocker.CommitAsync();
        Assert.Equal(0, await db.Set<Workspace>().CountAsync());
        Assert.Equal(new[] { (_a, "A"), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task Rename_TransientFailureThenDemotion_RetryRevalidatesAndRejects()
    {
        await using var database = await SeedAsync();
        var interceptor = new FailFirstRenameThenDemote(async () =>
        {
            await using var blocker = await Blocker.BeginAsync(database);
            await ApplyAsync(blocker, Change.Demotion);
            await blocker.CommitAsync();
        });
        await using var db = Runtime(database, interceptor: interceptor);

        Assert.Equal(WorkspaceWriteOutcome.Forbidden, await RenameAsync(db).WaitAsync(Timeout));
        Assert.Equal(1, interceptor.Renames);
        Assert.Equal(new[] { (_a, "A"), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task Rename_CommitFails_IsNeverRepeated()
    {
        await using var database = await SeedAsync();
        var commit = new FailCommit();
        var renames = new FailFirstRenameThenDemote(failFirst: false);
        await using var db = Runtime(database, interceptor: renames, commit: commit);

        var error = await Assert.ThrowsAsync<WorkspaceWriteOutcomeUnknownException>(() => RenameAsync(db));

        Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(1, commit.Commits);
        Assert.Equal(1, renames.Renames);
        Assert.Equal(new[] { (_a, "A"), (_b, "B") }.Order(), await NamesAsync(database));
    }

    [PostgresFact]
    public async Task ReadBoundAuthority_UnboundOrOtherWorkspace_IsNull()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, retry: false);
        Assert.Null(await db.ReadBoundWorkspaceAuthorityAsync(_member, _a, CancellationToken.None));

        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.Null(await db.ReadBoundWorkspaceAuthorityAsync(_member, _a, CancellationToken.None));
        await DirectoryTransaction.BindWorkspaceAsync(db, _b, CancellationToken.None);
        Assert.Null(await db.ReadBoundWorkspaceAuthorityAsync(_member, _a, CancellationToken.None));
        Assert.Null(await db.ReadBoundWorkspaceAuthorityAsync(_coOwner, _a, CancellationToken.None));
        Assert.Equal(_b, (await db.ReadBoundWorkspaceAuthorityAsync(_coOwner, _b, CancellationToken.None))?.TenantId);
    }

    private Task<WorkspaceWriteOutcome> RenameAsync(MyProjectDbContext db, Guid? tenantId = null)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(_member, _sessionId, HashHelper.Sha256(Stamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(tenantId ?? _a, "A", _member, _membershipId, true,
            0, FrozenSet<Guid>.Empty, FrozenSet<string>.Empty));
        var service = new WorkspaceRenameService(db, _clock, admission, new HttpContextAccessor { HttpContext = http });
        return service.RenameAsync(tenantId ?? _a, _membershipId, NewName);
    }

    private async Task ApplyAsync(Blocker blocker, Change change)
    {
        var at = _clock.GetUtcNow().UtcDateTime.ToString("O");
        var lockId = Guid.NewGuid();
        var receipt = $"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "UserId", "TargetEntityType", "TargetEntityId", "CreatedAt")
            VALUES ('{lockId}', 'AdminLockUser', '{_coOwner}', 'User', '{_member}', '{at}');
            INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId") VALUES ('{_member}', '{lockId}');
            """;
        var membership = $"""WHERE "TenantId" = '{_a}' AND "Id" = '{_membershipId}'""";
        await blocker.ExecuteAsync(change switch
        {
            // Holds the rename back without changing anything it checks.
            Change.None => $"""SELECT 1 FROM auth."WorkspaceMemberships" {membership} FOR UPDATE""",
            Change.Demotion => $"""UPDATE auth."WorkspaceMemberships" SET "Owner" = false {membership}""",
            Change.MembershipSuspension => $"""UPDATE auth."WorkspaceMemberships" SET "Suspended" = true {membership}""",
            Change.Rejoin => $"""
                DELETE FROM auth."WorkspaceMemberships" {membership};
                INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended")
                VALUES ('{_a}', '{Guid.NewGuid()}', '{_member}', true, false)
                """,
            Change.WorkspaceSuspension => $"""UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_a}'""",
            Change.SessionRevocation => $"""UPDATE auth."Sessions" SET "RevokedAt" = '{at}' WHERE "Id" = '{_sessionId}'""",
            Change.StampRotation => $"""UPDATE auth."Users" SET "SecurityStamp" = 'rotated' WHERE "Id" = '{_member}'""",
            // An administrative lock takes the account row first, as account administration does.
            Change.AdministrativeLock => $"""
                SELECT 1 FROM auth."Users" WHERE "Id" = '{_member}' FOR UPDATE;
                {receipt}
                INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId") VALUES ('{_member}', '{lockId}');
                """,
            // Unlocked again, but ownership stays revoked until a new approval.
            Change.RevokedOwnership => receipt,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });
    }

    /// <summary>
    /// A: the member owns it through <see cref="_membershipId"/>, next to a co-owner, so a demotion leaves the
    /// workspace open. B: owned by the co-owner only.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                new ApplicationUser { Id = _member, UserName = "member", EmailConfirmed = true, SecurityStamp = Stamp },
                new ApplicationUser { Id = _coOwner, UserName = "owner", EmailConfirmed = true, SecurityStamp = "owner" },
                new UserSession
                {
                    Id = _sessionId,
                    UserId = _member,
                    CreatedAt = _clock.GetUtcNow().UtcDateTime,
                    ExpiresAt = _clock.GetUtcNow().UtcDateTime.AddDays(7),
                    IsPersistent = false
                },
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _membershipId, UserId = _member, IsOwner = true },
                new WorkspaceMembership { TenantId = _a, Id = Guid.NewGuid(), UserId = _coOwner, IsOwner = true },
                new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _coOwner, IsOwner = true });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // Retrying like production unless a test opens its own transaction, on one pooled runtime connection.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool reuseScope = false,
        IInterceptor? interceptor = null, IInterceptor? commit = null, bool retry = true)
    {
        var runtime = database.CreateRuntimeDataSource(o => o.NoResetOnClose = reuseScope);
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql =>
            {
                if (retry)
                {
                    npgsql.EnableRetryOnFailure();
                }
            });
        foreach (var added in new[] { interceptor, commit }.OfType<IInterceptor>())
        {
            options.AddInterceptors(added);
        }
        return new MyProjectDbContext(options.Options);
    }

    private static async Task<(Guid, string)[]> NamesAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var names = await db.Set<Workspace>().Select(w => new { w.Id, w.Name }).ToListAsync();
        return names.Select(w => (w.Id, w.Name)).Order().ToArray();
    }

    /// <summary>Waits until the runtime login waits on a lock and returns the waiting statement.</summary>
    private static async Task<string> WaitUntilRuntimeBlocksAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var probe = new NpgsqlConnection(database.AdminConnectionString);
        await probe.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT query FROM pg_stat_activity
            WHERE datname = current_database() AND usename = @runtime AND wait_event_type = 'Lock'
            """, probe);
        command.Parameters.AddWithValue("runtime", database.RuntimeRole);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (await command.ExecuteScalarAsync() is string query)
            {
                return query;
            }

            await Task.Delay(25);
        }

        Assert.Fail("The rename never waited for the held lock.");
        return "";
    }

    /// <summary>One superuser transaction outside EF, held open until it commits or is disposed.</summary>
    private sealed class Blocker : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private Blocker(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<Blocker> BeginAsync(PostgresRestrictedRoleDatabase database)
        {
            var connection = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Pooling = false }.ConnectionString);
            try
            {
                await connection.OpenAsync();
                return new Blocker(connection, await connection.BeginTransactionAsync());
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, _connection, _transaction);
            await command.ExecuteNonQueryAsync();
        }

        public Task CommitAsync() => _transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>
    /// Counts rename statements. Optionally fails the first one as transient, then applies a change from another
    /// connection before the retry issues its first statement, while the failed attempt holds no locks.
    /// </summary>
    private sealed class FailFirstRenameThenDemote(Func<Task>? change = null, bool failFirst = true) : DbCommandInterceptor
    {
        private Func<Task>? _pending;

        public int Renames { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await ApplyPendingAsync();
            if (command.CommandText.StartsWith("UPDATE auth.\"Workspaces\"", StringComparison.Ordinal) && ++Renames == 1
                && failFirst)
            {
                _pending = change;
                throw new PostgresException("Retry the rename", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            }

            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await ApplyPendingAsync();
            return result;
        }

        private async Task ApplyPendingAsync()
        {
            if (_pending is { } pending)
            {
                _pending = null;
                await pending();
            }
        }
    }

    /// <summary>Fails every commit as transient before it reaches the server, so nothing commits.</summary>
    private sealed class FailCommit : DbTransactionInterceptor
    {
        public int Commits { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Commits++;
            throw new PostgresException("Connection lost during commit", "ERROR", "ERROR",
                PostgresErrorCodes.SerializationFailure);
        }
    }
}
