using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Workspace history through <see cref="WorkspaceAssistantHistoryService"/> in a workspace scope, run by the restricted runtime
/// login under forced row security. The account holds the same membership ID in workspaces A and B, both with history
/// on; a second account is a member of A.
/// </summary>
public sealed class WorkspaceAssistantHistoryServicePostgresTests
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _otherSession = Guid.NewGuid();
    private readonly Guid _otherMember = Guid.NewGuid();
    private readonly Guid _role = Guid.NewGuid();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly AesGcmEncryptionService _encryption = new(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('h', 32) }), "assistant-history-encryption"u8);

    private static readonly AssistantAnswerOutput Answer = new("answer", "basic") { Provider = "Default" };

    [PostgresFact]
    public async Task Lifecycle_CreateAppendRenameAppend_KeepsTurnsAndRetention()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);

        var created = await service.CreateAsync(default);
        Assert.True(created.IsSuccess);
        var id = created.Value.Summary.Id;
        var first = await PrepareAsync(service, id);
        Assert.Empty(first.Turns);
        Assert.True((await service.AppendAsync(first, "  First   question ", Answer, default)).IsSuccess);

        var second = await PrepareAsync(service, id);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.True((await service.RenameAsync(id, "  Renamed ", default)).IsSuccess);
        // The rename kept the content revision, so the running question still appends.
        Assert.True((await service.AppendAsync(second, "Second", Answer, default)).IsSuccess);

        var read = await service.GetAsync(id, default);
        Assert.True(read.IsSuccess);
        Assert.Equal("Renamed", read.Value.Summary.Title);
        Assert.Equal(["  First   question ", "Second"], read.Value.Turns.Select(t => t.Question));
        Assert.Equal(("Default", "basic", false), (read.Value.Summary.Provider, read.Value.Summary.Model, read.Value.Summary.Personal));
        var list = await service.ListAsync(default);
        Assert.Equal(2, Assert.Single(list.Value.Conversations).TurnCount);

        await using var admin = Admin(database);
        var row = await admin.Set<WorkspaceConversation>().SingleAsync();
        Assert.Equal((_a, _member, 2), (row.TenantId, row.MembershipId, row.TurnCount));
        Assert.Equal(2, await admin.Set<WorkspaceExchange>().CountAsync(e => e.TenantId == _a && e.MembershipId == _member));
        Assert.DoesNotContain("question", row.EncryptedMetadata, StringComparison.OrdinalIgnoreCase);

        Assert.True((await service.DeleteAsync(id, default)).IsSuccess);
        Assert.False(await admin.Set<WorkspaceConversation>().AnyAsync());
        Assert.False(await admin.Set<WorkspaceExchange>().AnyAsync());
        Assert.False(await admin.Set<AssistantConversation>().AnyAsync());
    }

    [PostgresFact]
    public async Task MixedClients_LegacyPlatformSelectionKeepsThePinnedCredentialAfterSwitchChanges()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        await using var admin = Admin(database);
        var row = await admin.Set<AssistantSetting>().SingleAsync();
        var options = new AssistantOptions { Enabled = true, Model = "basic", ApiKey = "platform", EncryptionKey = new string('k', 32) };
        var revision = AssistantSettingsService.PlatformKeyRevision(row, options, "Default", options.Catalog()["Default"]);
        var funding = new AssistantFunding(AssistantFundingSource.Platform, revision);
        var first = await service.PrepareAsync(id, "Default", "basic", funding, null, default);
        Assert.True((await service.AppendAsync(first.Value, "One", Answer, default)).IsSuccess);
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.ConnectionRevision, Guid.NewGuid()));
        var second = await PrepareAsync(service, id);
        Assert.Equal(funding, second.Funding);
        Assert.True((await service.AppendAsync(second, "Two", Answer, default)).IsSuccess);
        Assert.Equal(revision, (await service.GetAsync(id, default)).Value.Summary.CredentialRevision);
    }

    [PostgresFact]
    public async Task Rename_DoesNotExtendRetention()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;

        _clock.Advance(TimeSpan.FromDays(29));
        Assert.True((await service.RenameAsync(id, "Kept", default)).IsSuccess);
        _clock.Advance(TimeSpan.FromDays(2));

        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await service.RenameAsync(id, "Late", default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await service.DeleteAsync(id, default)).ErrorType);
        Assert.Empty((await service.ListAsync(default)).Value.Conversations);
    }

    [PostgresFact]
    public async Task Create_AtCapacity_IsLimited_UntilExpiredRowsFreeTheirSlots()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        for (var i = 0; i < WorkspaceAssistantHistoryService.MaxConversations; i++)
        {
            Assert.True((await service.CreateAsync(default)).IsSuccess);
        }

        Assert.Equal(ErrorMessages.Assistant.HistoryLimit, (await service.CreateAsync(default)).Error);
        // Capacity is per membership: the other workspace still has every slot.
        Assert.True((await (await ServiceAsync(db, _b)).CreateAsync(default)).IsSuccess);

        _clock.Advance(TimeSpan.FromDays(31));
        Assert.True((await service.CreateAsync(default)).IsSuccess);
        await using var admin = Admin(database);
        Assert.Equal(1, await admin.Set<WorkspaceConversation>().CountAsync(c => c.TenantId == _a));
    }

    [PostgresFact]
    public async Task Append_AtTurnLimit_IsLimited()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        for (var i = 0; i < WorkspaceAssistantHistoryService.MaxTurns; i++)
        {
            Assert.True((await service.AppendAsync(await PrepareAsync(service, id), $"Q{i}", Answer, default)).IsSuccess);
        }

        var prepared = await service.PrepareAsync(id, "Default", "basic", false, default);
        Assert.Equal(ErrorMessages.Assistant.HistoryLimit, prepared.Error);
        var read = await service.GetAsync(id, default);
        Assert.Equal(WorkspaceAssistantHistoryService.MaxTurns, read.Value.Turns.Count);
    }

    [PostgresFact]
    public async Task Isolation_SameAccountAndIdsInAnotherWorkspace_OrAnotherMember_SeeNothing()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var a = await ServiceAsync(db, _a);
        var id = (await a.CreateAsync(default)).Value.Summary.Id;
        Assert.True((await a.AppendAsync(await PrepareAsync(a, id), "Private", Answer, default)).IsSuccess);

        var b = await ServiceAsync(db, _b);
        Assert.Empty((await b.ListAsync(default)).Value.Conversations);
        Assert.Equal(ErrorType.NotFound, (await b.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await b.DeleteAsync(id, default)).ErrorType);

        var other = await ServiceAsync(db, _a, _other, _otherSession);
        Assert.Empty((await other.ListAsync(default)).Value.Conversations);
        Assert.Equal(ErrorType.NotFound, (await other.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await other.RenameAsync(id, "Mine", default)).ErrorType);
        var context = await PrepareAsync(a, id);
        Assert.Equal(ErrorType.NotFound, (await other.AppendAsync(context, "Steal", Answer, default)).ErrorType);
        // The live grant chooses the workspace, so the context finds no conversation in B.
        Assert.Equal(ErrorType.Conflict, (await b.AppendAsync(context, "Move", Answer, default)).ErrorType);

        // A byte-for-byte copy into workspace B, under the same membership ID, still does not open there.
        await using var admin = Admin(database);
        var row = await admin.Set<WorkspaceConversation>().AsNoTracking().SingleAsync();
        var turn = await admin.Set<WorkspaceExchange>().AsNoTracking().SingleAsync();
        admin.Add(new WorkspaceConversation
        {
            TenantId = _b,
            Id = row.Id,
            MembershipId = _member,
            Slot = row.Slot,
            EncryptedMetadata = row.EncryptedMetadata,
            UpdatedAt = row.UpdatedAt,
            TurnCount = row.TurnCount,
            Revision = row.Revision
        });
        admin.Add(new WorkspaceExchange
        {
            TenantId = _b,
            MembershipId = _member,
            ConversationId = row.Id,
            Sequence = 1,
            EncryptedTurn = turn.EncryptedTurn
        });
        await admin.SaveChangesAsync();
        var copied = Assert.Single((await b.ListAsync(default)).Value.Conversations);
        Assert.Equal(string.Empty, copied.Title);
        Assert.Equal(ErrorType.NotFound, (await b.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await b.PrepareAsync(id, "Default", "basic", false, default)).ErrorType);
        Assert.True((await b.DeleteAsync(id, default)).IsSuccess);
        Assert.True((await a.GetAsync(id, default)).IsSuccess);
    }

    [PostgresFact]
    public async Task Tampering_ReplayedMetadata_DoesNotRollBackTurns()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        Assert.True((await service.AppendAsync(await PrepareAsync(service, id), "One", Answer, default)).IsSuccess);
        await using var admin = Admin(database);
        var afterOne = await admin.Set<WorkspaceConversation>().AsNoTracking().SingleAsync();
        Assert.True((await service.AppendAsync(await PrepareAsync(service, id), "Two", Answer, default)).IsSuccess);

        // An older metadata with its own revision cannot roll the conversation back to one turn.
        await admin.Set<WorkspaceConversation>().ExecuteUpdateAsync(s => s
            .SetProperty(x => x.EncryptedMetadata, afterOne.EncryptedMetadata).SetProperty(x => x.Revision, afterOne.Revision));
        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await service.PrepareAsync(id, "Default", "basic", false, default)).ErrorType);
        Assert.Equal(string.Empty, Assert.Single((await service.ListAsync(default)).Value.Conversations).Title);
        await admin.Set<WorkspaceConversation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.TurnCount, 1));
        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
    }

    [PostgresFact]
    public async Task Tampering_SwappedTurns_DoNotOpen()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        Assert.True((await service.AppendAsync(await PrepareAsync(service, id), "One", Answer, default)).IsSuccess);
        Assert.True((await service.AppendAsync(await PrepareAsync(service, id), "Two", Answer, default)).IsSuccess);
        await using var admin = Admin(database);
        var turns = await admin.Set<WorkspaceExchange>().AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        await admin.Database.ExecuteSqlAsync($"""
            UPDATE auth."WorkspaceExchanges" SET "EncryptedTurn" = CASE "Sequence" WHEN 1 THEN {turns[1].EncryptedTurn} ELSE {turns[0].EncryptedTurn} END
            """);

        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await service.PrepareAsync(id, "Default", "basic", false, default)).ErrorType);
    }

    [PostgresTheory]
    [InlineData("session")]
    [InlineData("membership")]
    [InlineData("permission")]
    [InlineData("policy")]
    [InlineData("deployment")]
    [InlineData("use")]
    public async Task Append_AfterRevocationSincePrepare_WritesNothing(string change)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        var context = await PrepareAsync(service, id);
        await using var admin = Admin(database);
        await RevokeAsync(admin, change);

        var appended = await service.AppendAsync(context, "Late", Answer, default);

        Assert.False(appended.IsSuccess);
        Assert.Equal(change == "permission" ? ErrorType.Forbidden : ErrorType.NotFound, appended.ErrorType);
        Assert.False(await admin.Set<WorkspaceExchange>().AnyAsync());
        Assert.Equal(0, (await admin.Set<WorkspaceConversation>().SingleAsync()).TurnCount);
        Assert.False((await service.ListAsync(default)).IsSuccess);
    }

    [PostgresFact]
    public async Task Append_CompetingWithTheSameContext_CommitsExactlyOnce()
    {
        await using var database = await SeedAsync();
        await using var setup = Runtime(database);
        var service = await ServiceAsync(setup, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        var context = await PrepareAsync(service, id);

        await using var first = Runtime(database);
        await using var second = Runtime(database);
        var results = await Task.WhenAll(
            (await ServiceAsync(first, _a)).AppendAsync(context, "Left", Answer, default),
            (await ServiceAsync(second, _a)).AppendAsync(context, "Right", Answer, default));

        Assert.Single(results, r => r.IsSuccess);
        Assert.Equal(ErrorType.Conflict, Assert.Single(results, r => !r.IsSuccess).ErrorType);
        Assert.Single((await service.GetAsync(id, default)).Value.Turns);
        // Retrying the delivered context afterwards is a conflict, never a duplicate turn.
        Assert.Equal(ErrorType.Conflict, (await service.AppendAsync(context, "Again", Answer, default)).ErrorType);
    }

    [PostgresFact]
    public async Task Destination_IsPinnedToProviderModelEndpointAndPayer()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        var platform = await PrepareAsync(service, id);
        var personal = (await service.PrepareAsync(id, "Default", "basic", true, default)).Value;
        Assert.True((await service.AppendAsync(platform, "Bound", Answer, default)).IsSuccess);

        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Default", "basic", true, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Team", "basic", false, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Default", "unknown", false, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Gone", "basic", false, default)).ErrorType);
        Assert.False((await service.AppendAsync(personal, "Payer", Answer, default)).IsSuccess);

        var moved = await ServiceAsync(db, _a, endpoint: "https://moved.example.invalid");
        Assert.Equal(ErrorType.Conflict, (await moved.PrepareAsync(id, "Default", "basic", false, default)).ErrorType);
        var next = await PrepareAsync(service, id);
        Assert.Equal(ErrorType.Conflict, (await moved.AppendAsync(next, "Moved", Answer, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict,
            (await service.AppendAsync(next, "Other", Answer with { Provider = "Cloud" }, default)).ErrorType);
        Assert.Single((await service.GetAsync(id, default)).Value.Turns);
    }

    [PostgresFact]
    public async Task Destination_WithoutTheMembersGrant_IsUnavailable()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var b = await ServiceAsync(db, _b);
        var id = (await b.CreateAsync(default)).Value.Summary.Id;

        // Workspace B grants neither personal keys nor premium models.
        Assert.Equal(ErrorType.NotFound, (await b.PrepareAsync(id, "Default", "basic", true, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await b.PrepareAsync(id, "Cloud", "premium", false, default)).ErrorType);
        Assert.True((await b.PrepareAsync(id, "Default", "basic", false, default)).IsSuccess);
    }

    [PostgresFact]
    public async Task Scope_HistoryGrantMissing_IsForbidden_AndPolicyOff_IsUnavailable()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        await RevokeAsync(admin, "permission");
        Assert.Equal(ErrorType.Forbidden, (await (await ServiceAsync(db, _a)).ListAsync(default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await (await ServiceAsync(db, _a)).CreateAsync(default)).ErrorType);
        await admin.Set<AssistantWorkspacePolicy>().Where(p => p.TenantId == _b)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.HistoryEnabled, false));
        Assert.Equal(ErrorType.NotFound, (await (await ServiceAsync(db, _b)).ListAsync(default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await (await ServiceAsync(db, _b)).CreateAsync(default)).ErrorType);
        Assert.False(await admin.Set<WorkspaceConversation>().AnyAsync());
    }

    [PostgresFact]
    public async Task Create_TransientFailureAfterPurge_RetriesWholeAttempt()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        Assert.True((await service.CreateAsync(default)).IsSuccess);
        _clock.Advance(TimeSpan.FromDays(31));
        var flaky = new FlakyEncryption(_encryption) { FailOnCall = 1 };

        var created = await (await ServiceAsync(db, _a, _user, _session, encryption: flaky)).CreateAsync(default);

        Assert.True(created.IsSuccess);
        Assert.Equal(2, flaky.Calls);
        await using var admin = Admin(database);
        var row = await admin.Set<WorkspaceConversation>().SingleAsync();
        Assert.Equal(created.Value.Summary.Id, row.Id);
        Assert.True((await service.GetAsync(row.Id, default)).IsSuccess);
    }

    [PostgresFact]
    public async Task Append_TransientFailureMidAttempt_RetriesWithFreshScope_AndAppendsOnce()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var service = await ServiceAsync(db, _a);
        var id = (await service.CreateAsync(default)).Value.Summary.Id;
        var context = await PrepareAsync(service, id);
        // The metadata seals first, then the turn: fail the turn seal, after the row lock and reads of the attempt.
        var flaky = new FlakyEncryption(_encryption) { FailOnCall = 2 };

        var appended = await (await ServiceAsync(db, _a, _user, _session, encryption: flaky))
            .AppendAsync(context, "Once", Answer, default);

        Assert.True(appended.IsSuccess);
        Assert.Equal(4, flaky.Calls);
        await using var admin = Admin(database);
        Assert.Equal(1, (await admin.Set<WorkspaceConversation>().SingleAsync()).TurnCount);
        Assert.Equal(1, await admin.Set<WorkspaceExchange>().CountAsync());
        Assert.Equal("Once", Assert.Single((await service.GetAsync(id, default)).Value.Turns).Question);
    }

    /// <summary>Fails one encryption with an exception the retrying execution strategy treats as transient.</summary>
    private sealed class FlakyEncryption(ISecretEncryptionService inner) : ISecretEncryptionService
    {
        public int FailOnCall { get; init; }
        public int Calls { get; private set; }

        public string Encrypt(string plaintext) =>
            ++Calls == FailOnCall ? throw new TimeoutException("Simulated transient failure.") : inner.Encrypt(plaintext);

        public string Decrypt(string ciphertext) => inner.Decrypt(ciphertext);
    }

    private async Task RevokeAsync(MyProjectDbContext admin, string change)
    {
        switch (change)
        {
            case "session":
                await admin.Set<UserSession>().Where(s => s.Id == _session)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, _clock.GetUtcNow().UtcDateTime));
                break;
            case "membership":
                await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a && m.Id == _member)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, true));
                break;
            case "permission":
                await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a
                    && p.Permission == AppPermissions.Assistant.History).ExecuteDeleteAsync();
                break;
            case "use":
                await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a
                    && p.Permission == AppPermissions.Assistant.Use).ExecuteDeleteAsync();
                break;
            case "policy":
                await admin.Set<AssistantWorkspacePolicy>().Where(p => p.TenantId == _a)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.HistoryEnabled, false));
                break;
            case "deployment":
                await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
                break;
        }
    }

    private static async Task<AssistantHistoryContext> PrepareAsync(IAssistantHistoryService service, Guid id)
    {
        var prepared = await service.PrepareAsync(id, "Default", "basic", false, default);
        Assert.True(prepared.IsSuccess, prepared.Error?.Code);
        return prepared.Value;
    }

    private Task<IAssistantHistoryService> ServiceAsync(MyProjectDbContext db, Guid tenantId, string? endpoint = null) =>
        ServiceAsync(db, tenantId, _user, _session, endpoint);

    private async Task<IAssistantHistoryService> ServiceAsync(MyProjectDbContext db, Guid tenantId, Guid userId,
        Guid sessionId, string? endpoint = null, ISecretEncryptionService? encryption = null)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.ForTenant(tenantId));
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(userId);
        // Global permissions are never consulted in a workspace.
        caller.HasPermission(Arg.Any<string>()).Returns(false);
        var admission = new WorkspaceAdmission();
        admission.Bind((await db.ReadWorkspaceAuthorityAsync(userId, tenant.Current))!);
        var context = new DefaultHttpContext();
        context.Features.Set(new ValidatedSession(userId, sessionId, HashHelper.Sha256("stamp")));
        var http = Substitute.For<IHttpContextAccessor>();
        http.HttpContext.Returns(context);
        var options = MsOptions.Create(new AssistantOptions
        {
            Enabled = true,
            AllowPersonalKeys = true,
            ApiKey = "platform",
            EncryptionKey = new string('k', 32),
            Model = "basic",
            BaseUrl = endpoint ?? new AssistantOptions().BaseUrl,
            Providers = new()
            {
                ["Team"] = new AssistantDestination { BaseUrl = "https://team.example.invalid", Models = ["basic"] },
                ["Cloud"] = new AssistantDestination
                { BaseUrl = "https://example.invalid", Models = ["premium"], PremiumModels = ["premium"] }
            }
        });
        var history = MsOptions.Create(new AssistantHistoryOptions { Enabled = true });
        var access = new WorkspaceAssistantAccess(db, tenant, admission, http, caller, _clock, options, history);
        return new WorkspaceAssistantHistoryService(db, access, history, options, encryption ?? _encryption, _clock);
    }

    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            var owner = Guid.NewGuid();
            db.AddRange(
                new ApplicationUser { Id = owner, UserName = "owner", EmailConfirmed = true, SecurityStamp = "stamp" },
                new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "stamp" },
                new ApplicationUser { Id = _other, UserName = "other", EmailConfirmed = true, SecurityStamp = "stamp" },
                new UserSession { Id = _session, UserId = _user, CreatedAt = now, ExpiresAt = now.AddDays(400), IsPersistent = true },
                new UserSession { Id = _otherSession, UserId = _other, CreatedAt = now, ExpiresAt = now.AddDays(400), IsPersistent = true },
                new AssistantSetting
                {
                    Id = AssistantSetting.SingletonId,
                    IsEnabled = true,
                    Revision = Guid.NewGuid(),
                    ConnectionRevision = Guid.NewGuid(),
                    UpdatedAt = now
                });
            db.Add(new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true });
            foreach (var id in new[] { _a, _b })
            {
                db.AddRange(new Workspace { Id = id, Name = "Team", Status = WorkspaceStatus.Active },
                    new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = owner, IsOwner = true },
                    new WorkspaceMembership { TenantId = id, Id = _member, UserId = _user },
                    new WorkspaceRole { TenantId = id, Id = _role, Rank = 5, Name = "Staff", NormalizedName = "STAFF" },
                    new WorkspaceRoleAssignment { TenantId = id, RoleId = _role, MembershipId = _member },
                    new WorkspaceRolePermission { TenantId = id, RoleId = _role, Permission = AppPermissions.Assistant.Use },
                    new WorkspaceRolePermission { TenantId = id, RoleId = _role, Permission = AppPermissions.Assistant.History },
                    new AssistantWorkspacePolicy
                    {
                        TenantId = id,
                        Revision = Guid.NewGuid(),
                        PersonalKeysEnabled = id == _a,
                        IsEnabled = true,
                        HistoryEnabled = true,
                        MemberLimit = 100,
                        WorkspaceLimit = 100
                    });
            }
            db.AddRange(
                new WorkspaceMembership { TenantId = _a, Id = _otherMember, UserId = _other },
                new WorkspaceRoleAssignment { TenantId = _a, RoleId = _role, MembershipId = _otherMember },
                new WorkspaceRolePermission { TenantId = _a, RoleId = _role, Permission = AppPermissions.Assistant.PersonalKeys });
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        { SearchPath = PostgresRestrictedRoleDatabase.Schema }.ConnectionString).Options);

    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.CreateRuntimeDataSource(
            builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema),
            o => o.EnableRetryOnFailure()).Options);
}
