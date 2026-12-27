using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Features.Audit;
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
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Shared;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Persistence;

/// <summary>One account, identical local IDs, different grants. Only external provider I/O is simulated.</summary>
public sealed class WorkspaceAssistantPostgresTests : IDisposable
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _role = Guid.NewGuid();
    private readonly Guid _key = Guid.NewGuid();
    private readonly Guid _cloudKey = Guid.NewGuid();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly AesGcmEncryptionService _encryption = new(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('x', 32) }), "test-assistant"u8);

    private static readonly AssistantQuestionInput Question = new("Help", "en", null) { Provider = "Default", Model = "basic" };

    public void Dispose() => _cache.Dispose();

    [PostgresFact]
    public async Task Dispatch_UsesOnlyLocalGrantsAndBudgets_EvenForAGlobalWildcard()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var (a, first) = await AssistantAsync(db, _a);
        var (b, second) = await AssistantAsync(db, _b);
        var status = await a.GetStatusAsync(default);
        Assert.True(status.IsAvailable);
        Assert.False(status.ToolsEnabled);
        Assert.False(status.ActionsEnabled);
        Assert.Contains("premium", status.PersonalModels!["Cloud"]);
        var restricted = await b.GetStatusAsync(default);
        Assert.True(restricted.IsAvailable);
        Assert.Empty(restricted.PersonalModels!);
        Assert.False(restricted.HistoryEnabled);
        Assert.False((await b.AskAsync(Question with { PersonalKeyRevision = _key }, default)).IsSuccess);
        Assert.False((await a.AskAsync(Question with { PersonalKeyRevision = Guid.NewGuid() }, default)).IsSuccess);
        Assert.False((await a.AskAsync(new AssistantQuestionInput("Help", "en", null), default)).IsSuccess);
        Assert.Empty(first.Keys);
        Assert.Empty(second.Keys);
        await using var admin = Admin(database);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        Assert.False(await admin.Set<AssistantWorkspaceUsage>().AnyAsync());

        Assert.True((await a.AskAsync(Question with { PersonalKeyRevision = _key }, default)).IsSuccess);
        Assert.Equal("private", Assert.Single(first.Keys));
        var exhausted = await a.AskAsync(Question, default);
        Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, exhausted.Error);
        Assert.Single(first.Keys);
        Assert.True((await b.AskAsync(Question, default)).IsSuccess);
        Assert.Equal("platform", Assert.Single(second.Keys));
        Assert.Equal(2, await admin.Set<AssistantUsage>().CountAsync(x => x.Requests == 2));
        Assert.Equal(4, await admin.Set<AssistantWorkspaceUsage>().CountAsync(x => x.Requests == 1));
        Assert.Equal(1, (await a.GetStatusAsync(default)).UserLimit);
    }

    [PostgresFact]
    public async Task TieredModel_RequiresOperatorOptInForPlatformBilling_EvenWithALocalGrant()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        admin.Add(new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true });
        await admin.SaveChangesAsync();
        var key = _encryption.Encrypt(JsonSerializer.Serialize(new
        {
            Provider = "Cloud",
            Destination = "https://example.invalid",
            Protocol = "Anthropic",
            Key = "paid"
        }));
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(set => set.SetProperty(x => x.Provider, "Cloud")
            .SetProperty(x => x.Model, "premium").SetProperty(x => x.Destination, "https://example.invalid")
            .SetProperty(x => x.EncryptedKey, key));
        await using var db = Runtime(database);
        var (restricted, provider) = await AssistantAsync(db, _a);
        var status = await restricted.GetStatusAsync(default);
        Assert.DoesNotContain("Cloud", status.Models!.Keys);
        Assert.Contains("premium", status.PersonalModels!["Cloud"]);
        var request = Question with { Provider = "Cloud", Model = "premium" };
        Assert.False((await restricted.AskAsync(request, default)).IsSuccess);
        Assert.Empty(provider.Keys);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        var (enabled, paid) = await AssistantAsync(db, _a, allowTiered: true);
        Assert.Contains("premium", (await enabled.GetStatusAsync(default)).Models!["Cloud"]);
        Assert.True((await enabled.AskAsync(request, default)).IsSuccess);
        Assert.Equal("paid", Assert.Single(paid.Keys));
    }

    [PostgresTheory]
    [InlineData(null, 2)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task MultipleWorkspaces_OperatorCeilingAppliesBeforeTheSharedBudget(int? ceiling, int expected)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        admin.Add(new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true });
        await admin.SaveChangesAsync();
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(set => set.SetProperty(x => x.DeploymentLimit, 4));
        await admin.Set<AssistantWorkspacePolicy>().ExecuteUpdateAsync(set => set.SetProperty(x => x.MemberLimit, 20));
        await using var db = Runtime(database);
        var (a, first) = await AssistantAsync(db, _a, ceiling);
        var (b, second) = await AssistantAsync(db, _b, ceiling);
        for (var i = 0; i < expected; i++)
        {
            Assert.False((await a.GetStatusAsync(default)).SharedLimitReached);
            Assert.True((await a.AskAsync(Question, default)).IsSuccess);
        }
        var status = await a.GetStatusAsync(default);
        Assert.Equal(_member, status.MembershipId);
        Assert.True(status.SharedLimitReached);
        Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, (await a.AskAsync(Question, default)).Error);
        Assert.Equal(expected, first.Keys.Count);
        var receipts = await admin.Set<WorkspaceAuditEvent>().Where(e => e.TenantId == _a).ToListAsync();
        Assert.Equal(expected, receipts.Count);
        if (expected > 0)
        {
            Assert.Contains(receipts, x => x.Action == "assistant.usage.exhausted");
            Assert.False((await b.GetStatusAsync(default)).SharedLimitReached);
            Assert.True((await b.AskAsync(Question, default)).IsSuccess);
            Assert.Single(second.Keys);
        }
    }

    [PostgresTheory]
    [InlineData("workspace")]
    [InlineData("connection")]
    [InlineData("policy-off")]
    [InlineData("lock")]
    [InlineData("rejoin")]
    [InlineData("session")]
    [InlineData("membership")]
    [InlineData("permission")]
    [InlineData("tier")]
    [InlineData("disabled")]
    [InlineData("personal")]
    [InlineData("policy")]
    public async Task Stream_StopsBeforeNextDeliveryAfterRecheck_AndDoesNotChargeAgain(string change)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        var (service, provider) = await AssistantAsync(db, _a);
        provider.BeforeLastChunk = async () =>
        {
            switch (change)
            {
                case "workspace":
                    await admin.Set<Workspace>().Where(w => w.Id == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, WorkspaceStatus.Suspended));
                    break;
                case "connection":
                    await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.ConnectionRevision, Guid.NewGuid()));
                    break;
                case "policy-off":
                    await admin.Set<AssistantWorkspacePolicy>().Where(p => p.TenantId == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsEnabled, false));
                    break;
                case "lock":
                    var receipt = Guid.NewGuid();
                    admin.Add(new AuditEvent { Id = receipt, Action = "Lock", CreatedAt = _clock.GetUtcNow().UtcDateTime });
                    admin.Add(new AdministrativeLock { UserId = _user, LockId = receipt });
                    await admin.SaveChangesAsync();
                    break;
                case "rejoin":
                    await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a).ExecuteDeleteAsync();
                    var replacement = Guid.NewGuid();
                    admin.Add(new WorkspaceMembership { TenantId = _a, Id = replacement, UserId = _user, IsOwner = true });
                    admin.Add(new WorkspaceRoleAssignment { TenantId = _a, RoleId = _role, MembershipId = replacement });
                    await admin.SaveChangesAsync();
                    break;
                case "session":
                    await admin.Set<UserSession>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, _clock.GetUtcNow().UtcDateTime));
                    break;
                case "membership":
                    await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, true));
                    break;
                case "permission":
                    await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a &&
                        p.Permission == AppPermissions.Assistant.PersonalKeys).ExecuteDeleteAsync();
                    break;
                case "tier":
                    await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a &&
                        p.Permission == AppPermissions.Assistant.Premium).ExecuteDeleteAsync();
                    break;
                case "disabled":
                    await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
                    break;
                case "personal":
                    await admin.Set<AssistantPersonalKey>().ExecuteDeleteAsync();
                    break;
                case "policy":
                    await admin.Set<AssistantWorkspacePolicy>().Where(p => p.TenantId == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, Guid.NewGuid()));
                    break;
            }
            _clock.Advance(AssistantService.SwitchRecheckInterval);
        };
        var frames = new List<string>();
        var request = change == "tier"
            ? Question with { Provider = "Cloud", Model = "premium", PersonalKeyRevision = _cloudKey }
            : Question with { PersonalKeyRevision = _key };
        var result = await service.AskAsync(request, default,
            (text, _) => { frames.Add(text); return Task.CompletedTask; });
        Assert.False(result.IsSuccess);
        Assert.Equal("first", Assert.Single(frames));
        Assert.Single(provider.Keys);
        Assert.Equal(2, await admin.Set<AssistantWorkspaceUsage>().CountAsync(r => r.Requests == 1 && r.TenantId == _a));
        Assert.False(await admin.Set<AssistantWorkspaceUsage>().AnyAsync(r => r.TenantId == _b));
    }

    [PostgresFact]
    public async Task RevokedAfterAdmission_DeniesStatusAndSendBeforeBilling()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        var (service, provider) = await AssistantAsync(db, _a);
        await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a && p.Permission == AppPermissions.Assistant.Use)
            .ExecuteDeleteAsync();
        Assert.False((await service.GetStatusAsync(default)).IsAvailable);
        Assert.False((await service.AskAsync(Question, default)).IsSuccess);
        Assert.Empty(provider.Keys);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
    }

    private async Task<(AssistantService Service, Provider Provider)> AssistantAsync(
        MyProjectDbContext db, Guid id, int? ceiling = null, bool allowTiered = false)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.ForTenant(id));
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(_user);
        caller.HasPermission(Arg.Any<string>()).Returns(true);
        var admission = new WorkspaceAdmission();
        admission.Bind((await db.ReadWorkspaceAuthorityAsync(_user, tenant.Current))!);
        var context = new DefaultHttpContext();
        context.Features.Set(new ValidatedSession(_user, _session, HashHelper.Sha256("stamp")));
        var http = Substitute.For<IHttpContextAccessor>();
        http.HttpContext.Returns(context);
        var options = MsOptions.Create(new AssistantOptions
        {
            Enabled = true,
            WorkspaceDailyLimit = ceiling,
            AllowSharedTieredModels = allowTiered,
            AllowPersonalKeys = true,
            ApiKey = "platform",
            Model = "basic",
            AllowTools = true,
            AllowActions = true,
            Providers = new()
            {
                ["Cloud"] = new AssistantDestination
                { BaseUrl = "https://example.invalid", Models = ["premium"], PremiumModels = ["premium"] }
            }
        });
        var history = MsOptions.Create(new AssistantHistoryOptions { Enabled = true });
        var access = new WorkspaceAssistantAccess(db, tenant, admission, http, caller, _clock, options, history);
        var connection = new AssistantConnection();
        var audit = Substitute.For<IAuditService>();
        var keys = new AssistantPersonalKeyService(db, caller, tenant, http, options, _encryption, audit);
        var settings = new AssistantSettingsService(db, options, audit, _clock, connection, _encryption, _cache,
            caller, tenant, NullLogger<AssistantSettingsService>.Instance, keys, history, workspace: access);
        var provider = new Provider(db, connection);
        return (new AssistantService(settings, provider, tenant, _clock, NullLogger<AssistantService>.Instance,
            workspace: access), provider);
    }

    private sealed class Provider(MyProjectDbContext db, AssistantConnection connection) : IAssistantProvider
    {
        public List<string> Keys { get; } = [];
        public Func<Task>? BeforeLastChunk { get; set; }

        public async Task<Result<AssistantCompletion>> CompleteAsync(AssistantPrompt prompt, CancellationToken cancellationToken,
            Func<string, CancellationToken, Task>? onText = null)
        {
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Contains("Workspace:", prompt.SystemPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("inspect jobs", prompt.SystemPrompt, StringComparison.Ordinal);
            Keys.Add(connection.Settings!.ApiKey);
            if (onText is not null && BeforeLastChunk is not null)
            {
                await onText("first", cancellationToken);
                await BeforeLastChunk();
                await onText("last", cancellationToken);
            }
            return Result<AssistantCompletion>.Success(new("answer", connection.Settings.Model));
        }
    }

    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            db.AddRange(new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "stamp" },
                new UserSession { Id = _session, UserId = _user, CreatedAt = now, ExpiresAt = now.AddHours(1), IsPersistent = false },
                new AssistantSetting { Id = AssistantSetting.SingletonId, IsEnabled = true, Revision = Guid.NewGuid(), ConnectionRevision = Guid.NewGuid(), UpdatedAt = now },
                new AssistantPersonalKey
                {
                    UserId = _user,
                    Provider = "Cloud",
                    Revision = _cloudKey,
                    EncryptedKey = _encryption.Encrypt(JsonSerializer.Serialize(new
                    {
                        Owner = _user,
                        Revision = _cloudKey,
                        Provider = "Cloud",
                        Destination = "https://example.invalid",
                        Protocol = "Anthropic",
                        Key = "premium-private"
                    }))
                },
                new AssistantPersonalKey
                {
                    UserId = _user,
                    Provider = "Default",
                    Revision = _key,
                    EncryptedKey = _encryption.Encrypt(JsonSerializer.Serialize(new
                    {
                        Owner = _user,
                        Revision = _key,
                        Provider = "Default",
                        Destination = new AssistantOptions().BaseUrl,
                        Protocol = "Anthropic",
                        Key = "private"
                    }))
                });
            foreach (var id in new[] { _a, _b })
            {
                db.AddRange(new Workspace { Id = id, Name = "Team", Status = WorkspaceStatus.Active },
                    new WorkspaceMembership { TenantId = id, Id = _member, UserId = _user, IsOwner = true },
                    new WorkspaceRole { TenantId = id, Id = _role, Rank = 5, Name = "Staff", NormalizedName = "STAFF" },
                    new WorkspaceRoleAssignment { TenantId = id, RoleId = _role, MembershipId = _member },
                    new WorkspaceRolePermission { TenantId = id, RoleId = _role, Permission = AppPermissions.Assistant.Use });
            }
            db.Add(new AssistantWorkspacePolicy
            {
                TenantId = _a,
                Revision = Guid.NewGuid(),
                PersonalKeysEnabled = true,
                IsEnabled = true,
                HistoryEnabled = true,
                MemberLimit = 1,
                WorkspaceLimit = 20
            });
            foreach (var permission in new[] { AppPermissions.Assistant.Premium, AppPermissions.Assistant.PersonalKeys,
                         AppPermissions.Assistant.History })
            {
                db.Add(new WorkspaceRolePermission { TenantId = _a, RoleId = _role, Permission = permission });
            }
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
