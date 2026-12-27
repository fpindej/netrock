using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// One pooled restricted connection reused across workspaces A and B under the deployed membership and receipt
/// policies. Each transaction binds its workspace through the production <see cref="DirectoryTransaction"/>, which
/// refuses any scope left behind, and runs the same server-prepared generic plans. A cancelled statement, a failed
/// statement and their rollbacks must leave nothing for the next transaction on the same backend.
/// </summary>
public sealed class WorkspaceScopeReusePostgresTests
{
    private const string Renamed = "workspace.renamed";
    private const long AdvisoryKey = 867_001;

    // No tenant predicate: only row security narrows these probes. The aliases find them in pg_prepared_statements.
    private const string MembershipProbe =
        """SELECT "TenantId" AS scope_reuse_membership FROM auth."WorkspaceMemberships" WHERE "Id" = ANY (@ids)""";

    private const string ReceiptProbe =
        """SELECT "TenantId" AS scope_reuse_receipt FROM audit."WorkspaceAuditEvents" WHERE "Id" = ANY (@ids)""";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTime OccurredAt = new(2026, 12, 27, 10, 30, 15, DateTimeKind.Utc);

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();

    // Shared across workspaces on purpose, so both rows match each probe before row security is applied.
    private readonly Guid _membership = Guid.NewGuid();
    private readonly Guid _receipt = Guid.NewGuid();

    // Run with and without Npgsql's reset on return, so a pass cannot come from the pool reset alone.
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedGenericPlans_CancelFailureAndRetryAcrossWorkspaces_SeeOnlyTheBoundWorkspace(bool noResetOnClose)
    {
        await using var database = await CreateSeededAsync();
        var runtime = database.CreateRuntimeDataSource(b =>
        {
            b.Options = "-c plan_cache_mode=force_generic_plan";
            b.NoResetOnClose = noResetOnClose;
        });
        int? pid = null;

        async Task InTransactionAsync(Guid? tenant, Func<MyProjectDbContext, IDbContextTransaction, Task> body)
        {
            await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(runtime).Options);
            await using var transaction = await db.Database.BeginTransactionAsync();
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            pid ??= connection.ProcessID;
            Assert.Equal(pid, connection.ProcessID);
            if (tenant is { } workspace)
            {
                await DirectoryTransaction.BindWorkspaceAsync(db, workspace, CancellationToken.None);
            }

            await AssertScopeAsync(db, transaction, tenant is { } id ? [id] : []);
            await body(db, transaction);
        }

        await InTransactionAsync(_a, (_, transaction) => transaction.CommitAsync());

        // Cancelled while waiting on a lock the admin connection holds, so the server is mid-statement when it ends.
        await using (var holder = new NpgsqlConnection(database.AdminConnectionString))
        {
            await holder.OpenAsync();
            await ExecuteAsync(holder, null, $"SELECT pg_advisory_lock({AdvisoryKey})");
            await InTransactionAsync(_b, async (db, transaction) =>
            {
                await db.AppendWorkspaceAuditAsync(_b, Guid.NewGuid(), _membership, Renamed, OccurredAt, CancellationToken.None);
                using var cancellation = new CancellationTokenSource();
                var blocked = ExecuteAsync(db, transaction, $"SELECT pg_advisory_xact_lock({AdvisoryKey})", cancellation.Token);
                await WaitForLockWaitAsync(holder, pid!.Value);
                await cancellation.CancelAsync();
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(Timeout));
                Assert.Equal(PostgresErrorCodes.QueryCanceled, Assert.IsType<PostgresException>(cancelled.InnerException).SqlState);
                await transaction.RollbackAsync();
            });
        }

        // The reused statements must deny all rows when no scope is bound after cancellation.
        await InTransactionAsync(null, (_, transaction) => transaction.CommitAsync());

        await InTransactionAsync(_a, async (db, transaction) =>
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO audit."WorkspaceAuditEvents" ("TenantId", "Id", "ActorMembershipId", "Action", "OccurredAt")
                VALUES ({_b}, {Guid.NewGuid()}, {_membership}, {Renamed}, {OccurredAt})
                """));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await transaction.RollbackAsync();
        });

        var retried = Guid.NewGuid();
        await InTransactionAsync(_b, async (db, transaction) =>
        {
            await db.AppendWorkspaceAuditAsync(_b, retried, _membership, Renamed, OccurredAt, CancellationToken.None);
            await transaction.CommitAsync();
        });

        await using var admin = new NpgsqlConnection(database.AdminConnectionString);
        await admin.OpenAsync();
        var committed = await ReadAsync(admin, null, """SELECT "TenantId", "Id" FROM audit."WorkspaceAuditEvents" """,
            r => (Tenant: r.GetGuid(0), Id: r.GetGuid(1)));
        Assert.Equal([(_a, _receipt)], committed.Where(r => r.Tenant == _a));
        Assert.Equal(new[] { retried, _receipt }.Order(), committed.Where(r => r.Tenant == _b).Select(r => r.Id).Order());

        // Count executions under forced generic planning on the reused backend. This does not exclude replanning.
        await using var reused = await runtime.OpenConnectionAsync();
        Assert.Equal(pid, reused.ProcessID);
        Assert.Equal(
            [(1L, 5m, 0m), (1L, 5m, 0m)],
            await ReadAsync(reused, null, """
                SELECT count(*), sum(generic_plans), sum(custom_plans) FROM pg_prepared_statements
                WHERE statement LIKE '%scope_reuse_membership%' UNION ALL
                SELECT count(*), sum(generic_plans), sum(custom_plans) FROM pg_prepared_statements
                WHERE statement LIKE '%scope_reuse_receipt%'
                """, r => (r.GetInt64(0), r.GetDecimal(1), r.GetDecimal(2))));
    }

    private async Task AssertScopeAsync(MyProjectDbContext db, IDbContextTransaction transaction, Guid[] expected)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        foreach (var (sql, id) in new[] { (MembershipProbe, _membership), (ReceiptProbe, _receipt) })
        {
            await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction)transaction.GetDbTransaction());
            command.Parameters.AddWithValue("ids", new[] { id });
            await command.PrepareAsync();
            Assert.True(command.IsPrepared);
            Assert.Equal(expected, await ReadAsync(command, r => r.GetGuid(0)));
        }
    }

    private static async Task WaitForLockWaitAsync(NpgsqlConnection admin, int pid)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid = @pid AND locktype = 'advisory' AND NOT granted)
            """, admin);
        command.Parameters.AddWithValue("pid", pid);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (await command.ExecuteScalarAsync() is true)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("Expected the runtime statement to wait on the advisory lock.");
    }

    private static async Task ExecuteAsync(MyProjectDbContext db, IDbContextTransaction transaction, string sql,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<T>> ReadAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string sql, Func<NpgsqlDataReader, T> map)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await ReadAsync(command, map);
    }

    private static async Task<List<T>> ReadAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> map)
    {
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
        {
            rows.Add(map(reader));
        }
        return rows;
    }

    /// <summary>A and B: the same membership id and the same receipt id, for one account.</summary>
    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
                .UseNpgsql(database.AdminConnectionString).Options);
            db.AddRange(
                new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "test" },
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _membership, UserId = _user, IsOwner = true },
                new WorkspaceMembership { TenantId = _b, Id = _membership, UserId = _user, IsOwner = true });
            await db.SaveChangesAsync();
            db.AddRange(
                new WorkspaceAuditEvent { TenantId = _a, Id = _receipt, ActorMembershipId = _membership, Action = Renamed, OccurredAt = OccurredAt },
                new WorkspaceAuditEvent { TenantId = _b, Id = _receipt, ActorMembershipId = _membership, Action = Renamed, OccurredAt = OccurredAt });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }
}
