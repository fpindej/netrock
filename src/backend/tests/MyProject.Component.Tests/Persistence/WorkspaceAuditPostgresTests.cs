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
/// Workspace receipts appended by the restricted runtime login through
/// <see cref="WorkspaceAuditExtensions.AppendWorkspaceAuditAsync"/>, under forced row security and SELECT and INSERT
/// grants only. Workspaces A and B hold a receipt with the same id, so a predicate that drops the tenant would leak.
/// </summary>
public sealed class WorkspaceAuditPostgresTests
{
    private const string Renamed = "workspace.renamed";

    private static readonly DateTime OccurredAt = new(2026, 12, 27, 10, 30, 15, DateTimeKind.Utc);

    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _shared = Guid.NewGuid();

    [PostgresFact]
    public async Task Append_BoundWorkspace_CommitsReceipt_VisibleOnlyInThatWorkspace()
    {
        await using var database = await CreateSeededAsync();
        var runtime = database.CreateRuntimeDataSource();
        var eventId = Guid.NewGuid();

        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BindAsync(db, _a);
            await db.AppendWorkspaceAuditAsync(_a, eventId, _actor, Renamed, OccurredAt, CancellationToken.None);
            await transaction.CommitAsync();
        }

        Assert.Contains(new Receipt(_a, eventId, _actor, Renamed, OccurredAt), await ReceiptsAsync(database));
        Assert.Equal(new[] { eventId, _shared }.Order(), await VisibleAsync(runtime, _a, null));
        Assert.Equal([_shared], await VisibleAsync(runtime, _b, null));
        Assert.Empty(await VisibleAsync(runtime, null, _user));
        Assert.Empty(await VisibleAsync(runtime, null, null));

        // Direct ids of another workspace's receipt resolve to nothing.
        await using (var db = Runtime(runtime))
        {
            await using var transaction = await BindAsync(db, _b);
            Assert.False(await db.Set<WorkspaceAuditEvent>().AnyAsync(r => r.TenantId == _a && r.Id == eventId));
        }
    }

    [PostgresFact]
    public async Task Append_DuplicateId_AbortsTheCallerTransaction()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database.CreateRuntimeDataSource());
        await using var transaction = await BindAsync(db, _a);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.AppendWorkspaceAuditAsync(_a, _shared, _actor, Renamed, OccurredAt, CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
    }

    [PostgresFact]
    public async Task Append_RolledBack_LeavesNoReceipt()
    {
        await using var database = await CreateSeededAsync();
        var before = await ReceiptsAsync(database);

        await using (var db = Runtime(database.CreateRuntimeDataSource()))
        {
            await using var transaction = await BindAsync(db, _a);
            await db.AppendWorkspaceAuditAsync(_a, Guid.NewGuid(), _actor, Renamed, OccurredAt, CancellationToken.None);
            await transaction.RollbackAsync();
        }

        Assert.Equal(before, await ReceiptsAsync(database));
    }

    [PostgresTheory]
    [InlineData("none")]
    [InlineData("unbound")]
    [InlineData("other")]
    [InlineData("account")]
    [InlineData("inherited")]
    public async Task Append_TransactionNotBoundToTheWorkspace_RefusesBeforeInserting(string scope)
    {
        await using var database = await CreateSeededAsync();
        var before = await ReceiptsAsync(database);
        await using var db = Runtime(database.CreateRuntimeDataSource());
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
            db.AppendWorkspaceAuditAsync(_a, Guid.NewGuid(), _actor, Renamed, OccurredAt, CancellationToken.None));

        Assert.Equal(before, await ReceiptsAsync(database));
    }

    [PostgresTheory]
    [InlineData("tenant")]
    [InlineData("account")]
    [InlineData("none")]
    public async Task DirectInsertOutsideTheBoundWorkspace_DeniedByRowSecurity(string scope)
    {
        await using var database = await CreateSeededAsync();
        var before = await ReceiptsAsync(database);
        await using var db = Runtime(database.CreateRuntimeDataSource());
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (scope == "tenant")
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
        }
        else if (scope == "account")
        {
            await db.Database.ExecuteSqlAsync($"SELECT set_config('app.account_id', {_user.ToString()}, true)");
        }
        var target = scope == "tenant" ? _b : _a;

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO audit."WorkspaceAuditEvents" ("TenantId", "Id", "ActorMembershipId", "Action", "OccurredAt")
            VALUES ({target}, {Guid.NewGuid()}, {_actor}, {Renamed}, {OccurredAt})
            """));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        await transaction.RollbackAsync();
        Assert.Equal(before, await ReceiptsAsync(database));
    }

    [PostgresTheory]
    [InlineData("""UPDATE audit."WorkspaceAuditEvents" SET "Action" = 'workspace.deleted'""")]
    [InlineData("""DELETE FROM audit."WorkspaceAuditEvents" """)]
    [InlineData("""TRUNCATE audit."WorkspaceAuditEvents" """)]
    public async Task Receipts_CannotBeChangedOrRemovedByTheRuntimeLogin(string sql)
    {
        await using var database = await CreateSeededAsync();
        var before = await ReceiptsAsync(database);
        await using var db = Runtime(database.CreateRuntimeDataSource());
        await using var transaction = await BindAsync(db, _a);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        await transaction.RollbackAsync();
        Assert.Equal(before, await ReceiptsAsync(database));
    }

    [PostgresFact]
    public async Task Receipt_OutlivesItsMembership_AndBlocksWorkspaceDeletion()
    {
        await using var database = await CreateSeededAsync();
        var before = await ReceiptsAsync(database);
        await using var admin = Admin(database);

        Assert.Equal(1, await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a).ExecuteDeleteAsync());
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            admin.Set<Workspace>().Where(w => w.Id == _a).ExecuteDeleteAsync());

        Assert.Equal(PostgresErrorCodes.RestrictViolation, error.SqlState);
        Assert.Equal("FK_WorkspaceAuditEvents_Workspaces_TenantId", error.ConstraintName);
        Assert.Equal(before, await ReceiptsAsync(database));
    }

    [PostgresTheory]
    [InlineData("Workspace.Renamed")]
    [InlineData("renamed")]
    [InlineData("workspace.")]
    [InlineData("workspace renamed")]
    public async Task Receipt_MalformedAction_RefusedByTheTable(string action)
    {
        await using var database = await CreateSeededAsync();
        await using var admin = Admin(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() => admin.Database.ExecuteSqlAsync($"""
            INSERT INTO audit."WorkspaceAuditEvents" ("TenantId", "Id", "ActorMembershipId", "Action", "OccurredAt")
            VALUES ({_a}, {Guid.NewGuid()}, {_actor}, {action}, {OccurredAt})
            """));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Theory]
    [InlineData("Workspace.Renamed", DateTimeKind.Utc, false)]
    [InlineData("renamed", DateTimeKind.Utc, false)]
    [InlineData("workspace.renamed ", DateTimeKind.Utc, false)]
    [InlineData("workspace.renamed", DateTimeKind.Local, false)]
    [InlineData("workspace.renamed", DateTimeKind.Unspecified, false)]
    [InlineData("workspace.renamed", DateTimeKind.Utc, true)]
    public async Task Append_InvalidArguments_RefusedBeforeTouchingTheDatabase(string action, DateTimeKind kind,
        bool emptyActor)
    {
        // Never connects: the host does not exist.
        await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=192.0.2.1;Timeout=1").Options);

        await Assert.ThrowsAsync<ArgumentException>(() => db.AppendWorkspaceAuditAsync(Guid.NewGuid(), Guid.NewGuid(),
            emptyActor ? Guid.Empty : Guid.NewGuid(), action, DateTime.SpecifyKind(OccurredAt, kind),
            CancellationToken.None));
    }

    [Fact]
    public async Task Append_ActionLongerThanTheColumn_Refused()
    {
        await using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=192.0.2.1;Timeout=1").Options);
        var action = "workspace." + new string('a', WorkspaceAuditExtensions.MaxActionLength);

        await Assert.ThrowsAsync<ArgumentException>(() => db.AppendWorkspaceAuditAsync(Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), action, OccurredAt, CancellationToken.None));
    }

    /// <summary>A: the actor's membership and a receipt. B: a receipt with the same id.</summary>
    private async Task<PostgresRestrictedRoleDatabase> CreateSeededAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "test" },
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _actor, UserId = _user, IsOwner = true });
            await db.SaveChangesAsync();
            db.AddRange(
                new WorkspaceAuditEvent { TenantId = _a, Id = _shared, ActorMembershipId = _actor, Action = Renamed, OccurredAt = OccurredAt },
                new WorkspaceAuditEvent { TenantId = _b, Id = _shared, ActorMembershipId = Guid.NewGuid(), Action = Renamed, OccurredAt = OccurredAt });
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

    private static MyProjectDbContext Runtime(NpgsqlDataSource runtime) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(runtime).Options);

    private static async Task<IDbContextTransaction> BindAsync(MyProjectDbContext db, Guid tenantId)
    {
        var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, CancellationToken.None);
        return transaction;
    }

    private static async Task<List<Guid>> VisibleAsync(NpgsqlDataSource runtime, Guid? tenant, Guid? account)
    {
        await using var db = Runtime(runtime);
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (tenant is { } tenantId)
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, CancellationToken.None);
        }
        if (account is { } accountId)
        {
            await DirectoryTransaction.BindAccountReadAsync(db, accountId, CancellationToken.None);
        }
        return (await db.Set<WorkspaceAuditEvent>().Select(r => r.Id).ToListAsync()).Order().ToList();
    }

    private sealed record Receipt(Guid TenantId, Guid Id, Guid ActorMembershipId, string Action, DateTime OccurredAt);

    private static async Task<List<Receipt>> ReceiptsAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        return await db.Set<WorkspaceAuditEvent>().OrderBy(r => r.TenantId).ThenBy(r => r.Id)
            .Select(r => new Receipt(r.TenantId, r.Id, r.ActorMembershipId, r.Action, r.OccurredAt)).ToListAsync();
    }
}
