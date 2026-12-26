using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
using MyProject.Shared;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

public class AssistantPersonalKeyServiceTests : IDisposable
{
    private const string Provider = "Gateway";
    private const string Key = "sk-private-test-key";
    private const string Model = "approved-model";
    private readonly MyProjectDbContext _db = TestDbContextFactory.Create();
    private readonly IUserContext _user = Substitute.For<IUserContext>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly AssistantSetting _setting = new() { Id = AssistantSetting.SingletonId, IsEnabled = true };

    public AssistantPersonalKeyServiceTests()
    {
        _user.UserId.Returns(Guid.NewGuid());
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.PersonalKeys).Returns(true);
        _tenant.Current.Returns(TenantScope.SingleTenant);
        _db.Add(_setting);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private AssistantPersonalKeyService Create(bool allow = true, bool enabled = true, string url = "https://gateway.test",
        string protocol = "Anthropic", char master = 'a', MyProjectDbContext? dbContext = null)
    {
        var config = MsOptions.Create(new AssistantOptions
        {
            Enabled = enabled,
            AllowPersonalKeys = allow,
            ApiKey = "deployment-key",
            Model = Model,
            Providers = new Dictionary<string, AssistantDestination>
            {
                [Provider] = new() { BaseUrl = url, Models = [Model], Protocol = protocol },
                ["Other"] = new() { BaseUrl = url, Models = [Model], Protocol = protocol },
                ["Private"] = new() { BaseUrl = url, Models = [Model], PremiumModels = [Model], RestrictedModels = [Model] },
                ["Mixed"] = new() { BaseUrl = url, Models = [Model, "premium"], PremiumModels = ["premium"] }
            }
        });
        var encryption = new AesGcmEncryptionService(
            MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string(master, 32) }), "assistant-personal-key-encryption"u8);
        return new AssistantPersonalKeyService(dbContext ?? _db, _user, _tenant, config, encryption, _audit);
    }

    private async Task<Guid> SaveAsync(AssistantPersonalKeyService sut, string provider = Provider)
    {
        Assert.True((await sut.SaveAsync(provider, Key, Guid.Empty, CancellationToken.None)).IsSuccess);
        var list = (await sut.ListAsync(CancellationToken.None)).Value;
        return Assert.Single(list.Keys, x => x.Provider == provider).Revision;
    }

    private async Task SeedPostgresAsync(MyProjectDbContext db, params Guid[] otherOwners)
    {
        db.Add(new AssistantSetting { Id = AssistantSetting.SingletonId, IsEnabled = true });
        db.Users.Add(new ApplicationUser { Id = _user.UserId!.Value });
        db.Users.AddRange(otherOwners.Select(id => new ApplicationUser { Id = id }));
        await db.SaveChangesAsync();
    }

    [PostgresFact]
    public async Task DeleteOwner_CascadesOnlyThatOwnersKeysAcrossProviders()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var owner = _user.UserId!.Value;
        var survivor = Guid.NewGuid();
        await SeedPostgresAsync(db, survivor);
        var sut = Create(dbContext: db);
        var removedRevision = await SaveAsync(sut);
        await SaveAsync(sut, "Other");

        _user.UserId.Returns(survivor);
        Assert.True((await sut.SaveAsync(Provider, "survivor-key", Guid.Empty, default)).IsSuccess);
        var retained = Assert.Single((await sut.ListAsync(default)).Value.Keys);
        Assert.Null(await sut.ResolveAsync(Provider, Model, removedRevision, default));
        Assert.Equal(ErrorType.Conflict, (await sut.RevokeAsync(removedRevision, default)).ErrorType);

        // Delete through a separate connection so only the database can perform the cascade.
        await using var admin = database.CreateContext();
        Assert.Equal(1, await admin.Users.Where(x => x.Id == owner).ExecuteDeleteAsync());
        var remaining = await admin.Set<AssistantPersonalKey>().SingleAsync();
        Assert.Equal(survivor, remaining.UserId);
        Assert.Equal(retained.Revision, remaining.Revision);
        Assert.Equal("survivor-key", await sut.ResolveAsync(Provider, Model, retained.Revision, default));
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConcurrentSave_RejectsCompetingInsertRotationOrRevocation(bool existing, bool revoke)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var seed = database.CreateContext();
        await SeedPostgresAsync(seed);
        var revision = existing ? await SaveAsync(Create(dbContext: seed)) : Guid.Empty;
        _audit.ClearReceivedCalls();

        // Both requests observe the same revision. Commit the winner after the other request
        // has passed its service checks, exercising the primary key or revision predicate.
        var race = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantPersonalKey>().Any(),
            async () =>
            {
                await using var other = database.CreateContext();
                var winner = Create(dbContext: other);
                Assert.True((await winner.SaveAsync(Provider, "winning-key", revision, default)).IsSuccess);
            });
        await using var db = database.CreateContext(race);
        var sut = Create(dbContext: db);
        var result = revoke
            ? await sut.RevokeAsync(revision, default)
            : await sut.SaveAsync(Provider, "losing-key", revision, default);

        Assert.True(race.Ran);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Empty(db.ChangeTracker.Entries<AssistantPersonalKey>());
        Assert.Single(_audit.ReceivedCalls());
        var current = Assert.Single((await sut.ListAsync(default)).Value.Keys);
        Assert.NotEqual(revision, current.Revision);
        Assert.Equal("winning-key", await sut.ResolveAsync(Provider, Model, current.Revision, default));
    }

    [PostgresFact]
    public async Task FirstSave_OwnerDeletedBeforeInsert_RejectsSessionWithoutOrphanOrAudit()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var admin = database.CreateContext();
        await SeedPostgresAsync(admin);
        var owner = _user.UserId!.Value;
        var deletion = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantPersonalKey>().Any(e => e.State == EntityState.Added),
            async () => Assert.Equal(1, await admin.Users.Where(x => x.Id == owner).ExecuteDeleteAsync()));
        await using var db = database.CreateContext(deletion);

        var result = await Create(dbContext: db).SaveAsync(Provider, Key, Guid.Empty, default);

        Assert.True(deletion.Ran);
        Assert.Equal(ErrorType.Unauthorized, result.ErrorType);
        Assert.Equal(ErrorMessages.Auth.UserNotFound, result.Error);
        Assert.Empty(db.ChangeTracker.Entries<AssistantPersonalKey>());
        Assert.False(await admin.Set<AssistantPersonalKey>().AnyAsync());
        Assert.Empty(_audit.ReceivedCalls());
    }

    [Fact]
    public async Task ModelAccess_PersonalBillingRequiresEveryTierAndStillAllowsRemovalWhenLost()
    {
        var sut = Create();
        _user.HasPermission(AppPermissions.Assistant.Premium).Returns(true);
        var denied = await sut.SaveAsync("Private", Key, Guid.Empty, CancellationToken.None);
        Assert.Equal(ErrorMessages.Assistant.InvalidConfiguration, denied.Error);
        _user.HasPermission(AppPermissions.Assistant.Restricted).Returns(true);
        var revision = await SaveAsync(sut, "Private");
        Assert.Equal(Key, await sut.ResolveAsync("Private", Model, revision, CancellationToken.None));

        _user.HasPermission(AppPermissions.Assistant.Premium).Returns(false);
        Assert.Null(await sut.ResolveAsync("Private", Model, revision, CancellationToken.None));
        Assert.False(await sut.IsCurrentAsync("Private", revision, CancellationToken.None));
        Assert.False(Assert.Single((await sut.ListAsync(CancellationToken.None)).Value.Keys).Usable);
        Assert.True((await sut.RevokeAsync(revision, CancellationToken.None)).IsSuccess);

        var mixed = await SaveAsync(sut, "Mixed");
        Assert.Equal(Key, await sut.ResolveAsync("Mixed", Model, mixed, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync("Mixed", "premium", mixed, CancellationToken.None));
    }

    [Fact]
    public async Task Store_EncryptsAndNeverDisclosesSecretInListingOrAudit()
    {
        var sut = Create();
        var revision = await SaveAsync(sut);

        var stored = await _db.Set<AssistantPersonalKey>().SingleAsync();
        Assert.DoesNotContain(Key, stored.EncryptedKey);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize((await sut.ListAsync(CancellationToken.None)).Value));
        await _audit.Received(1).LogAsync(AuditActions.AssistantPersonalKeyChanged, _user.UserId,
            metadata: JsonSerializer.Serialize(new { provider = Provider, credential = "added" }));
        Assert.Equal(Key, await sut.ResolveAsync(Provider, Model, revision, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync(Provider, "other-model", revision, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync("Other", Model, revision, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync("Default", Model, revision, CancellationToken.None));
        Assert.Equal(ErrorMessages.Assistant.InvalidConfiguration,
            (await sut.SaveAsync("https://arbitrary.test", Key, Guid.Empty, CancellationToken.None)).Error);
    }

    [Fact]
    public async Task RotateAndRevoke_InvalidateSelectionAndRejectStaleActions()
    {
        var sut = Create();
        var revision = await SaveAsync(sut);
        Assert.True(await sut.IsCurrentAsync(Provider, revision, CancellationToken.None));
        Assert.True((await sut.SaveAsync(Provider, "replacement", revision, CancellationToken.None)).IsSuccess);
        Assert.False(await sut.IsCurrentAsync(Provider, revision, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync(Provider, Model, revision, CancellationToken.None));
        Assert.Equal(ErrorType.Conflict, (await sut.SaveAsync(Provider, Key, revision, CancellationToken.None)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await sut.SaveAsync(Provider, Key, Guid.Empty, CancellationToken.None)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await sut.RevokeAsync(revision, CancellationToken.None)).ErrorType);

        var replacement = Assert.Single((await sut.ListAsync(CancellationToken.None)).Value.Keys).Revision;
        Assert.Equal("replacement", await sut.ResolveAsync(Provider, Model, replacement, CancellationToken.None));
        Assert.True((await sut.RevokeAsync(replacement, CancellationToken.None)).IsSuccess);
        Assert.False(await sut.IsCurrentAsync(Provider, replacement, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync(Provider, Model, replacement, CancellationToken.None));
        Assert.Empty((await sut.ListAsync(CancellationToken.None)).Value.Keys);
    }

    [Fact]
    public async Task OwnerChanged_CannotSeeSelectReplaceOrRemoveAnotherUsersCredential()
    {
        var sut = Create();
        var revision = await SaveAsync(sut);
        _user.UserId.Returns(Guid.NewGuid());

        Assert.Empty((await sut.ListAsync(CancellationToken.None)).Value.Keys);
        Assert.False(await sut.IsCurrentAsync(Provider, revision, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync(Provider, Model, revision, CancellationToken.None));
        Assert.Equal(ErrorType.Conflict, (await sut.SaveAsync(Provider, Key, revision, CancellationToken.None)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await sut.RevokeAsync(revision, CancellationToken.None)).ErrorType);
        Assert.NotEqual(revision, await SaveAsync(sut));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("version")]
    [InlineData("provider")]
    [InlineData("url")]
    [InlineData("protocol")]
    [InlineData("master")]
    [InlineData("corrupt")]
    public async Task ChangedBinding_RejectsUnreadableCredentialWithoutFallingBack(string change)
    {
        var sut = Create();
        var revision = await SaveAsync(sut);
        var row = await _db.Set<AssistantPersonalKey>().SingleAsync();
        var provider = Provider;
        switch (change)
        {
            case "owner":
            case "provider":
                _db.Remove(row);
                await _db.SaveChangesAsync();
                if (change == "owner")
                {
                    _user.UserId.Returns(Guid.NewGuid());
                }
                else
                {
                    provider = "Other";
                }

                _db.Add(new AssistantPersonalKey
                {
                    UserId = _user.UserId!.Value,
                    Provider = provider,
                    Revision = revision,
                    EncryptedKey = row.EncryptedKey
                });
                break;
            case "version": row.Revision = revision = Guid.NewGuid(); break;
            case "url": sut = Create(url: "https://changed.test"); break;
            case "protocol": sut = Create(protocol: "OpenAI"); break;
            case "master": sut = Create(master: 'b'); break;
            case "corrupt": row.EncryptedKey = "!"; break;
        }
        await _db.SaveChangesAsync();

        Assert.Null(await sut.ResolveAsync(provider, Model, revision, CancellationToken.None));
        Assert.False(Assert.Single((await sut.ListAsync(CancellationToken.None)).Value.Keys).Usable);
        Assert.True((await sut.RevokeAsync(revision, CancellationToken.None)).IsSuccess);
    }

    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public async Task Disabled_RejectsUseAndSaveButOwnerCanStillRemove(
        bool allow, bool enabled, bool switchedOn, bool personalKeysGranted)
    {
        var revision = await SaveAsync(Create());
        var sut = Create(allow, enabled);
        _user.HasPermission(AppPermissions.Assistant.PersonalKeys).Returns(personalKeysGranted);
        _setting.IsEnabled = switchedOn;
        await _db.SaveChangesAsync();

        var list = (await sut.ListAsync(CancellationToken.None)).Value;
        Assert.False(list.Allowed);
        Assert.False(Assert.Single(list.Keys).Usable);
        Assert.Equal(ErrorType.NotFound, (await sut.SaveAsync(Provider, Key, revision, CancellationToken.None)).ErrorType);
        Assert.False(await sut.IsCurrentAsync(Provider, revision, CancellationToken.None));
        Assert.Null(await sut.ResolveAsync(Provider, Model, revision, CancellationToken.None));
        Assert.True((await sut.RevokeAsync(revision, CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task UnsupportedScopeOrRevokedGrant_RejectsEveryOperation()
    {
        var sut = Create();
        var revision = await SaveAsync(sut);
        async Task AssertDenied()
        {
            Assert.True((await sut.ListAsync(CancellationToken.None)).IsFailure);
            Assert.True((await sut.SaveAsync(Provider, Key, revision, CancellationToken.None)).IsFailure);
            Assert.True((await sut.RevokeAsync(revision, CancellationToken.None)).IsFailure);
            Assert.False(await sut.IsCurrentAsync(Provider, revision, CancellationToken.None));
            Assert.Null(await sut.ResolveAsync(Provider, Model, revision, CancellationToken.None));
        }

        foreach (var scope in new[] { default, TenantScope.System, TenantScope.ForTenant(Guid.NewGuid()) })
        {
            _tenant.Current.Returns(scope);
            await AssertDenied();
        }

        _tenant.Current.Returns(TenantScope.SingleTenant);
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(false);
        await AssertDenied();
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);

        _user.UserId.Returns((Guid?)null);
        await AssertDenied();
    }
}
