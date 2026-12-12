using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class ProviderConfigServiceTests : IDisposable
{
    private readonly Guid _callerId = Guid.NewGuid();

    // Stands in for the request-aborted token the controller passes; unlike CancellationToken.None it can fire
    private readonly CancellationTokenSource _requestAborted = new();

    private readonly MyProjectDbContext _dbContext;
    private readonly IExternalAuthProvider _googleProvider;
    private readonly HybridCache _hybridCache;
    private readonly IAuditService _auditService;
    private readonly ProviderConfigService _sut;

    public ProviderConfigServiceTests()
    {
        _dbContext = TestDbContextFactory.Create();
        _hybridCache = Substitute.For<HybridCache>();
        _auditService = Substitute.For<IAuditService>();

        _googleProvider = Substitute.For<IExternalAuthProvider>();
        _googleProvider.Name.Returns("Google");

        var encryptionService = Substitute.For<ISecretEncryptionService>();
        encryptionService.Encrypt(Arg.Any<string>()).Returns(call => $"enc:{call.Arg<string>()}");
        encryptionService.Decrypt(Arg.Any<string>()).Returns(call => call.Arg<string>()["enc:".Length..]);

        _sut = new ProviderConfigService(
            _dbContext,
            encryptionService,
            [_googleProvider],
            _hybridCache,
            _auditService,
            new FakeTimeProvider(new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero)),
            Substitute.For<ILogger<ProviderConfigService>>());
    }

    public void Dispose()
    {
        _requestAborted.Dispose();
        _dbContext.Dispose();
    }

    private async Task SeedGoogleConfigAsync()
    {
        _dbContext.ExternalProviderConfigs.Add(new ExternalProviderConfig
        {
            Id = Guid.NewGuid(),
            Provider = "Google",
            IsEnabled = true,
            EncryptedClientId = "enc:client-id",
            EncryptedClientSecret = "enc:client-secret",
            CreatedAt = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        await _dbContext.SaveChangesAsync();
    }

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

    #region Upsert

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
