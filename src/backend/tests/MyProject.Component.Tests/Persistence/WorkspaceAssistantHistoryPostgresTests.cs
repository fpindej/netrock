using System.Collections.Frozen;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Jobs.RecurringJobs;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Workspace assistant history under <c>workspace-assistant-history-row-security.sql</c>, run by the restricted runtime
/// login with the grants owner preparation should give, and checked by <c>verify-workspace-assistant-history.sql</c>.
/// The account holds memberships in workspaces A and B and a legacy single-tenant conversation; a second account is a
/// member of A.
/// </summary>
public sealed class WorkspaceAssistantHistoryPostgresTests
{
    private static readonly DateTime Updated = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _memberA = Guid.NewGuid();
    private readonly Guid _otherA = Guid.NewGuid();
    private readonly Guid _memberB = Guid.NewGuid();
    private readonly Guid _conversationA = Guid.NewGuid();
    private readonly Guid _otherConversationA = Guid.NewGuid();
    private readonly Guid _conversationB = Guid.NewGuid();
    private readonly Guid _legacy = Guid.NewGuid();

    [PostgresFact]
    public async Task Read_BoundMembership_SeesOnlyItsOwnConversationsAndExchanges()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _a, _memberA);

        Assert.Equal([_conversationA], await db.Set<WorkspaceConversation>().Select(c => c.Id).ToListAsync());
        Assert.Equal([1, 2], await db.Set<WorkspaceExchange>().OrderBy(e => e.Sequence).Select(e => e.Sequence).ToListAsync());
    }

    [PostgresFact]
    public async Task Read_WorkspaceOnly_SeesNothing_AndCannotInsert()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);

        Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
        db.Add(Conversation(_a, _memberA, slot: 5));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await SaveErrorAsync(db));
    }

    [PostgresFact]
    public async Task Read_NoDirectoryScope_SeesNothing()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);

        Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
    }

    [PostgresTheory]
    [InlineData("app.account_id")]
    [InlineData("app.platform_directory")]
    [InlineData("app.support_grant")]
    public async Task Read_AccountOrPlatformSelectorAlongside_SeesNothing_AndCannotInsert(string selector)
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _a, _memberA);
        await db.Database.ExecuteSqlAsync($"SELECT set_config({selector}, {_user.ToString("D")}, true)");

        Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
        db.Add(Conversation(_a, _memberA, slot: 5));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await SaveErrorAsync(db));
    }

    [PostgresFact]
    public async Task Read_SameAccountInAnotherWorkspace_SeesOnlyThatMembershipsHistory()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _b, _memberB);

        Assert.Equal([_conversationB], await db.Set<WorkspaceConversation>().Select(c => c.Id).ToListAsync());
        Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
    }

    [PostgresFact]
    public async Task Read_MembershipOfAnotherWorkspace_SeesNothing_AndCannotWriteAcrossTenants()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        // The B membership bound inside workspace A: neither key matches a row on its own.
        await using var transaction = await BindAsync(db, _a, _memberB);

        Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        Assert.Equal(0, await db.Database.ExecuteSqlAsync(
            $"""UPDATE auth."WorkspaceConversations" SET "TurnCount" = 9 WHERE "TenantId" = {_b}"""));
        Assert.Equal(0, await db.Database.ExecuteSqlAsync(
            $"""DELETE FROM auth."WorkspaceConversations" WHERE "TenantId" = {_b}"""));
        db.Add(Conversation(_b, _memberB, slot: 5));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await SaveErrorAsync(db));
        db.ChangeTracker.Clear();
        // Passing row security still needs the membership to exist in the conversation's workspace.
        db.Add(Conversation(_a, _memberB, slot: 5));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, await SaveErrorAsync(db));
    }

    [PostgresFact]
    public async Task Read_OtherMemberOfTheSameWorkspace_CannotReadOrChangeTheHistory()
    {
        await using var database = await CreateSeededAsync();
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a, _otherA);

            Assert.Equal([_otherConversationA], await db.Set<WorkspaceConversation>().Select(c => c.Id).ToListAsync());
            Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
            Assert.Equal(0, await db.Database.ExecuteSqlAsync(
                $"""UPDATE auth."WorkspaceConversations" SET "TurnCount" = 9 WHERE "Id" = {_conversationA}"""));
            Assert.Equal(0, await db.Database.ExecuteSqlAsync(
                $"""DELETE FROM auth."WorkspaceConversations" WHERE "Id" = {_conversationA}"""));
            db.Add(new WorkspaceExchange
            {
                TenantId = _a,
                MembershipId = _memberA,
                ConversationId = _conversationA,
                Sequence = 3,
                EncryptedTurn = "sealed"
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await SaveErrorAsync(db));
            db.ChangeTracker.Clear();
            // An exchange claiming the caller's membership cannot attach to someone else's conversation.
            db.Add(new WorkspaceExchange
            {
                TenantId = _a,
                MembershipId = _otherA,
                ConversationId = _conversationA,
                Sequence = 3,
                EncryptedTurn = "sealed"
            });
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, await SaveErrorAsync(db));
        }

        var state = await StateAsync(database);
        Assert.Equal(2, state.Conversations[_conversationA].TurnCount);
        Assert.Equal(2, state.Exchanges.Count(e => e.ConversationId == _conversationA));
    }

    [PostgresFact]
    public async Task Write_BoundMembership_CreatesAdvancesAndDeletes_WithExchangesCascading()
    {
        await using var database = await CreateSeededAsync();
        var created = Guid.NewGuid();
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a, _memberA);
            db.Add(Conversation(_a, _memberA, slot: 1, id: created));
            db.Add(new WorkspaceExchange { TenantId = _a, MembershipId = _memberA, ConversationId = created, Sequence = 1, EncryptedTurn = "sealed" });
            await db.SaveChangesAsync();

            var conversation = await db.Set<WorkspaceConversation>().SingleAsync(c => c.Id == created);
            var revision = Guid.NewGuid();
            conversation.TurnCount = 1;
            conversation.Revision = revision;
            conversation.EncryptedMetadata = "renamed";
            await db.SaveChangesAsync();

            db.Remove(await db.Set<WorkspaceConversation>().SingleAsync(c => c.Id == _conversationA));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var state = await StateAsync(database);
        Assert.Equal((1, "renamed"), (state.Conversations[created].TurnCount, state.Conversations[created].EncryptedMetadata));
        Assert.False(state.Conversations.ContainsKey(_conversationA));
        Assert.DoesNotContain(state.Exchanges, e => e.ConversationId == _conversationA);
        Assert.Single(state.Exchanges, e => e.ConversationId == created);
        Assert.True(state.Conversations.ContainsKey(_otherConversationA));
    }

    [PostgresFact]
    public async Task Write_StaleRevision_FailsTheOptimisticCheck()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _a, _memberA);
        var conversation = await db.Set<WorkspaceConversation>().SingleAsync(c => c.Id == _conversationA);
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE auth."WorkspaceConversations" SET "Revision" = {Guid.NewGuid()} WHERE "Id" = {_conversationA}""");

        conversation.TurnCount = 3;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_MovingAConversationToAnotherMembershipOrWorkspace_IsRefused(bool otherWorkspace)
    {
        await using var database = await CreateSeededAsync();
        var empty = Guid.NewGuid();
        await SeedAsync(database, Conversation(_a, _memberA, slot: 7, id: empty));
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a, _memberA);
            var move = otherWorkspace
                ? db.Database.ExecuteSqlAsync($"""
                    UPDATE auth."WorkspaceConversations" SET "TenantId" = {_b}, "MembershipId" = {_memberB} WHERE "Id" = {empty}
                    """)
                : db.Database.ExecuteSqlAsync(
                    $"""UPDATE auth."WorkspaceConversations" SET "MembershipId" = {_otherA} WHERE "Id" = {empty}""");

            var error = await Assert.ThrowsAsync<PostgresException>(() => move);

            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }

        Assert.Equal(_memberA, (await StateAsync(database)).Conversations[empty].MembershipId);
    }

    [PostgresFact]
    public async Task Write_Exchanges_AreAppendOnlyForTheRuntime()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);

        foreach (var statement in new[]
                 {
                     """UPDATE auth."WorkspaceExchanges" SET "EncryptedTurn" = 'changed'""",
                     """DELETE FROM auth."WorkspaceExchanges" """
                 })
        {
            await using var transaction = await BindAsync(db, _a, _memberA);
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(statement));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }

        Assert.Equal(2, (await StateAsync(database)).Exchanges.Count(e => e.ConversationId == _conversationA));
    }

    [PostgresFact]
    public async Task Write_ExchangesWithUpdateAndDeleteGranted_StillChangeNothing()
    {
        await using var database = await CreateSeededAsync();
        await AdminExecuteAsync(database, $"""GRANT UPDATE, DELETE ON auth."WorkspaceExchanges" TO {database.RuntimeRole}""");
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a, _memberA);

            Assert.Equal(0, await db.Database.ExecuteSqlRawAsync("""UPDATE auth."WorkspaceExchanges" SET "EncryptedTurn" = 'changed'"""));
            Assert.Equal(0, await db.Database.ExecuteSqlRawAsync("""DELETE FROM auth."WorkspaceExchanges" """));
            await transaction.CommitAsync();
        }

        Assert.Equal(["one", "two"], (await StateAsync(database)).Exchanges
            .Where(e => e.ConversationId == _conversationA).OrderBy(e => e.Sequence).Select(e => e.EncryptedTurn));
    }

    [PostgresTheory]
    [InlineData("x")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(" ")]
    public async Task Read_MalformedOrEmptyMembershipSetting_SeesNothing_WithoutError(string value)
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
        await db.Database.ExecuteSqlAsync($"SELECT set_config('app.history_membership_id', {value}, true)");

        Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
    }

    [PostgresFact]
    public async Task Write_SlotTakenInTheSameMembership_IsUniqueViolation_WhileAnotherMembershipMayUseIt()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using (var transaction = await BindAsync(db, _a, _memberA))
        {
            db.Add(Conversation(_a, _memberA, slot: 0));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, await SaveErrorAsync(db));
        }
        db.ChangeTracker.Clear();

        await using (var transaction = await BindAsync(db, _a, _otherA))
        {
            db.Add(Conversation(_a, _otherA, slot: 1));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
    }

    [PostgresFact]
    public async Task Write_SameConversationIdInAnotherWorkspace_IsAllowed()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _b, _memberB);

        db.Add(Conversation(_b, _memberB, slot: 1, id: _conversationA));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        Assert.Equal(2, (await StateAsync(database)).All.Count(c => c.Id == _conversationA));
    }

    [PostgresTheory]
    [InlineData("TenantId")]
    [InlineData("Id")]
    [InlineData("MembershipId")]
    [InlineData("Revision")]
    public async Task Schema_EmptyIds_AreRejected(string column)
    {
        await using var database = await CreateSeededAsync();
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO auth."WorkspaceConversations" ("TenantId", "Id", "MembershipId", "Slot", "EncryptedMetadata", "UpdatedAt", "TurnCount", "Revision")
            VALUES (@tenant, @id, @membership, 9, 'sealed', now(), 0, @revision)
            """, connection);
        command.Parameters.AddWithValue("tenant", column == "TenantId" ? Guid.Empty : _a);
        command.Parameters.AddWithValue("id", column == "Id" ? Guid.Empty : Guid.NewGuid());
        command.Parameters.AddWithValue("membership", column == "MembershipId" ? Guid.Empty : _memberA);
        command.Parameters.AddWithValue("revision", column == "Revision" ? Guid.Empty : Guid.NewGuid());

        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [PostgresFact]
    public async Task Bind_RefusesEmptyIdsUnboundWorkspacesAndSecondScopes()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            // No workspace bound yet.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryMembershipAsync(db, Authority(_a, _memberA), CancellationToken.None));
        }

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryMembershipAsync(db, Authority(_a, Guid.Empty), CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryMembershipAsync(db, Authority(_b, _memberB), CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryMembershipAsync(db, Authority(_a, _otherA), CancellationToken.None));
            await DirectoryTransaction.BindHistoryMembershipAsync(db, Authority(_a, _memberA), CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryMembershipAsync(db, Authority(_a, _otherA), CancellationToken.None));
            Assert.Equal([_conversationA], await db.Set<WorkspaceConversation>().Select(c => c.Id).ToListAsync());
        }

        // The binding is transaction-local: the next transaction on the same connection starts without it.
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        }
    }

    [PostgresFact]
    public async Task Bind_SessionLevelHistoryValueOnTheConnection_IsRefusedBeforeAnyScope()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlAsync(
            $"SELECT set_config('app.history_membership_id', {_memberA.ToString("D")}, false)");

        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None));
    }

    [PostgresFact]
    public async Task Cascade_RemovingAMembershipInTheWorkspace_RemovesOnlyItsHistory_AndRejoiningStartsEmpty()
    {
        await using var database = await CreateSeededAsync();
        await using (var db = Runtime(database))
        {
            // An owner's removal: the workspace is bound, the removed member's history is not.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            Assert.Equal(1, await db.Set<WorkspaceMembership>().Where(m => m.Id == _memberA).ExecuteDeleteAsync());
            await transaction.CommitAsync();
        }

        var state = await StateAsync(database);
        Assert.Equal(new[] { _conversationB, _otherConversationA }.Order(), state.All.Select(c => c.Id).Order());
        Assert.Empty(state.Exchanges);
        Assert.True(state.LegacyPreserved);

        var rejoined = Guid.NewGuid();
        await SeedAsync(database, new WorkspaceMembership { TenantId = _a, Id = rejoined, UserId = _user });
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a, rejoined);
            Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
            db.Add(Conversation(_a, rejoined, slot: 0));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        await using (var db = Runtime(database))
        {
            // The removed membership's ID no longer opens anything.
            await using var transaction = await BindAsync(db, _a, _memberA);
            Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        }
    }

    [PostgresFact]
    public async Task Cascade_AccountDeletionRemovingItsMemberships_RemovesTheirHistory()
    {
        await using var database = await CreateSeededAsync();
        await using (var db = Runtime(database))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await DirectoryTransaction.BindDeletionAsync(db, _user, CancellationToken.None);
            Assert.Equal(2, await db.Set<WorkspaceMembership>().Where(m => m.UserId == _user).ExecuteDeleteAsync());
            await transaction.CommitAsync();
        }

        var state = await StateAsync(database);
        Assert.Equal([_otherConversationA], state.All.Select(c => c.Id).ToArray());
        Assert.Empty(state.Exchanges);
        Assert.True(state.LegacyPreserved);
    }

    [PostgresFact]
    public async Task Artifact_Reapplied_IsIdempotent_AndStillVerifies()
    {
        await using var database = await CreateSeededAsync();
        var before = await PoliciesAsync(database);

        await WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole);
        await WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole);

        Assert.Equal(before, await PoliciesAsync(database));
        Assert.Equal(
            "WorkspaceConversations:history_delete:d,WorkspaceConversations:history_insert:a,WorkspaceConversations:history_purge:d,"
            + "WorkspaceConversations:history_read:r,WorkspaceConversations:history_update:w,WorkspaceExchanges:history_insert:a,WorkspaceExchanges:history_read:r",
            before);
        await WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database);
    }

    [PostgresFact]
    public async Task Artifact_RunByAnotherRole_IsRefused()
    {
        await using var database = await CreateSeededAsync();

        // The superuser login is not the owner.
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, role: null));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [PostgresTheory]
    [InlineData("""CREATE POLICY drift ON auth."WorkspaceExchanges" AS RESTRICTIVE FOR SELECT USING (false)""")]
    [InlineData("""CREATE POLICY drift ON auth."WorkspaceConversations" AS RESTRICTIVE FOR ALL USING ("Slot" < 10)""")]
    [InlineData("""CREATE POLICY drift ON auth."WorkspaceConversations" FOR SELECT USING (true)""")]
    [InlineData("""
        DROP POLICY history_read ON auth."WorkspaceExchanges";
        CREATE POLICY history_read ON auth."WorkspaceExchanges" FOR SELECT USING (true);
        """)]
    [InlineData("""COMMENT ON POLICY history_update ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v0'""")]
    public async Task Artifact_UnmanagedRestrictiveOrChangedPolicy_FailsVerification_AndIsNeverReplaced(string drift)
    {
        await using var database = await CreateSeededAsync();
        await AdminExecuteAsync(database, $"SET ROLE {database.OwnerRole}; {drift}");
        var drifted = await PoliciesAsync(database);

        Assert.Equal(PostgresErrorCodes.RaiseException,
            (await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database))).SqlState);
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, error.SqlState);
        Assert.Equal(drifted, await PoliciesAsync(database));
    }

    [PostgresFact]
    public async Task Artifact_ManagedPolicyWithChangedExpressionButValidMarker_FailsVerification_AndIsRepaired()
    {
        await using var database = await CreateSeededAsync();
        // A tenant-only read would expose every member's history; the marker alone must not satisfy the verifier.
        await AdminExecuteAsync(database, $"""
            SET ROLE {database.OwnerRole};
            DROP POLICY history_read ON auth."WorkspaceConversations";
            CREATE POLICY history_read ON auth."WorkspaceConversations" FOR SELECT
                USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                              AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                         THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);
            COMMENT ON POLICY history_read ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
            """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database));
        Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
        Assert.Contains("history_read", error.MessageText, StringComparison.Ordinal);

        await WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole);
        await WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database);
        await using var db = Runtime(database);
        await using var transaction = await BindAsync(db, _a, _otherA);
        Assert.Equal([_otherConversationA], await db.Set<WorkspaceConversation>().Select(c => c.Id).ToListAsync());
    }

    [PostgresTheory]
    [InlineData("""GRANT UPDATE ON auth."WorkspaceExchanges" TO {0}""")]
    [InlineData("""GRANT TRUNCATE ON auth."WorkspaceConversations" TO {0}""")]
    [InlineData("""REVOKE DELETE ON auth."WorkspaceConversations" FROM {0}""")]
    [InlineData("""GRANT SELECT ON auth."WorkspaceExchanges" TO PUBLIC""")]
    [InlineData("""ALTER TABLE auth."WorkspaceExchanges" NO FORCE ROW LEVEL SECURITY""")]
    [InlineData("""DROP INDEX auth."IX_WorkspaceConversations_TenantId_MembershipId_Slot" """)]
    [InlineData("""DROP INDEX auth."IX_WorkspaceConversations_UpdatedAt" """)]
    public async Task Verify_GrantRowSecurityOrSafeguardDrift_Fails(string drift)
    {
        await using var database = await CreateSeededAsync();
        await AdminExecuteAsync(database, drift.Replace("{0}", database.RuntimeRole, StringComparison.Ordinal));

        Assert.Equal(PostgresErrorCodes.RaiseException,
            (await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database))).SqlState);
    }

    [PostgresTheory]
    [InlineData("app.history_membership_id")]
    [InlineData("app.history_purge_days")]
    public async Task Verify_ConnectionCarryingAHistoryScope_Fails(string setting)
    {
        await using var database = await CreateSeededAsync();
        var value = setting == PurgeSetting ? "30" : _memberA.ToString("D");

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(
            database, $"SELECT set_config('{setting}', '{value}', false)"));

        Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
    }

    [PostgresFact]
    public async Task Purge_DormantHistory_IsDeletedInEveryWorkspace_WithExchanges_WhateverTheMembershipState()
    {
        await using var database = await CreateSeededAsync();
        // B is suspended with its member, so no member route could reach that history any more.
        await AdminExecuteAsync(database, $"""
            UPDATE auth."WorkspaceMemberships" SET "Suspended" = true WHERE "Id" = '{_memberB:D}';
            UPDATE auth."Workspaces" SET "Status" = 'Suspended' WHERE "Id" = '{_b:D}';
            """);
        await DormantAsync(database, _conversationA, _conversationB);

        int deleted;
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindPurgeAsync(db, 30);
            deleted = await db.Database.ExecuteSqlRawAsync(PurgeStatement);
            await transaction.CommitAsync();
        }

        Assert.Equal(2, deleted);
        var state = await StateAsync(database);
        Assert.Equal([_otherConversationA], state.All.Select(c => c.Id).ToArray());
        Assert.Empty(state.Exchanges);
        Assert.True(state.LegacyPreserved);
    }

    [PostgresTheory]
    [InlineData(1, 2)]
    [InlineData(10, 1)]
    [InlineData(365, 0)]
    public async Task Purge_RetentionDays_AreMeasuredInWholeDaysAgainstTheDatabaseClock(int retentionDays, int expected)
    {
        await using var database = await CreateSeededAsync();
        // Well clear of every cutoff: 2 hours, 5 days and 20 days old.
        await AdminExecuteAsync(database, $"""
            UPDATE auth."WorkspaceConversations" SET "UpdatedAt" = now() - interval '2 hours';
            UPDATE auth."WorkspaceConversations" SET "UpdatedAt" = now() - interval '5 days' WHERE "Id" = '{_otherConversationA:D}';
            UPDATE auth."WorkspaceConversations" SET "UpdatedAt" = now() - interval '20 days' WHERE "Id" = '{_conversationB:D}';
            """);
        await using var db = Runtime(database);
        await using var transaction = await BindPurgeAsync(db, retentionDays);

        Assert.Equal(expected, await db.Database.ExecuteSqlRawAsync(PurgeStatement));
    }

    [PostgresTheory]
    [InlineData("""DELETE FROM auth."WorkspaceConversations" WHERE "TenantId" IS NOT NULL""")]
    [InlineData("""DELETE FROM auth."WorkspaceConversations" WHERE "UpdatedAt" < now()""")]
    [InlineData("""DELETE FROM auth."WorkspaceConversations" RETURNING "Id" """)]
    public async Task Purge_DeleteReadingAColumn_DeletesNothing(string statement)
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindPurgeAsync(db, 30);

            // Reading a column needs SELECT, and the purge has none, so no row can be singled out or returned.
            Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(statement));
            await transaction.CommitAsync();
        }

        Assert.Equal(3, (await StateAsync(database)).All.Count);
    }

    [PostgresFact]
    public async Task Purge_ReturningOnlyAConstant_DeletesTheDormantRows_AndReturnsNoColumn()
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _conversationB);
        await using var db = Runtime(database);
        await using var transaction = await BindPurgeAsync(db, 30);

        // Reading no column needs no SELECT: the caller learns the count it would learn from the bare statement.
        Assert.Equal([1, 1], await db.Database.SqlQueryRaw<int>(
            """DELETE FROM auth."WorkspaceConversations" RETURNING 1 AS "Value" """).ToListAsync());
    }

    [PostgresFact]
    public async Task Purge_ReadsUpdatesAndInsertsNothing()
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);
        await using var db = Runtime(database);
        await using var transaction = await BindPurgeAsync(db, 30);

        Assert.Empty(await db.Set<WorkspaceConversation>().ToListAsync());
        Assert.Empty(await db.Set<WorkspaceExchange>().ToListAsync());
        // No directory selector is bound, so no other workspace table opens either.
        foreach (var table in WorkspaceDirectorySchema.Tables)
        {
            // A fixed table name from the schema list, not input.
            var count = $"""SELECT count(*)::int AS "Value" FROM auth."{table}" """;
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(count).SingleAsync());
        }

        Assert.Equal(0, await db.Database.ExecuteSqlRawAsync("""UPDATE auth."WorkspaceConversations" SET "TurnCount" = 9"""));
        db.Add(Conversation(_a, _memberA, slot: 5));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, await SaveErrorAsync(db));
    }

    [PostgresTheory]
    [InlineData("app.account_id")]
    [InlineData("app.tenant_id")]
    [InlineData("app.platform_directory")]
    [InlineData("app.owner_offer")]
    [InlineData("app.invitation_owner")]
    [InlineData("app.invitation")]
    [InlineData("app.history_membership_id")]
    [InlineData("app.directory_transaction")]
    [InlineData("app.support_grant")]
    public async Task Purge_AnotherSelectorAlongside_DeletesNothing(string selector)
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindPurgeAsync(db, 30);
            // A value matching no row keeps every member policy closed, so only the purge policy could match.
            await db.Database.ExecuteSqlAsync($"SELECT set_config({selector}, {Guid.NewGuid().ToString("D")}, true)");

            Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(PurgeStatement));
            await transaction.CommitAsync();
        }

        Assert.Equal(3, (await StateAsync(database)).All.Count);
    }

    [PostgresTheory]
    [InlineData("0")]
    [InlineData("366")]
    [InlineData("-1")]
    [InlineData("030")]
    [InlineData("30 ")]
    [InlineData("1e2")]
    [InlineData("x")]
    [InlineData("")]
    [InlineData("99999999999")]
    public async Task Purge_MalformedOrOutOfRangeDays_DeleteNothing_WithoutError(string days)
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);
        await using var db = Runtime(database);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT set_config({PurgeSetting}, {days}, true)");

        Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(PurgeStatement));
    }

    [PostgresTheory]
    [InlineData("30")]
    [InlineData("x")]
    public async Task Purge_ValueBesideABoundMembership_LeavesOnlyThatMembersOwnDelete(string days)
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);
        await using (var db = Runtime(database))
        {
            await using var transaction = await BindAsync(db, _a, _memberA);
            await db.Database.ExecuteSqlAsync($"SELECT set_config({PurgeSetting}, {days}, true)");

            // The member's own delete keeps working, and the purge value widens nothing.
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(PurgeStatement));
            await transaction.CommitAsync();
        }

        Assert.Equal(new[] { _conversationB, _otherConversationA }.Order(),
            (await StateAsync(database)).All.Select(c => c.Id).Order());
    }

    [PostgresFact]
    public async Task Purge_ConversationRenewedWhileThePurgeWaits_IsKept()
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _conversationB);
        await using var renewal = new NpgsqlConnection(database.AdminConnectionString);
        await renewal.OpenAsync();
        await using var renewing = await renewal.BeginTransactionAsync();
        await using (var touch = new NpgsqlCommand(
            $"""UPDATE auth."WorkspaceConversations" SET "UpdatedAt" = now() WHERE "Id" = '{_conversationA:D}'""",
            renewal, renewing))
        {
            await touch.ExecuteNonQueryAsync();
        }

        await using var db = Runtime(database);
        await using var transaction = await BindPurgeAsync(db, 30);
        var purge = db.Database.ExecuteSqlRawAsync(PurgeStatement);
        await WaitForLockWaitAsync(database);
        await renewing.CommitAsync();

        // READ COMMITTED rechecks the renewed row against the policy and keeps it.
        Assert.Equal(1, await purge);
        await transaction.CommitAsync();
        Assert.Equal(new[] { _conversationA, _otherConversationA }.Order(),
            (await StateAsync(database)).All.Select(c => c.Id).Order());
    }

    [PostgresFact]
    public async Task BindPurge_RefusesMissingTransactionsOutOfRangeDaysAndAnyOtherScope()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(db, 0, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(db, 366, CancellationToken.None));
        }

        // A workspace scope, an existing purge and a purge followed by a workspace are all refused.
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
        }

        await using (var transaction = await BindPurgeAsync(db, 30))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None));
        }
    }

    [PostgresTheory]
    [InlineData("app.history_purge_days", "30")]
    [InlineData("app.support_grant", "granted")]
    public async Task BindPurge_SessionLevelValueOnTheConnection_IsRefused(string setting, string value)
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);
        await using var db = Runtime(database);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT set_config({setting}, {value}, false)");
        await using var transaction = await db.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
        if (setting == PurgeSetting)
        {
            // Every other scope refuses a leftover purge too.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindWorkspaceAsync(db, _a, CancellationToken.None));
        }
    }

    [PostgresFact]
    public async Task BindPurge_ConnectionWithoutRowSecurity_IsRefused_SoTheBareDeleteNeverRuns()
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _otherConversationA, _conversationB);

        // The superuser bypasses row security, where the purge statement would delete every conversation.
        await using (var admin = Admin(database))
        {
            await using var transaction = await admin.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(admin, 30, CancellationToken.None));
        }

        // A runtime login still has active row security after NO FORCE, but the schema is no longer trusted.
        await AdminExecuteAsync(database, """ALTER TABLE auth."WorkspaceConversations" NO FORCE ROW LEVEL SECURITY""");
        await using (var db = Runtime(database))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
        }

        // A runtime login on tables that never received the row security artifact.
        await using (var unsecured = await WorkspaceDirectorySchema.CreateUnsecuredDatabaseAsync())
        await using (var db = Runtime(unsecured))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
        }

        Assert.Equal(3, (await StateAsync(database)).All.Count);
    }

    [PostgresFact]
    public async Task Job_PurgesDormantWorkspaceAndLegacyHistory_WhileHistoryIsDisabled()
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _conversationB);
        await using (var admin = Admin(database))
        {
            await admin.Set<AssistantConversation>().Where(c => c.Id == _legacy)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.UpdatedAt, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.System);

        await using (var db = Runtime(database))
        {
            var job = new AssistantHistoryCleanupJob(db, tenant,
                Options.Create(new AssistantHistoryOptions { Enabled = false, RetentionDays = 30 }),
                TimeProvider.System);
            await job.ExecuteAsync();
        }

        var state = await StateAsync(database);
        Assert.Equal([_otherConversationA], state.All.Select(c => c.Id).ToArray());
        Assert.Empty(state.Exchanges);
        Assert.False(state.LegacyPreserved);
    }

    [PostgresFact]
    public async Task Job_ChangedPurgePolicy_IsRefusedBeforeDeleting_AndCleansUpOnceRepaired()
    {
        await using var database = await CreateSeededAsync();
        await DormantAsync(database, _conversationA, _conversationB);
        await using (var admin = Admin(database))
        {
            await admin.Set<AssistantConversation>().Where(c => c.Id == _legacy)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.UpdatedAt, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        // A managed-looking purge that ignores the age and every other selector: under row security alone, the bare
        // DELETE would also remove the recent conversation of the second account.
        await AdminExecuteAsync(database, $"""
            SET ROLE {database.OwnerRole};
            DROP POLICY history_purge ON auth."WorkspaceConversations";
            CREATE POLICY history_purge ON auth."WorkspaceConversations" FOR DELETE
                USING (NULLIF(pg_catalog.current_setting('app.history_purge_days', true), '') IS NOT NULL);
            COMMENT ON POLICY history_purge ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
            """);
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.System);
        var options = Options.Create(new AssistantHistoryOptions { Enabled = true, RetentionDays = 30 });

        await using (var db = Runtime(database))
        {
            // The caller's transaction survives the refusal, with nothing bound.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var bind = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None));
                Assert.Contains("history_purge", Assert.IsType<PostgresException>(bind.InnerException).MessageText,
                    StringComparison.Ordinal);
                Assert.Equal("", await db.Database.SqlQuery<string>(
                    $"""SELECT coalesce(current_setting({PurgeSetting}, true), '') AS "Value" """).SingleAsync());
            }

            var refused = await Assert.ThrowsAsync<InvalidOperationException>(
                new AssistantHistoryCleanupJob(db, tenant, options, TimeProvider.System).ExecuteAsync);
            Assert.Contains("history_purge", Assert.IsType<PostgresException>(refused.InnerException).MessageText,
                StringComparison.Ordinal);
        }

        var state = await StateAsync(database);
        Assert.Equal(3, state.All.Count);
        Assert.Equal(2, state.Exchanges.Count);
        // Legacy history does not depend on the workspace policies: its retention ran and committed before the refusal.
        Assert.False(state.LegacyPreserved);

        await WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole);
        await using (var db = Runtime(database))
        {
            await new AssistantHistoryCleanupJob(db, tenant, options, TimeProvider.System).ExecuteAsync();
        }

        state = await StateAsync(database);
        Assert.Equal([_otherConversationA], state.All.Select(c => c.Id).ToArray());
        Assert.Empty(state.Exchanges);
    }

    [PostgresFact]
    public async Task BindPurge_VerifiesUnderTheHeldLock_AndLeavesTheCallersSettingsAndWriteMode()
    {
        await using var database = await CreateSeededAsync();
        await using var db = Runtime(database);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var before = await SessionSettingsAsync(db);

        await DirectoryTransaction.BindHistoryPurgeAsync(db, 30, CancellationToken.None);

        // The checks' read-only mode, search path and lock timeout ended with their savepoint.
        Assert.Equal(before, await SessionSettingsAsync(db));
        Assert.EndsWith("|off", before, StringComparison.Ordinal);
        Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(PurgeStatement));

        // The verified policies cannot change until the purge commits.
        await using var owner = new NpgsqlConnection(database.AdminConnectionString);
        await owner.OpenAsync();
        await using var drift = new NpgsqlCommand($"""
            SET lock_timeout = '200ms';
            SET ROLE {database.OwnerRole};
            DROP POLICY history_purge ON auth."WorkspaceConversations";
            """, owner);
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => drift.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
    }

    private static Task<string> SessionSettingsAsync(MyProjectDbContext db) =>
        db.Database.SqlQuery<string>($"""
            SELECT current_setting('search_path') || '|' || current_setting('lock_timeout') || '|'
                || current_setting('transaction_read_only') AS "Value"
            """).SingleAsync();

    [PostgresFact]
    public async Task Artifact_AppliedOverVersion1_AddsThePurgeAndVerifies()
    {
        await using var database = await CreateSeededAsync();
        // The version 1 state: the same member policies under the old marker, without the purge.
        await AdminExecuteAsync(database, $"""
            SET ROLE {database.OwnerRole};
            DROP POLICY history_purge ON auth."WorkspaceConversations";
            COMMENT ON POLICY history_read ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v1';
            COMMENT ON POLICY history_insert ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v1';
            COMMENT ON POLICY history_update ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v1';
            COMMENT ON POLICY history_delete ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v1';
            COMMENT ON POLICY history_read ON auth."WorkspaceExchanges" IS 'workspace-assistant-history-row-security v1';
            COMMENT ON POLICY history_insert ON auth."WorkspaceExchanges" IS 'workspace-assistant-history-row-security v1';
            """);
        Assert.Equal(PostgresErrorCodes.RaiseException,
            (await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database))).SqlState);

        await WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole);

        await WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database);
        Assert.Contains("WorkspaceConversations:history_purge:d", await PoliciesAsync(database), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Artifact_ManagedPurgeWithChangedExpression_FailsVerification_AndIsRepaired()
    {
        await using var database = await CreateSeededAsync();
        // A purge ignoring the other selectors and the age would delete any history on demand.
        await AdminExecuteAsync(database, $"""
            SET ROLE {database.OwnerRole};
            DROP POLICY history_purge ON auth."WorkspaceConversations";
            CREATE POLICY history_purge ON auth."WorkspaceConversations" FOR DELETE
                USING (NULLIF(pg_catalog.current_setting('app.history_purge_days', true), '') IS NOT NULL);
            COMMENT ON POLICY history_purge ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
            """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database));
        Assert.Contains("history_purge", error.MessageText, StringComparison.Ordinal);

        await WorkspaceDirectorySchema.ApplyHistoryRowSecurityAsync(database, database.OwnerRole);
        await WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database);
    }

    private const string PurgeSetting = "app.history_purge_days";

    // The only statement the purge policy serves: no WHERE and no RETURNING.
    private const string PurgeStatement = """DELETE FROM auth."WorkspaceConversations" """;

    private static async Task<IDbContextTransaction> BindPurgeAsync(MyProjectDbContext db, int retentionDays)
    {
        var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindHistoryPurgeAsync(db, retentionDays, CancellationToken.None);
        return transaction;
    }

    // Long past every retention; the other conversations stay at the seeded, recent time.
    private static Task DormantAsync(PostgresRestrictedRoleDatabase database, params Guid[] ids) =>
        AdminExecuteAsync(database, $"""
            UPDATE auth."WorkspaceConversations" SET "UpdatedAt" = now();
            UPDATE auth."WorkspaceConversations" SET "UpdatedAt" = '2000-01-01T00:00:00Z'
            WHERE "Id" IN ({string.Join(", ", ids.Select(id => $"'{id:D}'"))});
            """);

    private static async Task WaitForLockWaitAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var probe = new NpgsqlConnection(database.AdminConnectionString);
        await probe.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND usename = @runtime AND wait_event_type = 'Lock'
            """, probe);
        command.Parameters.AddWithValue("runtime", database.RuntimeRole);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if ((long)(await command.ExecuteScalarAsync() ?? 0L) >= 1)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("Expected the purge to wait on the renewed row.");
    }

    /// <summary>
    /// Workspace A: the account's conversation with two exchanges at slot 0 and the second account's at slot 0.
    /// Workspace B: the account's conversation at slot 0 without exchanges. A legacy conversation of the account.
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
                new Workspace { Id = _b, Name = "B", Status = WorkspaceStatus.Active });
            await db.SaveChangesAsync();
            db.AddRange(
                new WorkspaceMembership { TenantId = _a, Id = _memberA, UserId = _user },
                new WorkspaceMembership { TenantId = _a, Id = _otherA, UserId = _other, IsOwner = true },
                new WorkspaceMembership { TenantId = _b, Id = _memberB, UserId = _user },
                new AssistantConversation
                {
                    Id = _legacy,
                    UserId = _user,
                    Slot = 0,
                    EncryptedMetadata = "legacy",
                    UpdatedAt = Updated,
                    Revision = Guid.NewGuid()
                });
            await db.SaveChangesAsync();
            var conversation = Conversation(_a, _memberA, slot: 0, id: _conversationA);
            conversation.TurnCount = 2;
            db.AddRange(
                conversation,
                Conversation(_a, _otherA, slot: 0, id: _otherConversationA),
                Conversation(_b, _memberB, slot: 0, id: _conversationB));
            await db.SaveChangesAsync();
            db.AddRange(
                new WorkspaceExchange { TenantId = _a, MembershipId = _memberA, ConversationId = _conversationA, Sequence = 1, EncryptedTurn = "one" },
                new WorkspaceExchange { TenantId = _a, MembershipId = _memberA, ConversationId = _conversationA, Sequence = 2, EncryptedTurn = "two" });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static WorkspaceConversation Conversation(Guid tenantId, Guid membershipId, int slot, Guid? id = null) => new()
    {
        TenantId = tenantId,
        Id = id ?? Guid.NewGuid(),
        MembershipId = membershipId,
        Slot = slot,
        EncryptedMetadata = "sealed",
        UpdatedAt = Updated,
        Revision = Guid.NewGuid()
    };

    private static async Task SeedAsync(PostgresRestrictedRoleDatabase database, object entity)
    {
        await using var db = Admin(database);
        db.Add(entity);
        await db.SaveChangesAsync();
    }

    private static async Task<string?> SaveErrorAsync(MyProjectDbContext db)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        return Assert.IsType<PostgresException>(error.InnerException).SqlState;
    }

    private WorkspaceAuthority Authority(Guid tenantId, Guid membershipId) =>
        new(tenantId, "A", _user, membershipId, false, 0, FrozenSet<Guid>.Empty, FrozenSet<string>.Empty);

    // Probe the database policy independently, including deliberately mismatched and stale membership IDs.
    private static async Task<IDbContextTransaction> BindAsync(MyProjectDbContext db, Guid tenantId, Guid membershipId)
    {
        var transaction = await db.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, CancellationToken.None);
        await db.Database.ExecuteSqlAsync($"SELECT set_config('app.history_membership_id', {membershipId.ToString("D")}, true)");
        return transaction;
    }

    // The superuser connection bypasses row security, for seeding and for reading committed state.
    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
            { SearchPath = PostgresRestrictedRoleDatabase.Schema }.ConnectionString).Options);

    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database) =>
        Runtime(database.CreateRuntimeDataSource(builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema));

    private static MyProjectDbContext Runtime(NpgsqlDataSource runtime) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(runtime).Options);

    private static async Task AdminExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> PoliciesAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT string_agg(c.relname || ':' || p.polname || ':' || p.polcmd::text, ',' ORDER BY c.relname, p.polname)
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
            WHERE p.polrelid IN ('auth."WorkspaceConversations"'::regclass, 'auth."WorkspaceExchanges"'::regclass)
            """, connection);
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    private sealed record State(
        IReadOnlyList<WorkspaceConversation> All,
        Dictionary<Guid, WorkspaceConversation> Conversations,
        IReadOnlyList<WorkspaceExchange> Exchanges,
        bool LegacyPreserved);

    private async Task<State> StateAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var all = await db.Set<WorkspaceConversation>().AsNoTracking().ToListAsync();
        return new State(
            all,
            all.Where(c => c.TenantId == _a).ToDictionary(c => c.Id),
            await db.Set<WorkspaceExchange>().AsNoTracking().ToListAsync(),
            await db.Set<AssistantConversation>().AnyAsync(c => c.Id == _legacy && c.EncryptedMetadata == "legacy"));
    }
}
