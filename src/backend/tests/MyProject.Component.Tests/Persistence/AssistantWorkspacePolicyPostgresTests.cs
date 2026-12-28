using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The workspace assistant policy, run by the restricted runtime login against
/// <c>assistant-workspace-policy-row-security.sql</c> applied by the owner, with DELETE revoked as owner preparation
/// grants it and <c>verify-assistant-workspace-policy.sql</c> passing first.
/// </summary>
public sealed class AssistantWorkspacePolicyPostgresTests
{
    private const string Stamp = "member-stamp";
    private const string Table = """auth."AssistantWorkspacePolicies" """;

    private static readonly AssistantWorkspacePolicyValues Restricted = new(true, false, false, 50, 5);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _ownerSession = Guid.NewGuid();
    private readonly Guid _ownerMembership = Guid.NewGuid();
    private readonly Guid _reader = Guid.NewGuid();
    private readonly Guid _readerSession = Guid.NewGuid();
    private readonly Guid _readerMembership = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    [PostgresFact]
    public async Task Get_NoStoredPolicy_ReturnsInheritedDefaultsWithEmptyRevision()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var read = await Owner(db).GetAsync(_a, _ownerMembership);

        Assert.Equal(new AssistantWorkspacePolicyRead(AssistantWorkspacePolicyOutcome.Success, Guid.Empty,
            AssistantWorkspacePolicyValues.Default, 0, 0), read);
    }

    [PostgresTheory]
    [InlineData(4, 4)]
    [InlineData(45, 26)]
    public async Task Owner_SeesPlatformCeilingsEvenWhenStoredBudgetIsHigher(int userLimit, int expectedMemberCeiling)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        admin.Add(new AssistantSetting
        {
            Id = AssistantSetting.SingletonId,
            DeploymentLimit = 51,
            UserLimit = userLimit,
            IsEnabled = true,
            Revision = Guid.NewGuid(),
            ConnectionRevision = Guid.NewGuid(),
            UpdatedAt = _clock.GetUtcNow().UtcDateTime
        });
        await admin.SaveChangesAsync();

        var saved = await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted);
        Assert.Equal(Restricted, saved.Values);
        Assert.Equal((26, expectedMemberCeiling), (saved.WorkspaceCeiling, saved.MemberCeiling));
        Assert.Equal(saved, await Owner(db).GetAsync(_a, _ownerMembership));
    }

    [PostgresFact]
    public async Task Update_FromDefaults_StoresPolicyWithOneReceiptAndReplayRecordsNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var saved = await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted);
        var replay = await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted);

        Assert.Equal(AssistantWorkspacePolicyOutcome.Success, saved.Outcome);
        Assert.NotEqual(Guid.Empty, saved.Revision);
        Assert.Equal(saved, replay);
        Assert.Equal(saved, await Owner(db).GetAsync(_a, _ownerMembership));
        await using var admin = Admin(database);
        var stored = await admin.Set<AssistantWorkspacePolicy>().SingleAsync();
        Assert.Equal((_a, saved.Revision, true, false, false, 50, 5), (stored.TenantId, stored.Revision, stored.IsEnabled,
            stored.PersonalKeysEnabled, stored.HistoryEnabled, stored.WorkspaceLimit, stored.MemberLimit));
        var receipt = await admin.Set<WorkspaceAuditEvent>().SingleAsync();
        Assert.Equal((_a, _ownerMembership, AssistantWorkspacePolicyService.ChangedAction),
            (receipt.TenantId, receipt.ActorMembershipId, receipt.Action));
    }

    [PostgresFact]
    public async Task Update_CurrentRevision_ReplacesRevisionAndStoresInheritedLimitsAsMarker()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted);

        var inherit = Restricted with { WorkspaceLimit = null, MemberLimit = 0 };
        var second = await Owner(db).UpdateAsync(_a, _ownerMembership, first.Revision, inherit);

        Assert.Equal(AssistantWorkspacePolicyOutcome.Success, second.Outcome);
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Equal(inherit, (await Owner(db).GetAsync(_a, _ownerMembership)).Values);
        await using var admin = Admin(database);
        var stored = await admin.Set<AssistantWorkspacePolicy>().SingleAsync();
        Assert.Equal((AssistantWorkspacePolicyValues.Inherit, 0), (stored.WorkspaceLimit, stored.MemberLimit));
        Assert.Equal(2, await admin.Set<WorkspaceAuditEvent>().CountAsync());
    }

    [PostgresFact]
    public async Task Update_StaleRevision_IsStaleAndWritesNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var first = await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted);

        var changed = Restricted with { IsEnabled = false };
        Assert.Equal(AssistantWorkspacePolicyOutcome.Stale,
            (await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, changed)).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Stale,
            (await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.NewGuid(), changed)).Outcome);

        Assert.Equal(first, await Owner(db).GetAsync(_a, _ownerMembership));
        await using var admin = Admin(database);
        Assert.Equal(1, await admin.Set<WorkspaceAuditEvent>().CountAsync());
    }

    [PostgresFact]
    public async Task Update_NoRowButStaleRevision_IsStaleAndCreatesNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(AssistantWorkspacePolicyOutcome.Stale,
            (await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.NewGuid(), Restricted)).Outcome);

        await using var admin = Admin(database);
        Assert.False(await admin.Set<AssistantWorkspacePolicy>().AnyAsync());
    }

    [PostgresFact]
    public async Task Operations_MemberWithoutOwnershipOrWrongMembership_AreForbiddenAndWriteNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var reader = Service(db, _reader, _readerSession, _readerMembership, isOwner: false, _a);

        Assert.Equal(AssistantWorkspacePolicyOutcome.Forbidden, (await reader.GetAsync(_a, _readerMembership)).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Forbidden,
            (await reader.UpdateAsync(_a, _readerMembership, Guid.Empty, Restricted)).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Forbidden, (await Owner(db).GetAsync(_a, Guid.NewGuid())).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Forbidden,
            (await Owner(db).UpdateAsync(_a, Guid.NewGuid(), Guid.Empty, Restricted)).Outcome);

        await using var admin = Admin(database);
        Assert.False(await admin.Set<AssistantWorkspacePolicy>().AnyAsync());
    }

    [PostgresFact]
    public async Task Update_OwnerDemotedBeforeWrite_IsForbiddenUnderLock()
    {
        await using var database = await SeedAsync();
        await using (var admin = Admin(database))
        {
            // Hand ownership to the other member, so the workspace stays open.
            await admin.Database.ExecuteSqlAsync($"""
                UPDATE auth."WorkspaceMemberships" SET "Owner" = ("Id" = {_readerMembership})
                WHERE "TenantId" = {_a}
                """);
        }
        await using var db = Runtime(database);

        // The admission still says owner; the transaction rereads the demotion.
        Assert.Equal(AssistantWorkspacePolicyOutcome.Forbidden,
            (await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted)).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Forbidden, (await Owner(db).GetAsync(_a, _ownerMembership)).Outcome);
    }

    [PostgresFact]
    public async Task Operations_ForeignWorkspaceOrExpiredSession_AreMissing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        Assert.Equal(AssistantWorkspacePolicyOutcome.Missing, (await Owner(db).GetAsync(_b, _ownerMembership)).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Missing,
            (await Owner(db).UpdateAsync(_b, _ownerMembership, Guid.Empty, Restricted)).Outcome);
        _clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal(AssistantWorkspacePolicyOutcome.Missing, (await Owner(db).GetAsync(_a, _ownerMembership)).Outcome);
        Assert.Equal(AssistantWorkspacePolicyOutcome.Missing,
            (await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted)).Outcome);
    }

    [PostgresTheory]
    [InlineData(-1, null)]
    [InlineData(null, AssistantWorkspacePolicyValues.MaxLimit + 1)]
    public async Task Update_LimitOutOfRange_IsInvalid(int? workspaceLimit, int? memberLimit)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);

        var result = await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty,
            Restricted with { WorkspaceLimit = workspaceLimit, MemberLimit = memberLimit });

        Assert.Equal(AssistantWorkspacePolicyOutcome.Invalid, result.Outcome);
    }

    [PostgresFact]
    public async Task Update_AuditRejected_RollsBackThePolicy()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Database.ExecuteSqlRawAsync(
            $"""ALTER TABLE audit."WorkspaceAuditEvents" ADD CHECK ("Action" <> '{AssistantWorkspacePolicyService.ChangedAction}')""");
        await using var db = Runtime(database);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.False(await admin.Set<AssistantWorkspacePolicy>().AnyAsync());
    }

    [PostgresFact]
    public async Task RowSecurity_RuntimeOutsideTheWorkspace_SeesAndChangesNothing()
    {
        await using var database = await SeedAsync();
        await using (var db = Runtime(database))
        {
            Assert.Equal(AssistantWorkspacePolicyOutcome.Success,
                (await Owner(db).UpdateAsync(_a, _ownerMembership, Guid.Empty, Restricted)).Outcome);
        }

        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        Assert.Equal(0L, await ScalarAsync(connection, null, $"SELECT count(*) FROM {Table}"));
        Assert.Equal(0L, await ScalarAsync(connection, _b, $"SELECT count(*) FROM {Table}"));
        Assert.Equal(1L, await ScalarAsync(connection, _a, $"SELECT count(*) FROM {Table}"));
        Assert.Equal(0, await ExecuteAsync(connection, _b, $"""UPDATE {Table} SET "Enabled" = false"""));

        var insert = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, _b, $"""
            INSERT INTO {Table} ("TenantId", "Revision", "Enabled", "PersonalKeysEnabled", "HistoryEnabled", "WorkspaceLimit", "MemberLimit")
            VALUES ('{_a}', '{Guid.NewGuid()}', true, true, true, 1, 1)
            """));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, insert.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, _a, $"DELETE FROM {Table}"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, delete.SqlState);

        await using var admin = Admin(database);
        Assert.True((await admin.Set<AssistantWorkspacePolicy>().SingleAsync()).IsEnabled);
    }

    [PostgresFact]
    public async Task Funding_IsolatedEvenWithCompetingPlatformOrAccountScopes()
    {
        await using var database = await SeedAsync();
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        await AdminExecuteAsync(database, $"""
            INSERT INTO auth."AssistantWorkspaceKeys" ("TenantId", "Provider", "Revision", "EncryptedKey")
            VALUES ('{_a}', 'Example', '{Guid.NewGuid()}', 'sealed');
            INSERT INTO auth."AssistantFundingUsage" ("TenantId", "Provider", "Model", "Source", "Day", "Requests")
            VALUES ('{_a}', 'Example', 'sample', 'Workspace', CURRENT_DATE, 1)
            """);
        foreach (var table in new[] { """auth."AssistantWorkspaceKeys" """, """auth."AssistantFundingUsage" """ })
        {
            var count = $"SELECT count(*) FROM {table}";
            Assert.Equal(1L, await ScalarAsync(connection, _a, count));
            Assert.Equal(0L, await ScalarAsync(connection, _b, count));
            Assert.Equal(0L, await ScalarAsync(connection, null, count));
            Assert.Equal(0L, await ScalarAsync(connection, _a, $"SET LOCAL app.platform_directory = 'on'; {count}"));
            Assert.Equal(0L, await ScalarAsync(connection, _a, $"SET LOCAL app.support_grant = '{Guid.NewGuid()}'; {count}"));
            Assert.Equal(0L, await ScalarAsync(connection, _a, $"SET LOCAL app.account_id = '{_owner}'; {count}"));
            Assert.Equal(0, await ExecuteAsync(connection, _b, $"""UPDATE {table} SET "Provider" = 'Other'"""));
            Assert.Equal(1, await ExecuteAsync(connection, _a, $"""UPDATE {table} SET "Provider" = 'Other'"""));
            var move = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteAsync(connection, _a, $"""UPDATE {table} SET "TenantId" = '{_b}'"""));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, move.SqlState);
            var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, _a, $"DELETE FROM {table}"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, delete.SqlState);
        }
    }

    [PostgresTheory]
    [InlineData("AssistantWorkspaceKeys")]
    [InlineData("AssistantFundingUsage")]
    public async Task Funding_UnexpectedPolicyBlocksInstallationAndRuntime(string table)
    {
        await using var database = await SeedAsync();
        await WorkspaceDirectorySchema.ApplyFundingRowSecurityAsync(database, database.OwnerRole);
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);
        await AdminExecuteAsync(database, $"""ALTER POLICY tenant_read ON auth."{table}" USING (true)""");
        await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        await AdminExecuteAsync(database, $"""CREATE POLICY extra ON auth."{table}" FOR SELECT USING (true)""");
        await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
        await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.ApplyFundingRowSecurityAsync(database, database.OwnerRole));
    }

    [PostgresFact]
    public async Task ReadPolicy_UnboundOrOtherWorkspaceTransaction_FailsClosed()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database, retry: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.ReadAssistantWorkspacePolicyAsync(_a, CancellationToken.None));
        await using var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(db, _b, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            db.ReadAssistantWorkspacePolicyAsync(_a, CancellationToken.None));
    }

    [PostgresFact]
    public async Task Verifier_DeleteGranted_Fails()
    {
        await using var database = await SeedAsync();
        await AdminExecuteAsync(database, $"GRANT DELETE ON {Table} TO {database.RuntimeRole}");

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));

        Assert.Contains("Unsafe assistant workspace policy", error.MessageText, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Installer_RerunAndUnexpectedPolicy_ReplacesOnlyItsOwnPolicies()
    {
        await using var database = await SeedAsync();
        await WorkspaceDirectorySchema.ApplyPolicyRowSecurityAsync(database, database.OwnerRole);
        await WorkspaceDirectorySchema.VerifyRuntimeAsync(database);

        await AdminExecuteAsync(database, $"CREATE POLICY extra ON {Table} FOR SELECT USING (true)");

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.ApplyPolicyRowSecurityAsync(database, database.OwnerRole));
        Assert.Contains("Unexpected policy", error.MessageText, StringComparison.Ordinal);
        await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyRuntimeAsync(database));
    }

    [PostgresFact]
    public async Task Installer_NotTheOwner_Refuses()
    {
        await using var database = await SeedAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.ApplyPolicyRowSecurityAsync(database, database.RuntimeRole));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    private AssistantWorkspacePolicyService Owner(MyProjectDbContext db) =>
        Service(db, _owner, _ownerSession, _ownerMembership, isOwner: true, _a);

    private AssistantWorkspacePolicyService Service(MyProjectDbContext db, Guid userId, Guid sessionId,
        Guid membershipId, bool isOwner, Guid tenantId)
    {
        var http = new DefaultHttpContext();
        http.Features.Set(new ValidatedSession(userId, sessionId, HashHelper.Sha256(Stamp)));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(tenantId, "A", userId, membershipId, isOwner, 0,
            FrozenSet<Guid>.Empty, FrozenSet<string>.Empty)
        { Multiple = true });
        return new AssistantWorkspacePolicyService(db, _clock, admission,
            new HttpContextAccessor { HttpContext = http }, Microsoft.Extensions.Options.Options.Create(new AssistantOptions()),
            new AssistantWorkspaceKeyCodec(Substitute.For<ISecretEncryptionService>()));
    }

    /// <summary>A: owned by the owner, with a plain member. B: owned by the plain member only.</summary>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            db.AddRange(
                new ApplicationUser { Id = _owner, UserName = "owner", EmailConfirmed = true, SecurityStamp = Stamp },
                new ApplicationUser { Id = _reader, UserName = "reader", EmailConfirmed = true, SecurityStamp = Stamp },
                new UserSession { Id = _ownerSession, UserId = _owner, CreatedAt = now, ExpiresAt = now.AddDays(7), IsPersistent = false },
                new UserSession { Id = _readerSession, UserId = _reader, CreatedAt = now, ExpiresAt = now.AddDays(7), IsPersistent = false },
                new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true },
                new Workspace { Id = _a, Name = "A", Status = WorkspaceStatus.Active },
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _a, Id = _ownerMembership, UserId = _owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _a, Id = _readerMembership, UserId = _reader, IsOwner = false },
                new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _reader, IsOwner = true });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static async Task AdminExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Run one statement in its own runtime transaction, bound to <paramref name="tenantId"/> when given.</summary>
    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, Guid? tenantId, string sql)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await BindAsync(connection, transaction, tenantId);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteScalarAsync();
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, Guid? tenantId, string sql)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await BindAsync(connection, transaction, tenantId);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid? tenantId)
    {
        if (tenantId is { } id)
        {
            await using var bind = new NpgsqlCommand("SELECT set_config('app.tenant_id', @id, true)", connection, transaction);
            bind.Parameters.AddWithValue("id", id.ToString("D"));
            await bind.ExecuteNonQueryAsync();
        }
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        { SearchPath = PostgresRestrictedRoleDatabase.Schema }.ConnectionString).Options);

    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, bool retry = true) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(database.CreateRuntimeDataSource(builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema), npgsql =>
            {
                if (retry)
                {
                    npgsql.EnableRetryOnFailure();
                }
            }).Options);
}
