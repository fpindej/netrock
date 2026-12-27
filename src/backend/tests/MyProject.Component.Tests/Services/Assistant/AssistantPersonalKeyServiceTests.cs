using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
using MyProject.Shared;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>
/// Account listing and removal of personal keys. Keys are sealed here exactly as a workspace save seals them;
/// saving and use are covered by the workspace suites.
/// </summary>
public class AssistantPersonalKeyServiceTests : IDisposable
{
    private const string Provider = "Gateway";
    private const string Key = "sk-private-test-key";
    private const string Url = "https://gateway.test";
    private readonly MyProjectDbContext _db = TestDbContextFactory.Create();
    private readonly IUserContext _user = Substitute.For<IUserContext>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly AccountRequest _account;

    public AssistantPersonalKeyServiceTests()
    {
        _account = new AccountRequest(_tenant, _user);
        _user.UserId.Returns(Guid.NewGuid());
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.PersonalKeys).Returns(true);
        _tenant.Current.Returns(TenantScope.System);
    }

    public void Dispose() => _db.Dispose();

    private static AesGcmEncryptionService Encryption() => new(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('a', 32) }), "assistant-personal-key-encryption"u8);

    private AssistantPersonalKeyService Create(MyProjectDbContext? dbContext = null) =>
        new(dbContext ?? _db, _user, _tenant, _account.Accessor, MsOptions.Create(new AssistantOptions()), Encryption(), _audit);

    // Listing and removal are account requests; every other scope is rejected.
    private Task<Result<AssistantPersonalKeysOutput>> ListAsync(AssistantPersonalKeyService sut) =>
        _account.RunAsync(() => sut.ListAsync(CancellationToken.None));

    private Task<Result> RevokeAsync(AssistantPersonalKeyService sut, Guid revision) =>
        _account.RunAsync(() => sut.RevokeAsync(revision, CancellationToken.None));

    // Seals the key as a workspace save does, then stops tracking it so the service reads it as stored.
    private async Task<Guid> SeedAsync(string provider = Provider, MyProjectDbContext? dbContext = null,
        string key = Key, Guid? owner = null)
    {
        var db = dbContext ?? _db;
        var userId = owner ?? _user.UserId!.Value;
        var revision = Guid.NewGuid();
        var row = new AssistantPersonalKey
        {
            UserId = userId,
            Provider = provider,
            Revision = revision,
            EncryptedKey = Encryption().Encrypt(JsonSerializer.Serialize(new
            {
                Owner = userId,
                Revision = revision,
                Provider = provider,
                Destination = Url,
                Protocol = "Anthropic",
                Key = key
            }))
        };
        db.Add(row);
        await db.SaveChangesAsync();
        db.Entry(row).State = EntityState.Detached;
        return revision;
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
        var removedRevision = await SeedAsync(dbContext: db);
        await SeedAsync("Other", db);
        var retained = await SeedAsync(dbContext: db, key: "survivor-key", owner: survivor);

        // Delete through a separate connection so only the database can perform the cascade.
        await using var admin = database.CreateContext();
        Assert.Equal(1, await admin.Users.Where(x => x.Id == owner).ExecuteDeleteAsync());
        var remaining = await admin.Set<AssistantPersonalKey>().SingleAsync();
        Assert.Equal(survivor, remaining.UserId);
        Assert.Equal(retained, remaining.Revision);
        Assert.Equal(ErrorType.Conflict, (await RevokeAsync(sut, removedRevision)).ErrorType);

        _user.UserId.Returns(survivor);
        var listed = Assert.Single((await ListAsync(sut)).Value.Keys);
        Assert.Equal(retained, listed.Revision);
        Assert.False(listed.Usable);
    }

    [PostgresFact]
    public async Task ConcurrentRotation_RejectsRevocationOfTheReplacedRevisionWithoutAudit()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var seed = database.CreateContext();
        await SeedPostgresAsync(seed);
        var revision = await SeedAsync(dbContext: seed);
        var rotated = Guid.NewGuid();

        // Rotate through another connection, as a workspace save does, after the revocation has read the row.
        var race = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantPersonalKey>().Any(),
            async () =>
            {
                await using var other = database.CreateContext();
                Assert.Equal(1, await other.Set<AssistantPersonalKey>().Where(x => x.Revision == revision)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Revision, rotated)));
            });
        await using var db = database.CreateContext(race);
        var sut = Create(dbContext: db);
        var result = await RevokeAsync(sut, revision);

        Assert.True(race.Ran);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Empty(db.ChangeTracker.Entries<AssistantPersonalKey>());
        Assert.Empty(_audit.ReceivedCalls());
        Assert.Equal(rotated, Assert.Single((await ListAsync(sut)).Value.Keys).Revision);
    }

    [Fact]
    public async Task Store_IsEncryptedAndNeverDisclosedInListingOrAudit()
    {
        var sut = Create();
        var revision = await SeedAsync();

        var stored = await _db.Set<AssistantPersonalKey>().AsNoTracking().SingleAsync();
        Assert.DoesNotContain(Key, stored.EncryptedKey);
        var list = (await ListAsync(sut)).Value;
        Assert.False(Assert.Single(list.Keys).Usable);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(list));
        Assert.True((await RevokeAsync(sut, revision)).IsSuccess);
        var call = Assert.Single(_audit.ReceivedCalls());
        Assert.All(call.GetArguments().OfType<string>(), argument => Assert.DoesNotContain(Key, argument));
    }

    [Fact]
    public async Task OwnerChanged_CannotSeeOrRemoveAnotherUsersCredential()
    {
        var sut = Create();
        var revision = await SeedAsync();
        _user.UserId.Returns(Guid.NewGuid());

        Assert.Empty((await ListAsync(sut)).Value.Keys);
        Assert.Equal(ErrorType.Conflict, (await RevokeAsync(sut, revision)).ErrorType);
        Assert.Equal(1, await _db.Set<AssistantPersonalKey>().CountAsync());
        Assert.Empty(_audit.ReceivedCalls());
    }

    [Fact]
    public async Task AccountOwner_WithoutAnyPermission_ListsMetadataAndRemovesExactRevisionOnly()
    {
        var sut = Create();
        var revision = await SeedAsync();
        var other = await SeedAsync("Other");
        _user.HasPermission(Arg.Any<string>()).Returns(false);

        var list = (await ListAsync(sut)).Value;
        Assert.False(list.Allowed);
        Assert.All(list.Keys, key => Assert.False(key.Usable));
        Assert.Equal(new[] { revision, other }.Order(), list.Keys.Select(key => key.Revision).Order());
        Assert.Equal(ErrorType.Conflict, (await RevokeAsync(sut, Guid.NewGuid())).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await RevokeAsync(sut, Guid.Empty)).ErrorType);
        Assert.True((await RevokeAsync(sut, revision)).IsSuccess);
        Assert.Equal(ErrorType.Conflict, (await RevokeAsync(sut, revision)).ErrorType);
        Assert.Equal(other, Assert.Single((await ListAsync(sut)).Value.Keys).Revision);
        await _audit.Received(1).LogAsync(AuditActions.AssistantPersonalKeyChanged, _user.UserId,
            metadata: JsonSerializer.Serialize(new { provider = Provider, credential = "revoked" }));
    }

    [Fact]
    public async Task ListAndRevoke_WithoutValidatedAccountSession_AreRejected()
    {
        var sut = Create();
        var revision = await SeedAsync();

        // An unresolved, platform, workspace or system scope never stands in for the signed-in account.
        foreach (var scope in new[] { default(TenantScope), TenantScope.Platform, TenantScope.System, TenantScope.ForTenant(Guid.NewGuid()) })
        {
            _tenant.Current.Returns(scope);
            Assert.Equal(ErrorType.NotFound, (await sut.ListAsync(CancellationToken.None)).ErrorType);
            Assert.Equal(ErrorType.NotFound, (await sut.RevokeAsync(revision, CancellationToken.None)).ErrorType);
        }

        // Even the account marker needs a session accepted by JWT validation.
        _tenant.Current.Returns(TenantScope.Account);
        Assert.Equal(ErrorType.NotFound, (await sut.ListAsync(CancellationToken.None)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await sut.RevokeAsync(revision, CancellationToken.None)).ErrorType);
        _tenant.Current.Returns(TenantScope.System);

        // The validated session must name the same account as the principal.
        _tenant.Current.Returns(TenantScope.Account);
        _account.Accessor.HttpContext!.Features.Set(new ValidatedSession(Guid.NewGuid(), Guid.NewGuid(), "stamp"));
        Assert.Equal(ErrorType.NotFound, (await sut.ListAsync(CancellationToken.None)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await sut.RevokeAsync(revision, CancellationToken.None)).ErrorType);
        _account.Accessor.HttpContext.Features.Set<ValidatedSession>(null);
        _tenant.Current.Returns(TenantScope.System);

        var owner = _user.UserId;
        _user.UserId.Returns((Guid?)null);
        Assert.True((await ListAsync(sut)).IsFailure);
        Assert.True((await RevokeAsync(sut, revision)).IsFailure);
        _user.UserId.Returns(owner);
        Assert.Equal(revision, Assert.Single((await ListAsync(sut)).Value.Keys).Revision);
    }
}
