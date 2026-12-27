using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Time.Testing;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The four-counter assistant reservation run by the restricted runtime login, with
/// <c>assistant-workspace-usage-row-security.sql</c> applied by the owner and DELETE revoked on the workspace
/// counters. The account holds v2.6.3 counters and counters in workspaces A and B.
/// </summary>
public sealed class AssistantReservationPostgresTests
{
    private static readonly DateOnly Today = new(2026, 12, 27);
    private static readonly AssistantRequestLimits Roomy = new(100, 100, 100, 100);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 23, 59, 59, TimeSpan.Zero));
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _membership = Guid.NewGuid();
    private readonly Guid _deploymentRevision = Guid.NewGuid();
    private readonly Guid _accountRevision = Guid.NewGuid();

    [PostgresFact]
    public async Task Reserve_UnderEveryLimit_IncrementsAllFour_ContinuingLegacyCounters()
    {
        await using var database = await CreateSeededAsync();

        var reservation = await ReserveCommittedAsync(database, _a, Roomy);

        Assert.Equal(new AssistantReservation(AssistantReservationOutcome.Reserved, Today, 6, 3, 4, 2), reservation);
        var state = await StateAsync(database);
        Assert.Equal((Today, 6), state.Global[Guid.Empty]);
        Assert.Equal((Today, 3), state.Global[_user]);
        Assert.Equal((Today, 4), state.Workspace[(_a, Guid.Empty)]);
        Assert.Equal((Today, 2), state.Workspace[(_a, _user)]);
        Assert.Equal((Today, 9), state.Workspace[(_b, Guid.Empty)]);
        // Both v2.6.3 rows rotate their concurrency token, so an earlier optimistic read cannot overwrite them.
        Assert.DoesNotContain(_deploymentRevision, state.Revisions.Values);
        Assert.DoesNotContain(_accountRevision, state.Revisions.Values);
    }

    [PostgresFact]
    public async Task Reserve_FirstUseInWorkspace_InsertsTotalAndAccountCounters()
    {
        await using var database = await CreateSeededAsync();
        var fresh = Guid.NewGuid();
        await SeedWorkspaceAsync(database, fresh);

        var reservation = await ReserveCommittedAsync(database, fresh, Roomy);

        Assert.Equal(AssistantReservationOutcome.Reserved, reservation.Outcome);
        var state = await StateAsync(database);
        Assert.Equal((Today, 1), state.Workspace[(fresh, Guid.Empty)]);
        Assert.Equal((Today, 1), state.Workspace[(fresh, _user)]);
    }

    [PostgresTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Reserve_AnyCounterFull_ChangesNone_AndKeepsTheCallerTransactionUsable(int full)
    {
        var expected = new[]
        {
            AssistantReservationOutcome.DeploymentExhausted, AssistantReservationOutcome.AccountExhausted,
            AssistantReservationOutcome.WorkspaceExhausted, AssistantReservationOutcome.MemberExhausted
        }[full];
        await using var database = await CreateSeededAsync();
        var before = await StateAsync(database);
        // Each limit equals today's count, so exactly one counter is full.
        var limits = new AssistantRequestLimits(full == 0 ? 5 : 100, full == 1 ? 2 : 100, full == 2 ? 3 : 100,
            full == 3 ? 1 : 100);
        var receipt = Guid.NewGuid();

        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a);
            await db.AppendWorkspaceAuditAsync(_a, receipt, _membership, "assistant.requested",
                _clock.GetUtcNow().UtcDateTime, CancellationToken.None);

            var reservation = await db.ReserveAssistantRequestAsync(_a, _user, limits, _clock, CancellationToken.None);

            Assert.Equal(new AssistantReservation(expected, Today, 0, 0, 0, 0), reservation);
            await transaction.CommitAsync();
        }

        AssertSame(before, await StateAsync(database));
        await using var admin = Admin(database);
        Assert.True(await admin.Set<WorkspaceAuditEvent>().AnyAsync(r => r.TenantId == _a && r.Id == receipt));
    }

    [PostgresFact]
    public async Task Reserve_FailingAfterTheFirstIncrement_RollsBackItsWrites_AndKeepsTheCallerTransactionUsable()
    {
        await using var database = await CreateSeededAsync();
        var before = await StateAsync(database);
        var receipt = Guid.NewGuid();

        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a);
            await db.AppendWorkspaceAuditAsync(_a, receipt, _membership, "assistant.requested",
                _clock.GetUtcNow().UtcDateTime, CancellationToken.None);

            // The deployment increment succeeds, then the unknown account's counter fails its foreign key.
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                db.ReserveAssistantRequestAsync(_a, Guid.NewGuid(), Roomy, _clock, CancellationToken.None));

            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
            await transaction.CommitAsync();
        }

        AssertSame(before, await StateAsync(database));
        await using var admin = Admin(database);
        Assert.True(await admin.Set<WorkspaceAuditEvent>().AnyAsync(r => r.TenantId == _a && r.Id == receipt));
    }

    [PostgresFact]
    public async Task Reserve_BehindAHeldReservation_TimesOut_WithoutChangingAnything()
    {
        await using var database = await CreateSeededAsync();
        await using var holder = Runtime(database);
        await using var held = await BindAsync(holder, _b);
        await holder.ReserveAssistantRequestAsync(_b, _other, Roomy, _clock, CancellationToken.None);
        var before = await StateAsync(database);

        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = 200");

            // EF reports the lock timeout as a transient failure for the caller's retry decision.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                db.ReserveAssistantRequestAsync(_a, _user, Roomy, _clock, CancellationToken.None));

            Assert.Equal(PostgresErrorCodes.LockNotAvailable,
                Assert.IsType<PostgresException>(error.InnerException).SqlState);
            // Still usable after the savepoint rollback.
            Assert.True(await DirectoryTransaction.MatchesWorkspaceAsync(db, _a, CancellationToken.None));
            await transaction.CommitAsync();
        }

        await held.RollbackAsync();
        AssertSame(before, await StateAsync(database));
    }

    [PostgresTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Reserve_ZeroLimitOnAMissingCounter_InsertsNothing(int zero)
    {
        await using var database = await CreateSeededAsync();
        await using (var admin = Admin(database))
        {
            await admin.Database.ExecuteSqlRawAsync("""DELETE FROM "AssistantUsage"; DELETE FROM auth."AssistantWorkspaceUsage" """);
        }
        var limits = new AssistantRequestLimits(zero == 0 ? 0 : 1, zero == 1 ? 0 : 1, zero == 2 ? 0 : 1, zero == 3 ? 0 : 1);

        var reservation = await ReserveCommittedAsync(database, _a, limits);

        Assert.NotEqual(AssistantReservationOutcome.Reserved, reservation.Outcome);
        var state = await StateAsync(database);
        Assert.Empty(state.Global);
        Assert.Empty(state.Workspace);
    }

    [PostgresFact]
    public async Task Reserve_StoredEarlierDay_RestartsEveryCounterAtOne()
    {
        await using var database = await CreateSeededAsync();
        await using (var admin = Admin(database))
        {
            await admin.Database.ExecuteSqlRawAsync("""
                UPDATE "AssistantUsage" SET "Day" = "Day" - 1;
                UPDATE auth."AssistantWorkspaceUsage" SET "Day" = "Day" - 3;
                """);
        }

        // Limits below yesterday's counts still admit the first request of the new day.
        var reservation = await ReserveCommittedAsync(database, _a, new AssistantRequestLimits(1, 1, 1, 1));

        Assert.Equal(new AssistantReservation(AssistantReservationOutcome.Reserved, Today, 1, 1, 1, 1), reservation);
        var state = await StateAsync(database);
        Assert.Equal((Today, 1), state.Global[Guid.Empty]);
        Assert.Equal((Today, 1), state.Workspace[(_a, _user)]);
    }

    [PostgresTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Reserve_CounterAlreadyOnALaterDay_RefusesWithoutBackdatingAny(int ahead)
    {
        await using var database = await CreateSeededAsync();
        await using (var admin = Admin(database))
        {
            var sql = ahead switch
            {
                0 => """UPDATE "AssistantUsage" SET "Day" = "Day" + 1 WHERE "Id" = {0}""",
                1 => """UPDATE "AssistantUsage" SET "Day" = "Day" + 1 WHERE "Id" = {1}""",
                2 => """UPDATE auth."AssistantWorkspaceUsage" SET "Day" = "Day" + 1 WHERE "TenantId" = {2} AND "AccountId" = {0}""",
                _ => """UPDATE auth."AssistantWorkspaceUsage" SET "Day" = "Day" + 1 WHERE "TenantId" = {2} AND "AccountId" = {1}"""
            };
            await admin.Database.ExecuteSqlRawAsync(sql, Guid.Empty, _user, _a);
        }
        var before = await StateAsync(database);

        var reservation = await ReserveCommittedAsync(database, _a, Roomy);

        Assert.Equal(AssistantReservationOutcome.ClockBehind, reservation.Outcome);
        AssertSame(before, await StateAsync(database));
    }

    [PostgresTheory]
    [InlineData("none")]
    [InlineData("unbound")]
    [InlineData("other")]
    [InlineData("account")]
    [InlineData("inherited")]
    public async Task Reserve_TransactionNotBoundToTheWorkspace_RefusesBeforeWriting(string scope)
    {
        await using var database = await CreateSeededAsync();
        var before = await StateAsync(database);
        await using (var db = Runtime(database))
        {
            await using var transaction = scope == "none" ? null : await db.Database.BeginTransactionAsync();
            switch (scope)
            {
                case "other":
                    await DirectoryTransaction.BindWorkspaceAsync(db, _b, CancellationToken.None);
                    break;
                case "account":
                    await DirectoryTransaction.BindAccountReadAsync(db, _user, CancellationToken.None);
                    break;
                case "inherited":
                    // A matching workspace without this transaction's marker, as a pooled session could leave behind.
                    await db.Database.ExecuteSqlAsync($"SELECT set_config('app.tenant_id', {_a.ToString()}, true)");
                    break;
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                db.ReserveAssistantRequestAsync(_a, _user, Roomy, _clock, CancellationToken.None));
            if (transaction is not null)
            {
                await transaction.CommitAsync();
            }
        }

        AssertSame(before, await StateAsync(database));
    }

    [PostgresTheory]
    [InlineData("tenant")]
    [InlineData("account")]
    [InlineData("platform")]
    [InlineData("none")]
    public async Task WorkspaceCounters_OutsideTheBoundWorkspace_InvisibleAndUnwritable(string scope)
    {
        await using var database = await CreateSeededAsync();
        var before = await StateAsync(database);
        await using (var db = Runtime(database))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            switch (scope)
            {
                case "tenant":
                    await DirectoryTransaction.BindWorkspaceAsync(db, _b, CancellationToken.None);
                    break;
                case "account":
                    await db.Database.ExecuteSqlAsync($"SELECT set_config('app.account_id', {_user.ToString()}, true)");
                    break;
                case "platform":
                    await DirectoryTransaction.BindPlatformReadAsync(db, _user, CancellationToken.None);
                    break;
            }

            var visible = await db.Set<AssistantWorkspaceUsage>().Select(u => u.TenantId).Distinct().ToListAsync();
            Assert.Equal(scope == "tenant" ? new[] { _b } : [], visible);
            Assert.Equal(0, await db.Set<AssistantWorkspaceUsage>().Where(u => u.TenantId == _a)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Requests, 0)));
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."AssistantWorkspaceUsage" ("TenantId", "AccountId", "Day", "Requests")
                VALUES ({_a}, {Guid.Empty}, {Today}, 0)
                """));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }

        AssertSame(before, await StateAsync(database));
    }

    [PostgresFact]
    public async Task WorkspaceCounters_DeleteRefusedToTheRuntimeLogin()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _a);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("""DELETE FROM auth."AssistantWorkspaceUsage" """));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [PostgresFact]
    public async Task Reserve_AfterLeavingAndRejoining_ContinuesTheAccountBudget()
    {
        await using var database = await CreateSeededAsync();
        await using (var admin = Admin(database))
        {
            await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a && m.UserId == _user).ExecuteDeleteAsync();
            admin.Add(new WorkspaceMembership { TenantId = _a, Id = Guid.NewGuid(), UserId = _user });
            await admin.SaveChangesAsync();
        }

        var reservation = await ReserveCommittedAsync(database, _a, Roomy with { Member = 2 });

        Assert.Equal(2, reservation.MemberRequests);
        Assert.Equal(AssistantReservationOutcome.MemberExhausted,
            (await ReserveCommittedAsync(database, _a, Roomy with { Member = 2 })).Outcome);
    }

    [PostgresFact]
    public async Task AccountDeletion_RemovesOnlyThatAccountsCounters_KeepingTotals()
    {
        await using var database = await CreateSeededAsync();
        var before = await StateAsync(database);

        await using (var db = Runtime(database))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var removed = await new AccountMembershipGuard(db)
                .RemoveForAccountDeletionAsync(_user, new Error("owner", "owner"), CancellationToken.None);
            Assert.True(removed.IsSuccess);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""DELETE FROM auth."Users" WHERE "Id" = {_user}"""));
            await transaction.CommitAsync();
        }

        var after = await StateAsync(database);
        Assert.Equal(before.Global[Guid.Empty], after.Global[Guid.Empty]);
        Assert.False(after.Global.ContainsKey(_user));
        Assert.Equal(before.Workspace.Where(c => c.Key.AccountId != _user).OrderBy(c => c.Key),
            after.Workspace.OrderBy(c => c.Key));
        Assert.Contains((_a, _other), after.Workspace.Keys);
    }

    [PostgresFact]
    public async Task LegacyOptimisticSave_AfterAReservation_FailsOnRevision()
    {
        await using var database = await CreateSeededAsync();
        await using var legacy = Admin(database);
        var total = await legacy.Set<AssistantUsage>().SingleAsync(u => u.Id == Guid.Empty);

        await ReserveCommittedAsync(database, _a, Roomy);
        total.Requests++;
        total.Revision = Guid.NewGuid();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => legacy.SaveChangesAsync());
        Assert.Equal((Today, 6), (await StateAsync(database)).Global[Guid.Empty]);
    }

    [PostgresFact]
    public async Task Reserve_Concurrently_AdmitsExactlyTheLimit()
    {
        await using var database = await CreateSeededAsync();
        var runtime = database.CreateRuntimeDataSource(builder =>
        {
            builder.SearchPath = PostgresRestrictedRoleDatabase.Schema;
            builder.MaxPoolSize = 6;
        });
        using var start = new SemaphoreSlim(0);

        var attempts = Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var db = Runtime(runtime);
            await using var transaction = await BindAsync(db, _a);
            await start.WaitAsync();
            var reservation = await db.ReserveAssistantRequestAsync(_a, _user, Roomy with { Member = 4 }, _clock,
                CancellationToken.None);
            await transaction.CommitAsync();
            return reservation.Outcome;
        }).ToList();
        start.Release(attempts.Count);
        var outcomes = await Task.WhenAll(attempts);

        Assert.Equal(3, outcomes.Count(o => o == AssistantReservationOutcome.Reserved));
        Assert.Equal(3, outcomes.Count(o => o == AssistantReservationOutcome.MemberExhausted));
        var state = await StateAsync(database);
        Assert.Equal((Today, 8), state.Global[Guid.Empty]);
        Assert.Equal((Today, 4), state.Workspace[(_a, _user)]);
    }

    [PostgresFact]
    public async Task MemberCounter_RequiresAnAccountReference_EvenWhenUserIdIsNull()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Admin(database);
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO auth."AssistantWorkspaceUsage" ("TenantId", "AccountId", "UserId", "Day", "Requests")
            VALUES ({_a}, {Guid.NewGuid()}, NULL, {Today}, 1)
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("CK_AssistantWorkspaceUsage_Owner", error.ConstraintName);
    }

    [PostgresTheory]
    [InlineData("""ALTER POLICY tenant_update ON auth."AssistantWorkspaceUsage" WITH CHECK (true)""")]
    [InlineData("""CREATE POLICY extra ON auth."AssistantWorkspaceUsage" AS RESTRICTIVE USING (false)""")]
    [InlineData("""ALTER TABLE auth."AssistantWorkspaceUsage" NO FORCE ROW LEVEL SECURITY""")]
    [InlineData("""GRANT DELETE ON auth."AssistantWorkspaceUsage" TO {runtime}""")]
    [InlineData("""REVOKE INSERT ON auth."AssistantWorkspaceUsage" FROM {runtime}""")]
    public async Task Runtime_RejectsQuotaPolicyOrGrantDrift(string sql)
    {
        await using var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var change = new NpgsqlCommand(sql.Replace("{runtime}", database.RuntimeRole, StringComparison.Ordinal), connection);
        await change.ExecuteNonQueryAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        Assert.Contains("assistant workspace usage", error.MessageText);
    }

    [PostgresFact]
    public async Task Artifact_ForcesTheDirectoryTenantPredicateOnEveryCommand()
    {
        await using var database = await CreateSeededAsync();
        // Reapplying replaces only its own marked policies.
        await WorkspaceDirectorySchema.ApplyUsageRowSecurityAsync(database, database.OwnerRole);
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT pg_get_userbyid(c.relowner)::text, c.relrowsecurity AND c.relforcerowsecurity,
                (SELECT string_agg(p.polname || ':' || p.polcmd::text, ',' ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid),
                (SELECT bool_and(coalesce(pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)) = reviewed.expr
                                 AND (p.polwithcheck IS NULL OR pg_get_expr(p.polwithcheck, p.polrelid) = reviewed.expr))
                 FROM pg_policy p,
                      (SELECT pg_get_expr(a.polqual, a.polrelid) AS expr FROM pg_policy a
                       WHERE a.polrelid = 'audit."WorkspaceAuditEvents"'::regclass AND a.polname = 'tenant_read') reviewed
                 WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'auth."AssistantWorkspaceUsage"'::regclass
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((database.OwnerRole, true, "tenant_insert:a,tenant_read:r,tenant_update:w", true),
            (reader.GetString(0), reader.GetBoolean(1), reader.GetString(2), reader.GetBoolean(3)));
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(false, false, -1)]
    public async Task Reserve_InvalidArguments_RefusedBeforeTouchingTheDatabase(bool emptyTenant, bool emptyAccount,
        int member)
    {
        // Never connects: the host does not exist.
        await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=192.0.2.1;Timeout=1").Options);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => db.ReserveAssistantRequestAsync(
            emptyTenant ? Guid.Empty : Guid.NewGuid(), emptyAccount ? Guid.Empty : Guid.NewGuid(),
            Roomy with { Member = member }, _clock, CancellationToken.None));
    }

    /// <summary>
    /// v2.6.3 counters: deployment 5 and account 2 today. Workspace A: total 3, the account 1, another account 4.
    /// Workspace B: total 9 and the account 9.
    /// </summary>
    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "test" },
                new ApplicationUser { Id = _other, UserName = "other", EmailConfirmed = true, SecurityStamp = "test" },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new AssistantUsage { Id = Guid.Empty, Day = Today, Requests = 5, Revision = _deploymentRevision },
                new AssistantUsage { Id = _user, UserId = _user, Day = Today, Requests = 2, Revision = _accountRevision });
            await db.SaveChangesAsync();
            db.AddRange(
                new WorkspaceMembership { TenantId = _a, Id = _membership, UserId = _user },
                new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _user },
                new AssistantWorkspaceUsage { TenantId = _a, AccountId = Guid.Empty, Day = Today, Requests = 3 },
                new AssistantWorkspaceUsage { TenantId = _a, AccountId = _user, UserId = _user, Day = Today, Requests = 1 },
                new AssistantWorkspaceUsage { TenantId = _a, AccountId = _other, UserId = _other, Day = Today, Requests = 4 },
                new AssistantWorkspaceUsage { TenantId = _b, AccountId = Guid.Empty, Day = Today, Requests = 9 },
                new AssistantWorkspaceUsage { TenantId = _b, AccountId = _user, UserId = _user, Day = Today, Requests = 9 });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static async Task SeedWorkspaceAsync(PostgresRestrictedRoleDatabase database, Guid tenantId)
    {
        await using var db = Admin(database);
        db.Add(new Workspace { Id = tenantId, Name = "Fresh", Status = WorkspaceStatus.Active });
        await db.SaveChangesAsync();
    }

    private async Task<AssistantReservation> ReserveCommittedAsync(PostgresRestrictedRoleDatabase database,
        Guid tenantId, AssistantRequestLimits limits)
    {
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, tenantId);
        var reservation = await db.ReserveAssistantRequestAsync(tenantId, _user, limits, _clock, CancellationToken.None);
        await transaction.CommitAsync();
        return reservation;
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
            { SearchPath = PostgresRestrictedRoleDatabase.Schema }.ConnectionString).Options);

    // The v2.6.3 counters live in the default schema, which the fixture places in its app schema.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database) =>
        Runtime(database.CreateRuntimeDataSource(builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema));

    private static MyProjectDbContext Runtime(NpgsqlDataSource runtime) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(runtime).Options);

    private static async Task<IDbContextTransaction> BindAsync(MyProjectDbContext db, Guid tenantId)
    {
        var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, CancellationToken.None);
        return transaction;
    }

    private sealed record State(
        Dictionary<Guid, (DateOnly Day, int Requests)> Global,
        Dictionary<Guid, Guid> Revisions,
        Dictionary<(Guid TenantId, Guid AccountId), (DateOnly Day, int Requests)> Workspace);

    private static async Task<State> StateAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var global = await db.Set<AssistantUsage>().AsNoTracking().ToListAsync();
        var workspace = await db.Set<AssistantWorkspaceUsage>().AsNoTracking().ToListAsync();
        return new State(
            global.ToDictionary(u => u.Id, u => (u.Day, u.Requests)),
            global.ToDictionary(u => u.Id, u => u.Revision),
            workspace.ToDictionary(u => (u.TenantId, u.AccountId), u => (u.Day, u.Requests)));
    }

    private static void AssertSame(State before, State after)
    {
        Assert.Equal(before.Global.OrderBy(c => c.Key), after.Global.OrderBy(c => c.Key));
        Assert.Equal(before.Revisions.OrderBy(c => c.Key), after.Revisions.OrderBy(c => c.Key));
        Assert.Equal(before.Workspace.OrderBy(c => c.Key), after.Workspace.OrderBy(c => c.Key));
    }
}
