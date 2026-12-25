using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class ProviderConfigServicePostgresTests
{
    private static readonly UpsertProviderConfigInput Initial = new("Google", IsEnabled: false, "id", "secret");

    private readonly Guid _callerId = Guid.NewGuid();
    private readonly NoOpHybridCache _hybridCache = Substitute.ForPartsOf<NoOpHybridCache>();
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();
    private readonly IExternalAuthProvider _googleProvider = Substitute.For<IExternalAuthProvider>();
    private readonly AesGcmEncryptionService _encryptionService = new(Options.Create(
        new ExternalAuthOptions { EncryptionKey = "provider-config-tests-encryption-key-32" }));

    public ProviderConfigServicePostgresTests()
    {
        _googleProvider.Name.Returns("Google");
        _googleProvider.DisplayName.Returns("Google");
    }

    [PostgresFact]
    public async Task Upsert_MatchingVersion_UpdatesAndChangesVersion()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var unconfigured = await GetAsync(database);
        Assert.True((await UpsertAsync(database, Initial with { ExpectedVersion = unconfigured.Version })).IsSuccess);
        var created = await GetAsync(database);

        var result = await UpsertAsync(database,
            Initial with { IsEnabled = true, ClientSecret = null, ExpectedVersion = created.Version });

        Assert.True(result.IsSuccess);
        var updated = await GetAsync(database);
        Assert.True(updated.IsEnabled);
        Assert.Equal(3, new[] { unconfigured.Version, created.Version, updated.Version }.Distinct().Count());
    }

    [PostgresFact]
    public async Task Upsert_VersionReadBeforeAnotherWrite_ConflictsWithoutSideEffects()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await UpsertAsync(database, Initial);
        var stale = await GetAsync(database);
        await UpsertAsync(database, Initial with { IsEnabled = true });
        ClearSideEffects();

        var result = await UpsertAsync(database,
            Initial with { ClientId = "stale-id", ClientSecret = "stale-secret", ExpectedVersion = stale.Version });

        AssertConflict(result);
        await AssertStoredAsync(database, isEnabled: true, "id", "secret");
    }

    [PostgresFact]
    public async Task Upsert_UnconfiguredVersionAfterCreation_Conflicts()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var stale = await GetAsync(database);
        await UpsertAsync(database, Initial with { IsEnabled = true });
        ClearSideEffects();

        var result = await UpsertAsync(database,
            Initial with { ClientId = "stale-id", ExpectedVersion = stale.Version });

        AssertConflict(result);
        await AssertStoredAsync(database, isEnabled: true, "id", "secret");
    }

    [PostgresFact]
    public async Task Upsert_ConcurrentWriteBetweenReadAndSave_ConflictsAndLeavesNothingPending()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await UpsertAsync(database, Initial);
        var loaded = await GetAsync(database);
        await using var context = database.CreateContext(BeforeFirstSave(
            () => UpsertAsync(database, Initial with { IsEnabled = true })));

        var result = await CreateSut(context).UpsertAsync(_callerId,
            Initial with { ClientId = "stale-id", ExpectedVersion = loaded.Version }, CancellationToken.None);

        AssertConflict(result);
        Assert.False(context.ChangeTracker.HasChanges());
        await AssertStoredAsync(database, isEnabled: true, "id", "secret");
    }

    [PostgresFact]
    public async Task Upsert_ConcurrentCreationBetweenReadAndSave_ConflictsAndLeavesNothingPending()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var loaded = await GetAsync(database);
        await using var context = database.CreateContext(BeforeFirstSave(
            () => UpsertAsync(database, Initial with { IsEnabled = true })));

        var result = await CreateSut(context).UpsertAsync(_callerId,
            Initial with { ClientId = "stale-id", ExpectedVersion = loaded.Version }, CancellationToken.None);

        AssertConflict(result);
        Assert.False(context.ChangeTracker.HasChanges());
        await AssertStoredAsync(database, isEnabled: true, "id", "secret");
    }

    [PostgresFact]
    public async Task Upsert_NoVersionAndConcurrentUpdate_LastWriteWinsAndKeepsConcurrentSecret()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await UpsertAsync(database, Initial);
        await using var context = database.CreateContext(BeforeFirstSave(
            () => UpsertAsync(database, Initial with { IsEnabled = true, ClientSecret = "rotated" })));

        var result = await CreateSut(context).UpsertAsync(_callerId,
            Initial with { ClientId = "last-id", ClientSecret = null }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        await AssertStoredAsync(database, isEnabled: false, "last-id", "rotated");
    }

    [PostgresFact]
    public async Task Upsert_NoVersionAndConcurrentCreation_LastWriteWins()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext(BeforeFirstSave(
            () => UpsertAsync(database, Initial with { IsEnabled = true })));

        var result = await CreateSut(context).UpsertAsync(_callerId,
            Initial with { ClientId = "last-id", ClientSecret = "last-secret" }, CancellationToken.None);

        Assert.True(result.IsSuccess);
        await AssertStoredAsync(database, isEnabled: false, "last-id", "last-secret");
    }

    [PostgresFact]
    public async Task Upsert_WriteCommitsButReportsTransientFailure_SucceedsAndAuditsOnce()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();

        foreach (var isEnabled in new[] { false, true })
        {
            var loaded = await GetAsync(database);
            ClearSideEffects();
            var failure = new FailFirstWriteAfterSuccessInterceptor();
            await using var context = database.CreateContext(failure);

            var result = await CreateSut(context).UpsertAsync(_callerId,
                Initial with { IsEnabled = isEnabled, ExpectedVersion = loaded.Version }, CancellationToken.None);

            Assert.True(failure.Fired);
            Assert.True(result.IsSuccess);
            Assert.Single(_auditService.ReceivedCalls());
            await AssertStoredAsync(database, isEnabled, "id", "secret");
        }
    }

    private ProviderConfigService CreateSut(MyProjectDbContext context) =>
        new(context, _encryptionService, [_googleProvider], _hybridCache, _auditService, new FakeTimeProvider(),
            Substitute.For<ILogger<ProviderConfigService>>());

    private async Task<Result> UpsertAsync(IdentityPostgresDatabase database, UpsertProviderConfigInput input)
    {
        await using var context = database.CreateContext();
        return await CreateSut(context).UpsertAsync(_callerId, input, CancellationToken.None);
    }

    private async Task<ProviderConfigOutput> GetAsync(IdentityPostgresDatabase database)
    {
        await using var context = database.CreateContext();
        return Assert.Single(await CreateSut(context).GetAllAsync(CancellationToken.None));
    }

    private async Task AssertStoredAsync(
        IdentityPostgresDatabase database, bool isEnabled, string clientId, string clientSecret)
    {
        await using var context = database.CreateContext();
        var stored = await context.ExternalProviderConfigs.AsNoTracking().SingleAsync();
        Assert.Equal(isEnabled, stored.IsEnabled);
        Assert.Equal(clientId, _encryptionService.Decrypt(stored.EncryptedClientId));
        Assert.Equal(clientSecret, _encryptionService.Decrypt(stored.EncryptedClientSecret));
    }

    private void ClearSideEffects()
    {
        _auditService.ClearReceivedCalls();
        _hybridCache.ClearReceivedCalls();
    }

    private void AssertConflict(Result result)
    {
        Assert.Equal(ErrorMessages.ExternalAuth.ProviderConfigConflict, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.Empty(_auditService.ReceivedCalls());
        Assert.Empty(_hybridCache.ReceivedCalls());
    }

    private BeforeFirstSaveInterceptor BeforeFirstSave(Func<Task> concurrentWrite) => new(async () =>
    {
        await concurrentWrite();
        ClearSideEffects();
    });

    private sealed class BeforeFirstSaveInterceptor(Func<Task> concurrentWrite) : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_fired)
            {
                _fired = true;
                await concurrentWrite();
            }

            return result;
        }
    }

    private sealed class FailFirstWriteAfterSuccessInterceptor : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Fired || eventData.CommandSource != CommandSource.SaveChanges)
            {
                return result;
            }

            Fired = true;
            await result.DisposeAsync();
            throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException();
        }
    }
}
