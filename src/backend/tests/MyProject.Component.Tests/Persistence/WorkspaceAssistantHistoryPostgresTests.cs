using System.Collections.Frozen;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Models;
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
            "WorkspaceConversations:history_delete:d,WorkspaceConversations:history_insert:a,WorkspaceConversations:history_read:r,"
            + "WorkspaceConversations:history_update:w,WorkspaceExchanges:history_insert:a,WorkspaceExchanges:history_read:r",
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
            COMMENT ON POLICY history_read ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v1';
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
    public async Task Verify_GrantRowSecurityOrSafeguardDrift_Fails(string drift)
    {
        await using var database = await CreateSeededAsync();
        await AdminExecuteAsync(database, drift.Replace("{0}", database.RuntimeRole, StringComparison.Ordinal));

        Assert.Equal(PostgresErrorCodes.RaiseException,
            (await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(database))).SqlState);
    }

    [PostgresFact]
    public async Task Verify_ConnectionCarryingAHistoryScope_Fails()
    {
        await using var database = await CreateSeededAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => WorkspaceDirectorySchema.VerifyHistoryRuntimeAsync(
            database, $"SELECT set_config('app.history_membership_id', '{_memberA:D}', false)"));

        Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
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
