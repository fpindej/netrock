using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class ProviderConfigServiceTests : IDisposable
{
    private static readonly DateTime SeededAt = new(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Guid _callerId = Guid.NewGuid();

    // Stands in for the request-aborted token the controller passes; unlike CancellationToken.None it can fire
    private readonly CancellationTokenSource _requestAborted = new();

    private readonly MyProjectDbContext _dbContext;
    private readonly IExternalAuthProvider _googleProvider;
    private readonly ISecretEncryptionService _encryptionService;
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly HybridCache _hybridCache;
    private readonly IAuditService _auditService;
    private readonly ProviderConfigService _sut;

    public ProviderConfigServiceTests()
    {
        _dbContext = TestDbContextFactory.Create();
        _hybridCache = Substitute.ForPartsOf<NoOpHybridCache>();
        _auditService = Substitute.For<IAuditService>();

        _googleProvider = Substitute.For<IExternalAuthProvider>();
        _googleProvider.Name.Returns("Google");
        _googleProvider.DisplayName.Returns("Google Display");

        _encryptionService = Substitute.For<ISecretEncryptionService>();
        _encryptionService.Encrypt(Arg.Any<string>()).Returns(call => $"enc:{call.Arg<string>()}");
        _encryptionService.Decrypt(Arg.Any<string>()).Returns(call => call.Arg<string>()["enc:".Length..]);

        _sut = CreateSut(_dbContext);
    }

    private ProviderConfigService CreateSut(MyProjectDbContext dbContext) =>
        new(
            dbContext,
            _encryptionService,
            [_googleProvider],
            _hybridCache,
            _auditService,
            _timeProvider,
            Substitute.For<ILogger<ProviderConfigService>>());

    public void Dispose()
    {
        _requestAborted.Dispose();
        _dbContext.Dispose();
    }

    private async Task SeedGoogleConfigAsync(
        bool isEnabled = true,
        string encryptedClientId = "enc:client-id",
        string encryptedClientSecret = "enc:client-secret",
        DateTime? updatedAt = null,
        Guid? updatedBy = null)
    {
        _dbContext.ExternalProviderConfigs.Add(new ExternalProviderConfig
        {
            Id = Guid.NewGuid(),
            Provider = "Google",
            IsEnabled = isEnabled,
            EncryptedClientId = encryptedClientId,
            EncryptedClientSecret = encryptedClientSecret,
            CreatedAt = SeededAt,
            UpdatedAt = updatedAt,
            UpdatedBy = updatedBy
        });
        await _dbContext.SaveChangesAsync();
    }

    private Task<ExternalProviderConfig> ReadStoredConfigAsync() =>
        _dbContext.ExternalProviderConfigs.AsNoTracking().SingleAsync();

    /// <summary>
    /// Asserts exactly one audit event: the given action by the caller, with no target and the
    /// exact metadata JSON. OAuth provider configuration is a platform action, so the metadata
    /// ends with the platform authority scope. The write takes no request token: the change is
    /// committed (or the probe ran) by then, so a client disconnect must not drop its record.
    /// </summary>
    private async Task AssertAuditedByCaller(string action, string expectedMetadata)
    {
        await _auditService.Received(1).LogAsync(
            action,
            userId: _callerId,
            targetEntityType: null,
            targetEntityId: null,
            metadata: expectedMetadata,
            ct: CancellationToken.None);
        Assert.Single(_auditService.ReceivedCalls());
    }

    private Task AssertNothingAudited() =>
        _auditService.DidNotReceive().LogAsync(
            Arg.Any<string>(),
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());

    #region GetAll

    [Fact]
    public async Task GetAll_ConfiguredProvider_ReturnsStoredConfig()
    {
        var updatedAt = SeededAt.AddDays(1);
        await SeedGoogleConfigAsync(updatedAt: updatedAt, updatedBy: _callerId);

        var configs = await _sut.GetAllAsync(_requestAborted.Token);

        Assert.Equal(
            new ProviderConfigOutput("Google", "Google Display", IsEnabled: true, "client-id",
                HasClientSecret: true, Source: "database", updatedAt, _callerId, Version: "0"),
            Assert.Single(configs));
    }

    [Fact]
    public async Task GetAll_ProviderWithoutRow_ReturnsUnconfigured()
    {
        var configs = await _sut.GetAllAsync(_requestAborted.Token);

        Assert.Equal(
            new ProviderConfigOutput("Google", "Google Display", IsEnabled: false, ClientId: null,
                HasClientSecret: false, Source: "unconfigured", UpdatedAt: null, UpdatedBy: null, Version: "unconfigured"),
            Assert.Single(configs));
    }

    [Fact]
    public async Task GetAll_UndecryptableClientId_ReturnsConfigWithNullClientId()
    {
        await SeedGoogleConfigAsync(encryptedClientId: "enc:corrupt");
        _encryptionService.Decrypt("enc:corrupt").Returns(_ => throw new CryptographicException());

        var configs = await _sut.GetAllAsync(_requestAborted.Token);

        Assert.Equal(
            new ProviderConfigOutput("Google", "Google Display", IsEnabled: true, ClientId: null,
                HasClientSecret: true, Source: "database", UpdatedAt: null, UpdatedBy: null, Version: "0"),
            Assert.Single(configs));
    }

    #endregion

    #region GetDependentUserCount

    private static async Task AddUserAsync(
        MyProjectDbContext dbContext, string? passwordHash, params string[] loginProviders)
    {
        var id = Guid.NewGuid();
        dbContext.Users.Add(new ApplicationUser
        {
            Id = id,
            UserName = $"{id:N}@test.com",
            NormalizedUserName = $"{id:N}@TEST.COM",
            Email = $"{id:N}@test.com",
            NormalizedEmail = $"{id:N}@TEST.COM",
            PasswordHash = passwordHash
        });
        dbContext.UserLogins.AddRange(loginProviders.Select(provider => new IdentityUserLogin<Guid>
        {
            UserId = id,
            LoginProvider = provider,
            ProviderKey = Guid.NewGuid().ToString()
        }));
        await dbContext.SaveChangesAsync();
    }

    [Theory]
    [InlineData(1, null, "Google")]
    [InlineData(1, null, "Google", "Google")]
    [InlineData(0, "hash", "Google")]
    [InlineData(0, null, "Google", "GitHub")]
    [InlineData(0, null, "GitHub")]
    [InlineData(0, null)]
    public async Task GetDependentUserCount_CountsOnlyUsersWithNoOtherSignInMethod(
        int expected, string? passwordHash, params string[] loginProviders)
    {
        await AddUserAsync(_dbContext, passwordHash, loginProviders);

        var result = await _sut.GetDependentUserCountAsync("Google", _requestAborted.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public async Task GetDependentUserCount_ProviderNameInOtherCase_UsesCanonicalName()
    {
        await AddUserAsync(_dbContext, passwordHash: null, "Google");

        var result = await _sut.GetDependentUserCountAsync("google", _requestAborted.Token);

        Assert.Equal(1, result.Value);
    }

    [Fact]
    public async Task GetDependentUserCount_UnknownProvider_ReturnsFailure()
    {
        var result = await _sut.GetDependentUserCountAsync("Unknown", _requestAborted.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.ExternalAuth.UnknownProvider, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
    }

    [PostgresFact]
    public async Task GetDependentUserCount_OnPostgres_CountsInOneQuery()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using (var seed = database.CreateContext())
        {
            await AddUserAsync(seed, passwordHash: null, "Google");
            await AddUserAsync(seed, passwordHash: null, "Google", "Google");
            await AddUserAsync(seed, passwordHash: "hash", "Google");
            await AddUserAsync(seed, passwordHash: null, "Google", "GitHub");
            await AddUserAsync(seed, passwordHash: null, "GitHub");
            await AddUserAsync(seed, passwordHash: null);
        }

        var commands = new CommandCounter();
        await using var dbContext = database.CreateContext(commands);

        var result = await CreateSut(dbContext).GetDependentUserCountAsync("Google", _requestAborted.Token);

        Assert.Equal(2, result.Value);
        Assert.Equal(1, commands.Count);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    #endregion

    #region GetCredentials

    [Fact]
    public async Task GetCredentials_ProviderWithoutRow_ReturnsNull()
    {
        var credentials = await _sut.GetCredentialsAsync("Google", _requestAborted.Token);

        Assert.Null(credentials);
    }

    [Fact]
    public async Task GetCredentials_DisabledProvider_ReturnsNull()
    {
        await SeedGoogleConfigAsync(isEnabled: false);

        var credentials = await _sut.GetCredentialsAsync("Google", _requestAborted.Token);

        Assert.Null(credentials);
    }

    [Theory]
    [InlineData("enc:client-secret", "client-secret")]
    [InlineData("", "")]
    public async Task GetCredentials_EnabledProvider_ReturnsDecryptedCredentials(
        string encryptedClientSecret, string expectedClientSecret)
    {
        await SeedGoogleConfigAsync(encryptedClientSecret: encryptedClientSecret);

        var credentials = await _sut.GetCredentialsAsync("Google", _requestAborted.Token);

        Assert.Equal(new ProviderCredentialsOutput("client-id", expectedClientSecret), credentials);
    }

    #endregion

    #region Upsert

    [Fact]
    public async Task Upsert_NewProvider_StoresEncryptedConfigUnderCanonicalName()
    {
        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("google", IsEnabled: true, "client-id", "client-secret"),
            _requestAborted.Token);

        Assert.True(result.IsSuccess);
        var stored = await ReadStoredConfigAsync();
        Assert.Equal("Google", stored.Provider);
        Assert.True(stored.IsEnabled);
        Assert.Equal("enc:client-id", stored.EncryptedClientId);
        Assert.Equal("enc:client-secret", stored.EncryptedClientSecret);
        Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, stored.CreatedAt);
    }

    [Fact]
    public async Task Upsert_NewProviderWithoutSecret_StoresEmptySecret()
    {
        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("Google", IsEnabled: false, "client-id", ClientSecret: null),
            _requestAborted.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(string.Empty, (await ReadStoredConfigAsync()).EncryptedClientSecret);
    }

    [Fact]
    public async Task Upsert_ExistingProviderWithoutSecret_KeepsStoredSecret()
    {
        await SeedGoogleConfigAsync();

        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("Google", IsEnabled: false, "new-client-id", ClientSecret: null),
            _requestAborted.Token);

        Assert.True(result.IsSuccess);
        var stored = await ReadStoredConfigAsync();
        Assert.False(stored.IsEnabled);
        Assert.Equal("enc:new-client-id", stored.EncryptedClientId);
        Assert.Equal("enc:client-secret", stored.EncryptedClientSecret);
        Assert.Equal(SeededAt, stored.CreatedAt);
        Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, stored.UpdatedAt);
        Assert.Equal(_callerId, stored.UpdatedBy);
    }

    [Fact]
    public async Task Upsert_DifferentlyCasedProvider_EvictsCanonicalCacheKey()
    {
        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("google", IsEnabled: true, "client-id", "client-secret"),
            _requestAborted.Token);

        Assert.True(result.IsSuccess);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.ProviderConfig("Google"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Upsert_NewProvider_AuditsCallerWithPlatformScope()
    {
        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("google", IsEnabled: true, "client-id", "client-secret"),
            _requestAborted.Token);

        Assert.True(result.IsSuccess);
        // The provider is recorded under its canonical name, whatever casing the caller sent
        await AssertAuditedByCaller(AuditActions.AdminUpdateOAuthProvider,
            """{"provider":"Google","enabled":true,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task Upsert_ExistingProvider_AuditsCallerWithPlatformScope()
    {
        await SeedGoogleConfigAsync();

        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("Google", IsEnabled: false, "client-id", ClientSecret: null),
            _requestAborted.Token);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminUpdateOAuthProvider,
            """{"provider":"Google","enabled":false,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task Upsert_ClientDisconnectsAfterCommit_StillAuditsCaller()
    {
        // The client disconnects once the change is committed, so the cache eviction is cancelled
        _hybridCache.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _requestAborted.Cancel();
                return ValueTask.FromCanceled(_requestAborted.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("Google", IsEnabled: true, "client-id", "client-secret"),
            _requestAborted.Token));

        // The credential change is committed, so it is audited even though the request was aborted
        Assert.True(await _dbContext.ExternalProviderConfigs.AnyAsync(c => c.Provider == "Google"));
        await AssertAuditedByCaller(AuditActions.AdminUpdateOAuthProvider,
            """{"provider":"Google","enabled":true,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task Upsert_UnknownProvider_ReturnsValidationFailureAndWritesNoEvent()
    {
        var result = await _sut.UpsertAsync(_callerId,
            new UpsertProviderConfigInput("Unknown", IsEnabled: true, "client-id", "client-secret"),
            _requestAborted.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.ExternalAuth.UnknownProvider, result.Error);
        await AssertNothingAudited();
    }

    #endregion

    #region TestConnection

    [Fact]
    public async Task TestConnection_ValidCredentials_AuditsSuccessWithPlatformScope()
    {
        await SeedGoogleConfigAsync();
        _googleProvider.TestConnectionAsync(
                new ProviderCredentials("client-id", "client-secret"), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var result = await _sut.TestConnectionAsync(_callerId, "Google", _requestAborted.Token);

        Assert.True(result.IsSuccess);
        await AssertAuditedByCaller(AuditActions.AdminTestOAuthProvider,
            """{"provider":"Google","success":true,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task TestConnection_InvalidCredentials_AuditsFailedTestWithPlatformScope()
    {
        await SeedGoogleConfigAsync();
        _googleProvider.TestConnectionAsync(Arg.Any<ProviderCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.ExternalAuth.TestConnectionInvalidCredentials));

        var result = await _sut.TestConnectionAsync(_callerId, "Google", _requestAborted.Token);

        // The probe ran, so the test is recorded with its outcome even though the credentials were rejected
        Assert.True(result.IsFailure);
        await AssertAuditedByCaller(AuditActions.AdminTestOAuthProvider,
            """{"provider":"Google","success":false,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task TestConnection_ProbeThrows_AuditsFailedTestAndRethrows()
    {
        await SeedGoogleConfigAsync();
        // A token endpoint (or an egress proxy) answering with a body that is not JSON, such as an HTML error page,
        // makes the probe throw after it sent the decrypted credentials
        var probeError = new JsonException("'<' is an invalid start of a value.");
        _googleProvider.TestConnectionAsync(Arg.Any<ProviderCredentials>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result>(probeError));

        var ex = await Assert.ThrowsAsync<JsonException>(
            () => _sut.TestConnectionAsync(_callerId, "Google", _requestAborted.Token));

        // The exception still surfaces, and the probe that used the stored credentials is recorded as failed
        Assert.Same(probeError, ex);
        await AssertAuditedByCaller(AuditActions.AdminTestOAuthProvider,
            """{"provider":"Google","success":false,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task TestConnection_ClientDisconnectsDuringProbe_StillAuditsFailedTest()
    {
        await SeedGoogleConfigAsync();
        // The client disconnects while the probe is in flight, after the credentials were sent
        _googleProvider.TestConnectionAsync(Arg.Any<ProviderCredentials>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _requestAborted.Cancel();
                return Task.FromCanceled<Result>(_requestAborted.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _sut.TestConnectionAsync(_callerId, "Google", _requestAborted.Token));

        // The audit write takes no request token, so the aborted request does not drop the record of the probe
        await AssertAuditedByCaller(AuditActions.AdminTestOAuthProvider,
            """{"provider":"Google","success":false,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task TestConnection_NotConfigured_ReturnsValidationFailureAndWritesNoEvent()
    {
        var result = await _sut.TestConnectionAsync(_callerId, "Google", _requestAborted.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.ExternalAuth.TestConnectionNotConfigured, result.Error);
        await _googleProvider.DidNotReceive()
            .TestConnectionAsync(Arg.Any<ProviderCredentials>(), Arg.Any<CancellationToken>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task TestConnection_UnknownProvider_ReturnsValidationFailureAndWritesNoEvent()
    {
        var result = await _sut.TestConnectionAsync(_callerId, "Unknown", _requestAborted.Token);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.ExternalAuth.UnknownProvider, result.Error);
        await AssertNothingAudited();
    }

    #endregion
}
