using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Assistant.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

public class AssistantSettingsServiceTests : IDisposable
{
    private static readonly AssistantOptions Configured = new() { Enabled = true, ApiKey = "secret-key", Model = "test-model" };

    private readonly Guid _callerId = Guid.NewGuid();
    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    private readonly IUserContext _user = Substitute.For<IUserContext>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly ISecretEncryptionService _encryption = new AesGcmEncryptionService(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('x', 32) }), "assistant-provider-encryption"u8);
    private readonly AssistantConnection _connection = new();
    private readonly AccountRequest _account;

    public AssistantSettingsServiceTests()
    {
        _account = new AccountRequest(_tenant, _user);
        // A platform request: no tenant scope. Workspace reservations are covered against PostgreSQL.
        _tenant.Current.Returns(default(TenantScope));
        _user.UserId.Returns(_callerId);
    }

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose()
    {
        _cache.Dispose();
        _dbContext.Dispose();
    }

    private AssistantSettingsService CreateSut(AssistantOptions? options = null, MyProjectDbContext? dbContext = null) =>
        new(dbContext ?? _dbContext, MsOptions.Create(options ?? Configured), _auditService, _timeProvider,
            _connection, _encryption, _cache, _tenant, NullLogger<AssistantSettingsService>.Instance);

    /// <summary>Binds the connection a reservation would bind, so the in-flight check can be observed.</summary>
    private async Task BindCurrentConnectionAsync()
    {
        _dbContext.ChangeTracker.Clear();
        _connection.Revision = (await _dbContext.Set<AssistantSetting>().AsNoTracking().SingleAsync()).ConnectionRevision;
    }

    [Fact]
    public async Task Get_NoStoredSwitch_IsOffByDefault()
    {
        var settings = await CreateSut().GetAsync(CancellationToken.None);

        Assert.False(settings.IsEnabled);
        Assert.Equal(AssistantAvailability.TurnedOff, settings.Availability);
        Assert.Equal("test-model", settings.Model);
        Assert.Null(settings.UpdatedAt);
        Assert.False(await CreateSut().IsTurnedOnAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SetEnabled_On_TurnsItOnAndAudits()
    {
        var result = await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var settings = await CreateSut().GetAsync(CancellationToken.None);
        Assert.True(settings.IsEnabled);
        Assert.Equal(AssistantAvailability.Available, settings.Availability);
        Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, settings.UpdatedAt);
        await _auditService.Received(1).LogAsync(
            AuditActions.AdminEnableAssistant,
            userId: _callerId,
            metadata: JsonSerializer.Serialize(new { enabled = true, authorityScope = AuditAuthorityScopes.Platform }));
    }

    [Fact]
    public async Task SetEnabled_OnThenOff_TurnsItOffAgainAndAuditsBoth()
    {
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);

        var result = await CreateSut().SetEnabledAsync(_callerId, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(await CreateSut().IsTurnedOnAsync(CancellationToken.None));
        await _auditService.Received(1).LogAsync(AuditActions.AdminEnableAssistant,
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _auditService.Received(1).LogAsync(
            AuditActions.AdminDisableAssistant,
            userId: _callerId,
            metadata: JsonSerializer.Serialize(new { enabled = false, authorityScope = AuditAuthorityScopes.Platform }));
    }

    [Fact]
    public async Task SetEnabled_SameStateTwice_AuditsOnlyTheChange()
    {
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);

        await _auditService.Received(1).LogAsync(Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabled_OffWhenNeverSet_StoresOffAndAudits()
    {
        var result = await CreateSut().SetEnabledAsync(_callerId, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(await CreateSut().IsTurnedOnAsync(CancellationToken.None));
        await _auditService.Received(1).LogAsync(AuditActions.AdminDisableAssistant,
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetEnabled_OnWhileEnvironmentDisables_IsRefusedAndStoresNothing()
    {
        var sut = CreateSut(new AssistantOptions { Enabled = false, ApiKey = "secret-key", Model = "test-model" });

        var result = await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Assistant.DisabledByEnvironment, result.Error);
        Assert.Equal(ErrorType.Validation, result.ErrorType);
        Assert.False(await sut.IsTurnedOnAsync(CancellationToken.None));
        Assert.Empty(_auditService.ReceivedCalls());
    }

    [Fact]
    public async Task SetEnabled_OnWithoutProviderConfig_IsRefused()
    {
        var sut = CreateSut(new AssistantOptions { Enabled = true, Model = "test-model" });

        var result = await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotConfigured, result.Error);
        Assert.False(await sut.IsTurnedOnAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SetEnabled_OffWhileEnvironmentDisables_IsAllowed()
    {
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);
        var sut = CreateSut(new AssistantOptions { Enabled = false });

        var result = await sut.SetEnabledAsync(_callerId, false, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Get_EnvironmentDisabled_WinsOverAStoredOnSwitch()
    {
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);

        var settings = await CreateSut(new AssistantOptions { Enabled = false, ApiKey = "k", Model = "m" })
            .GetAsync(CancellationToken.None);

        Assert.True(settings.IsEnabled);
        Assert.Equal(AssistantAvailability.DisabledByEnvironment, settings.Availability);
    }

    [Fact]
    public async Task Get_NotConfigured_WinsOverAStoredOnSwitch()
    {
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);

        var settings = await CreateSut(new AssistantOptions { Enabled = true }).GetAsync(CancellationToken.None);

        Assert.Equal(AssistantAvailability.NotConfigured, settings.Availability);
        Assert.Null(settings.Model);
    }

    [Fact]
    public async Task Read_WhenTheDatabaseFails_FailsClosed()
    {
        await CreateSut().SetEnabledAsync(_callerId, true, CancellationToken.None);
        var broken = TestDbContextFactory.Create();
        await broken.DisposeAsync();
        var sut = CreateSut(dbContext: broken);

        Assert.False(await sut.IsTurnedOnAsync(CancellationToken.None));
        var settings = await sut.GetAsync(CancellationToken.None);
        Assert.False(settings.IsEnabled);
        Assert.Equal(AssistantAvailability.TurnedOff, settings.Availability);
    }

    private async Task<Guid> RevisionAsync() =>
        (await CreateSut().GetAsync(CancellationToken.None)).Configuration!.Revision;

    [Fact]
    public async Task RotateAndRevoke_EncryptsAndNeverFallsBackToEnvironment()
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);
        var revision = await RevisionAsync();
        const string replacement = "dummy-rotation-key";
        var update = new AssistantConfigurationInput { Revision = revision, ApiKey = replacement };
        Assert.True((await sut.ConfigureAsync(_callerId, update, CancellationToken.None)).IsSuccess);
        Assert.Equal(ErrorMessages.Assistant.ConfigurationConflict, (await sut.ConfigureAsync(_callerId, update, CancellationToken.None)).Error);
        var row = await _dbContext.Set<AssistantSetting>().SingleAsync();
        Assert.NotNull(row.EncryptedKey);
        Assert.DoesNotContain(replacement, row.EncryptedKey);
        Assert.DoesNotContain(replacement, JsonSerializer.Serialize(await sut.GetAsync(CancellationToken.None)));
        Assert.Equal(replacement, JsonSerializer.Deserialize<JsonElement>(_encryption.Decrypt(row.EncryptedKey))
            .GetProperty("Key").GetString());
        await BindCurrentConnectionAsync();
        Assert.True(await sut.IsTurnedOnAsync(CancellationToken.None));

        var revoke = new AssistantConfigurationInput { Revision = await RevisionAsync(), Revoke = true };
        Assert.True((await sut.ConfigureAsync(_callerId, revoke, CancellationToken.None)).IsSuccess);
        row = await _dbContext.Set<AssistantSetting>().AsNoTracking().SingleAsync();
        Assert.Null(row.EncryptedKey);
        Assert.NotNull(row.Destination);
        Assert.False(await sut.IsTurnedOnAsync(CancellationToken.None));
        Assert.Equal(AssistantAvailability.NotConfigured, (await sut.GetAsync(CancellationToken.None)).Availability);
        foreach (var call in _auditService.ReceivedCalls())
        {
            Assert.DoesNotContain(replacement, call.GetArguments()[4]?.ToString() ?? string.Empty);
        }
    }

    private static AssistantOptions MultiProvider(bool personal = false) => new()
    {
        Enabled = true,
        AllowPersonalKeys = personal,
        ApiKey = "environment-only",
        Model = "standard",
        Providers = new()
        {
            ["Gateway"] = new AssistantDestination
            {
                BaseUrl = "https://gateway.test",
                Protocol = "OpenAI",
                Models = ["standard", "premium", "restricted", "both"],
                PremiumModels = ["premium", "both"],
                RestrictedModels = ["restricted", "both"]
            }
        }
    };

    private async Task SelectAsync(AssistantSettingsService sut, string provider, string model, string? key = null)
    {
        var selection = new AssistantConfigurationInput
        {
            Provider = provider,
            Model = model,
            Revision = (await sut.GetAsync(default)).Configuration!.Revision
        };
        Assert.True((await sut.ConfigureAsync(_callerId, selection, default)).IsSuccess);
        if (key is not null)
        {
            var rotate = new AssistantConfigurationInput
            {
                ApiKey = key,
                Revision = (await sut.GetAsync(default)).Configuration!.Revision
            };
            Assert.True((await sut.ConfigureAsync(_callerId, rotate, default)).IsSuccess);
        }
    }

    [Fact]
    public async Task RevokeOtherProvider_LeavesDefaultUnchangedAndSuppressesEnvironmentFallback()
    {
        var sut = CreateSut(MultiProvider());
        await SelectAsync(sut, "Default", "standard", "operator-override");
        await SelectAsync(sut, "Gateway", "standard", "gateway-secret");
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        var config = (await sut.GetAsync(default)).Configuration!;
        Assert.Equal(["Default", "Gateway"], config.KeyProviders!);
        var revoke = new AssistantConfigurationInput { Revision = config.Revision, Provider = "Default", Revoke = true };
        Assert.True((await sut.ConfigureAsync(_callerId, revoke, default)).IsSuccess);
        _dbContext.ChangeTracker.Clear();
        var after = (await sut.GetAsync(default)).Configuration!;
        Assert.Equal("Gateway", after.Provider);
        Assert.Equal(["Gateway"], after.KeyProviders!);
        Assert.False(after.CanRestoreEnvironmentKey);
    }

    [Fact]
    public async Task SwitchProviders_PreservesIndependentCredentialsAndRevocationAcrossDefaultChanges()
    {
        var sut = CreateSut(MultiProvider());
        await SelectAsync(sut, "Default", "standard", "operator-override");
        await SelectAsync(sut, "Gateway", "standard", "gateway-secret");
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        _dbContext.ChangeTracker.Clear();
        var stored = await _dbContext.Set<AssistantSetting>().SingleAsync();
        Assert.NotNull(stored.OtherConnections);
        Assert.DoesNotContain("operator-override", stored.OtherConnections);
        Assert.DoesNotContain("gateway-secret", stored.EncryptedKey!);
        Assert.Equal(["Default", "Gateway"], (await sut.GetAsync(default)).Configuration!.KeyProviders!);

        // Revoke the Default credential while Default is the selected provider.
        await SelectAsync(sut, "Default", "standard");
        var revoke = new AssistantConfigurationInput { Revision = await RevisionAsync(), Revoke = true };
        Assert.True((await sut.ConfigureAsync(_callerId, revoke, default)).IsSuccess);
        await SelectAsync(sut, "Gateway", "standard");
        await SelectAsync(sut, "Default", "standard");
        _dbContext.ChangeTracker.Clear();
        var after = (await sut.GetAsync(default)).Configuration!;
        Assert.Equal(["Gateway"], after.KeyProviders!);
        Assert.True(after.CanRestoreEnvironmentKey);
    }

    private (AssistantSettingsService Sut, AssistantPersonalKeyService Personal) PersonalOnly(bool? allow, bool optIn = false)
    {
        var options = MsOptions.Create(new AssistantOptions
        {
            Enabled = true,
            AllowPersonalKeys = allow,
            AllowPersonalKeyOptIn = optIn,
            Model = "standard"
        });
        var personal = new AssistantPersonalKeyService(_dbContext, _user, _tenant, _account.Accessor, options, _encryption, _auditService);
        var sut = new AssistantSettingsService(_dbContext, options, _auditService, _timeProvider, _connection,
            _encryption, _cache, _tenant, NullLogger<AssistantSettingsService>.Instance, personal);
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.PersonalKeys).Returns(true);
        return (sut, personal);
    }

    private async Task<Result> SetPersonalKeysAsync(AssistantSettingsService sut, bool enabled) =>
        await sut.ConfigureAsync(_callerId, new AssistantConfigurationInput
        {
            PersonalKeysEnabled = enabled,
            Revision = (await sut.GetAsync(default)).Configuration!.Revision
        }, default);

    [Fact]
    public async Task PersonalKeysSwitch_Off_StopsInFlightDeploymentAnswer()
    {
        var sut = CreateSut(new AssistantOptions
        {
            Enabled = true,
            AllowPersonalKeys = true,
            ApiKey = "shared-key",
            Model = "standard"
        });
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        await BindCurrentConnectionAsync();
        Assert.True(await sut.IsTurnedOnAsync(default));

        Assert.True((await SetPersonalKeysAsync(sut, false)).IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(default));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task PersonalKeysSwitch_StoredOnNeverOverridesServerPolicy(bool? allow, bool optIn)
    {
        var (allowed, _) = PersonalOnly(true);
        Assert.True((await allowed.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        Assert.True((await SetPersonalKeysAsync(allowed, true)).IsSuccess);
        var revision = Guid.NewGuid();
        _dbContext.Add(new AssistantPersonalKey { UserId = _callerId, Provider = "Default", Revision = revision, EncryptedKey = "sealed" });
        await _dbContext.SaveChangesAsync();
        Assert.True((await _dbContext.Set<AssistantSetting>().SingleAsync()).PersonalKeysEnabled);
        var (sut, personal) = PersonalOnly(allow, optIn);

        var settings = await sut.GetAsync(default);
        Assert.False(settings.Configuration!.PersonalKeysEnabled);
        Assert.False(settings.Configuration.CanEnablePersonalKeys);
        Assert.Equal(AssistantAvailability.NotConfigured, settings.Availability);
        Assert.False((await _account.RunAsync(() => personal.ListAsync(default))).Value.Allowed);
        Assert.Equal(ErrorMessages.Assistant.InvalidConfiguration, (await SetPersonalKeysAsync(sut, true)).Error);
        Assert.True((await _account.RunAsync(() => personal.RevokeAsync(revision, default))).IsSuccess);
    }

    [Fact]
    public async Task PersonalKeysSwitch_UnsetWithOptIn_StartsOffAndAllowsPersonalOnlyEnable()
    {
        var (sut, _) = PersonalOnly(null, optIn: true);
        Assert.Equal(ErrorMessages.Assistant.NotConfigured, (await sut.SetEnabledAsync(_callerId, true, default)).Error);
        Assert.False((await sut.GetAsync(default)).Configuration!.PersonalKeysEnabled);

        Assert.True((await SetPersonalKeysAsync(sut, true)).IsSuccess);
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        var settings = await sut.GetAsync(default);
        Assert.True(settings.Configuration!.PersonalKeysEnabled);
        Assert.Equal(AssistantAvailability.Available, settings.Availability);
    }

    [Fact]
    public async Task ProviderChange_DoesNotReuseAnotherCredentialAndRejectsUnapprovedModelOrDestination()
    {
        var options = new AssistantOptions
        {
            Enabled = true,
            Model = "m",
            ApiKey = "default-only",
            Providers = new() { ["Gateway"] = new AssistantDestination { BaseUrl = "https://gateway.test", Models = ["approved"] } }
        };
        var sut = CreateSut(options);
        await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);
        var revision = await RevisionAsync();
        foreach (var (provider, model) in new[] { ("Gateway", "other"), ("https://unknown.test", "approved") })
        {
            var invalid = new AssistantConfigurationInput { Revision = revision, Provider = provider, Model = model };
            Assert.False((await sut.ConfigureAsync(_callerId, invalid, CancellationToken.None)).IsSuccess);
        }

        var valid = new AssistantConfigurationInput { Revision = revision, Provider = "Gateway", Model = "approved" };
        Assert.True((await sut.ConfigureAsync(_callerId, valid, CancellationToken.None)).IsSuccess);
        // The Default credential stays with Default: the newly selected Gateway has none until one is saved.
        Assert.Equal(["Default"], (await sut.GetAsync(CancellationToken.None)).Configuration!.KeyProviders!);
        var rotate = new AssistantConfigurationInput { Revision = await RevisionAsync(), ApiKey = "gateway-only" };
        Assert.True((await sut.ConfigureAsync(_callerId, rotate, CancellationToken.None)).IsSuccess);
        _dbContext.ChangeTracker.Clear();
        var row = await _dbContext.Set<AssistantSetting>().SingleAsync();
        Assert.Equal(("Gateway", "approved", "https://gateway.test"), (row.Provider, row.Model, row.Destination));
        var credential = JsonSerializer.Deserialize<JsonElement>(_encryption.Decrypt(row.EncryptedKey!));
        Assert.Equal(("Gateway", "https://gateway.test", "gateway-only"), (credential.GetProperty("Provider").GetString(),
            credential.GetProperty("Destination").GetString(), credential.GetProperty("Key").GetString()));
    }

    public static TheoryData<string> NonPlatformScopes => ["system", "tenant", "unresolved", "account"];

    [Theory]
    [InlineData("platform")]
    [InlineData("account")]
    [InlineData("unresolved")]
    [InlineData("system")]
    public async Task ReserveAndStatus_OutsideAWorkspace_AreUnavailableAndChargeNothing(string scope)
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);
        _tenant.Current.Returns(scope switch
        {
            "system" => TenantScope.System,
            "account" => TenantScope.Account,
            "platform" => TenantScope.Platform,
            _ => default
        });
        var question = new AssistantQuestionInput("Help", "en", null) { Provider = "Default", Model = Configured.Model };

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(question, CancellationToken.None)).Error);
        Assert.Null(_connection.Settings);
        Assert.False((await sut.GetStatusAsync(CancellationToken.None)).IsAvailable);
        Assert.False(await _dbContext.Set<AssistantUsage>().AnyAsync());
    }

    [Theory]
    [MemberData(nameof(NonPlatformScopes))]
    public async Task ReserveConnectionTest_OutsidePlatformRequest_IsUnavailableAndReservesNothing(string scope)
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);
        _tenant.Current.Returns(scope switch
        {
            "system" => TenantScope.System,
            "tenant" => TenantScope.ForTenant(Guid.NewGuid()),
            "account" => TenantScope.Account,
            "unresolved" => default,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        });

        var result = await sut.ReserveConnectionTestAsync(CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Null(_connection.Settings);
        Assert.False(await _dbContext.Set<AssistantUsage>().AnyAsync());
    }

    [Fact]
    public async Task ReserveConnectionTest_PlatformRequestWithoutPlatformAccess_IsUnavailableAndReservesNothing()
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);
        _tenant.Current.Returns(TenantScope.Platform);

        var result = await sut.ReserveConnectionTestAsync(CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Null(_connection.Settings);
        Assert.False(await _dbContext.Set<AssistantUsage>().AnyAsync());
    }

    [Fact]
    public async Task Revoke_RequiresExplicitEnvironmentRestore()
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, default);
        await sut.ConfigureAsync(_callerId, new() { Revoke = true, Revision = await RevisionAsync() }, default);
        Assert.True((await sut.GetAsync(default)).Configuration?.CanRestoreEnvironmentKey);
        Assert.Equal(AssistantAvailability.NotConfigured, (await sut.GetAsync(default)).Availability);
        var result = await sut.ConfigureAsync(_callerId, new() { UseEnvironmentKey = true, Revision = await RevisionAsync() }, default);
        Assert.True(result.IsSuccess);
        _dbContext.ChangeTracker.Clear();
        var row = await _dbContext.Set<AssistantSetting>().SingleAsync();
        Assert.Null(row.Destination);
        Assert.Null(row.EncryptedKey);
        Assert.Equal(AssistantAvailability.Available, (await sut.GetAsync(default)).Availability);
    }

    [Fact]
    public async Task LimitsDoNotInterruptAnswer_ButRevokeStopsIt()
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, default);
        await BindCurrentConnectionAsync();
        Assert.True((await sut.ConfigureAsync(_callerId, new() { UserLimit = 5, Revision = await RevisionAsync() }, default)).IsSuccess);
        Assert.True(await sut.IsTurnedOnAsync(default));
        Assert.True((await sut.ConfigureAsync(_callerId, new() { Revoke = true, Revision = await RevisionAsync() }, default)).IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(default));
    }

    private sealed class SaveBarrier(int participants) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _remaining = participants;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _ready.TrySetResult();
            }
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }
    }

    [PostgresFact]
    public async Task ConcurrentConfiguration_FirstInsertAndSameRevision_HaveExactlyOneWinner()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var reader = database.CreateContext();
        foreach (var limit in new[] { 10, 15 })
        {
            var revision = (await CreateSut(dbContext: reader).GetAsync(default)).Configuration!.Revision;
            var barrier = new SaveBarrier(2);
            async Task<Result> Write(int value)
            {
                await using var db = database.CreateContext(barrier);
                return await CreateSut(dbContext: db).ConfigureAsync(_callerId, new() { UserLimit = value, Revision = revision }, default);
            }
            var results = await Task.WhenAll(Write(limit), Write(limit + 1));
            Assert.Single(results, r => r.IsSuccess);
            Assert.Single(results, r => r.Error == ErrorMessages.Assistant.ConfigurationConflict && r.ErrorType == ErrorType.Conflict);
        }
    }

    [PostgresFact]
    public async Task ConcurrentPersonalKeySwitch_SameRevision_HasExactlyOneWinner()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var reader = database.CreateContext();
        var options = MultiProvider(personal: true);
        var revision = (await CreateSut(options, reader).GetAsync(default)).Configuration!.Revision;
        var barrier = new SaveBarrier(2);
        async Task<Result> Write(bool enabled)
        {
            await using var db = database.CreateContext(barrier);
            return await CreateSut(options, db).ConfigureAsync(_callerId,
                new() { PersonalKeysEnabled = enabled, Revision = revision }, default);
        }

        var results = await Task.WhenAll(Write(false), Write(true));

        Assert.Single(results, r => r.IsSuccess);
        Assert.Single(results, r => r.Error == ErrorMessages.Assistant.ConfigurationConflict && r.ErrorType == ErrorType.Conflict);
        await using var check = database.CreateContext();
        var stored = await CreateSut(options, check).GetAsync(default);
        Assert.Equal(results[1].IsSuccess, stored.Configuration!.PersonalKeysEnabled);
    }

}
