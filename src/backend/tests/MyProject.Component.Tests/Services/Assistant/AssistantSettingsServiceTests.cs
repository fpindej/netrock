using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Assistant.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MyProject.Infrastructure.Features.Authentication.Models;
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
        _tenant.Current.Returns(TenantScope.SingleTenant);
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
            _connection, _encryption, _cache, _user, _tenant, NullLogger<AssistantSettingsService>.Instance);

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
        Assert.True((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal(replacement, _connection.Settings?.ApiKey);

        var revoke = new AssistantConfigurationInput { Revision = await RevisionAsync(), Revoke = true };
        Assert.True((await sut.ConfigureAsync(_callerId, revoke, CancellationToken.None)).IsSuccess);
        Assert.Null(row.EncryptedKey);
        Assert.False(await sut.IsTurnedOnAsync(CancellationToken.None));
        Assert.False((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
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

    private static AssistantQuestionInput Question(string provider, string model) =>
        new("Help", "en", null) { Provider = provider, Model = model };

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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ModelPermissions_FilterBothCatalogsAndBlockDirectReservationsBeforeCharging(bool premium, bool restricted)
    {
        var sut = CreateSut(MultiProvider(personal: true));
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.PersonalKeys).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.Premium).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.Restricted).Returns(true);
        await SelectAsync(sut, "Gateway", "both", "gateway-key");
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);

        // Warm the credential cache as an unrestricted caller, then narrow the grants.
        Assert.Equal("both", (await sut.GetStatusAsync(default)).Model);
        _user.HasPermission(AppPermissions.Assistant.Premium).Returns(premium);
        _user.HasPermission(AppPermissions.Assistant.Restricted).Returns(restricted);
        var status = await sut.GetStatusAsync(default);
        var allowed = new List<string> { "standard" };
        if (premium) allowed.Add("premium");
        if (restricted) allowed.Add("restricted");
        if (premium && restricted) allowed.Add("both");
        Assert.Equal(allowed, status.Models!["Gateway"]);
        Assert.Equal(allowed, status.PersonalModels!["Gateway"]);
        Assert.Equal(premium && restricted ? "both" : "standard", status.Model);

        foreach (var model in new[] { "standard", "premium", "restricted", "both", "STANDARD", "unknown" }.Except(allowed))
        {
            var result = await sut.ReserveAsync(Question("Gateway", model), default);
            Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
            Assert.Null(_connection.Settings);
        }
        if (!premium || !restricted)
        {
            Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(default)).Error);
        }
        Assert.Empty(await _dbContext.Set<AssistantUsage>().ToListAsync());

        foreach (var model in allowed)
        {
            Assert.True((await sut.ReserveAsync(Question("Gateway", model), default)).IsSuccess);
            Assert.Equal(model, _connection.Settings?.Model);
            Assert.Equal("OpenAI", _connection.Settings?.Protocol);
        }
        Assert.Equal(allowed.Count, (await sut.GetStatusAsync(default)).UsedToday);
        Assert.Equal(allowed.Count, (await sut.GetAsync(default)).Configuration!.UsedToday);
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
        Assert.False((await sut.ReserveAsync(Question("Default", "standard"), default)).IsSuccess);
        Assert.True((await sut.ReserveAsync(default)).IsSuccess);
        Assert.Equal("gateway-secret", _connection.Settings?.ApiKey);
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
        var status = await sut.GetStatusAsync(default);
        Assert.Equal("Gateway", status.Provider);
        Assert.Equal(2, status.Models!.Count);
        Assert.True((await sut.ReserveAsync(Question("Default", "standard"), default)).IsSuccess);
        Assert.Equal("operator-override", _connection.Settings?.ApiKey);

        await SelectAsync(sut, "Default", "standard");
        Assert.True((await sut.ReserveAsync(Question("Gateway", "standard"), default)).IsSuccess);
        Assert.Equal("gateway-secret", _connection.Settings?.ApiKey);
        Assert.Equal("Gateway", _connection.Provider);
        Assert.True((await sut.ReserveAsync(default)).IsSuccess);
        Assert.Equal("operator-override", _connection.Settings?.ApiKey);

        var revoke = new AssistantConfigurationInput { Revision = await RevisionAsync(), Revoke = true };
        Assert.True((await sut.ConfigureAsync(_callerId, revoke, default)).IsSuccess);
        await SelectAsync(sut, "Gateway", "standard");
        await SelectAsync(sut, "Default", "standard");
        _dbContext.ChangeTracker.Clear();
        var after = await sut.GetStatusAsync(default);
        Assert.Equal("Gateway", after.Provider);
        Assert.DoesNotContain("Default", after.Models!.Keys);
        Assert.True((await sut.GetAsync(default)).Configuration!.CanRestoreEnvironmentKey);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(Question("Default", "standard"), default)).Error);
        Assert.Null(_connection.Settings);
        Assert.True((await sut.ReserveAsync(Question("Gateway", "standard"), default)).IsSuccess);
        Assert.Equal("gateway-secret", _connection.Settings?.ApiKey);
        Assert.Equal(4, (await sut.GetStatusAsync(default)).UsedToday);
    }

    [Theory]
    [InlineData("https://changed.test", "OpenAI")]
    [InlineData("https://gateway.test", "Anthropic")]
    public async Task RetainedKey_ChangedDestinationOrProtocol_InvalidatesCachedStatusAndReservation(string url, string protocol)
    {
        var options = MultiProvider();
        var sut = CreateSut(options);
        await SelectAsync(sut, "Gateway", "standard", "gateway-secret");
        await SelectAsync(sut, "Default", "standard");
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        Assert.Contains("Gateway", (await sut.GetStatusAsync(default)).Models!.Keys);

        options.Providers["Gateway"] = new AssistantDestination { BaseUrl = url, Protocol = protocol, Models = ["standard"] };

        Assert.DoesNotContain("Gateway", (await sut.GetStatusAsync(default)).Models!.Keys);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(Question("Gateway", "standard"), default)).Error);
        Assert.Null(_connection.Settings);
        Assert.Empty(await _dbContext.Set<AssistantUsage>().ToListAsync());
    }

    [Fact]
    public async Task PersonalKey_StaleOrRevokedRevision_NeverFallsBackToDeploymentOrCharges()
    {
        var options = MsOptions.Create(MultiProvider(personal: true));
        var personal = new AssistantPersonalKeyService(_dbContext, _user, _tenant, _account.Accessor, options, _encryption, _auditService);
        var sut = new AssistantSettingsService(_dbContext, options, _auditService, _timeProvider, _connection,
            _encryption, _cache, _user, _tenant, NullLogger<AssistantSettingsService>.Instance, personal);
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.PersonalKeys).Returns(true);
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        Assert.True((await personal.SaveAsync("Default", "private-key", Guid.Empty, default)).IsSuccess);
        var revision = (await _dbContext.Set<AssistantPersonalKey>().SingleAsync()).Revision;
        var request = Question("Default", "standard") with { PersonalKeyRevision = revision };
        var stale = request with { PersonalKeyRevision = Guid.NewGuid() };

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(stale, default)).Error);
        Assert.Null(_connection.Settings);
        Assert.Empty(await _dbContext.Set<AssistantUsage>().ToListAsync());
        Assert.True((await sut.ReserveAsync(request, default)).IsSuccess);
        Assert.Equal("private-key", _connection.Settings?.ApiKey);
        Assert.True((await _account.RunAsync(() => personal.RevokeAsync(revision, default))).IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(default));
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(request, default)).Error);
        Assert.Null(_connection.Settings);
        Assert.Equal(1, (await sut.GetStatusAsync(default)).UsedToday);
        Assert.True((await sut.ReserveAsync(Question("Default", "standard"), default)).IsSuccess);
        Assert.Equal("environment-only", _connection.Settings?.ApiKey);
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
            _encryption, _cache, _user, _tenant, NullLogger<AssistantSettingsService>.Instance, personal);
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
        Assert.True((await sut.ReserveAsync(Question("Default", "standard"), default)).IsSuccess);
        Assert.True(await sut.IsTurnedOnAsync(default));

        Assert.True((await SetPersonalKeysAsync(sut, false)).IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(default));
    }

    [Fact]
    public async Task PersonalKeysSwitch_RapidOffOn_StopsInFlightPersonalAnswerAndAuditsWithoutSecrets()
    {
        var (sut, personal) = PersonalOnly(true);
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        Assert.True((await personal.SaveAsync("Default", "private-key", Guid.Empty, default)).IsSuccess);
        var revision = (await _dbContext.Set<AssistantPersonalKey>().SingleAsync()).Revision;
        var request = Question("Default", "standard") with { PersonalKeyRevision = revision };
        Assert.True((await sut.ReserveAsync(request, default)).IsSuccess);
        Assert.True(await sut.IsTurnedOnAsync(default));

        Assert.True((await SetPersonalKeysAsync(sut, false)).IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(default));
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.ReserveAsync(request, default)).Error);
        Assert.False((await sut.GetStatusAsync(default)).IsAvailable);
        Assert.Single(await _dbContext.Set<AssistantPersonalKey>().ToListAsync());

        Assert.True((await SetPersonalKeysAsync(sut, true)).IsSuccess);
        Assert.False(await sut.IsTurnedOnAsync(default));
        Assert.True((await sut.ReserveAsync(request, default)).IsSuccess);
        Assert.True(await sut.IsTurnedOnAsync(default));
        Assert.Equal("private-key", _connection.Settings?.ApiKey);

        var audits = _auditService.ReceivedCalls()
            .Where(call => Equals(call.GetArguments()[0], AuditActions.AdminConfigureAssistant))
            .Select(call => call.GetArguments()[4]?.ToString() ?? string.Empty).ToList();
        Assert.Equal(2, audits.Count);
        Assert.Contains("\"personalKeys\":\"disabled\"", audits[0]);
        Assert.Contains("\"personalKeys\":\"enabled\"", audits[1]);
        Assert.All(audits, metadata => Assert.DoesNotContain("private-key", metadata));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task PersonalKeysSwitch_StoredOnNeverOverridesServerPolicy(bool? allow, bool optIn)
    {
        var (allowed, saved) = PersonalOnly(true);
        Assert.True((await allowed.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        Assert.True((await SetPersonalKeysAsync(allowed, true)).IsSuccess);
        Assert.True((await saved.SaveAsync("Default", "private-key", Guid.Empty, default)).IsSuccess);
        var revision = (await _dbContext.Set<AssistantPersonalKey>().SingleAsync()).Revision;
        Assert.True((await _dbContext.Set<AssistantSetting>().SingleAsync()).PersonalKeysEnabled);
        var (sut, personal) = PersonalOnly(allow, optIn);

        var settings = await sut.GetAsync(default);
        Assert.False(settings.Configuration!.PersonalKeysEnabled);
        Assert.False(settings.Configuration.CanEnablePersonalKeys);
        Assert.Equal(AssistantAvailability.NotConfigured, settings.Availability);
        Assert.False((await sut.GetStatusAsync(default)).IsAvailable);
        Assert.False((await _account.RunAsync(() => personal.ListAsync(default))).Value.Allowed);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable,
            (await personal.SaveAsync("Default", "private-key", Guid.Empty, default)).Error);
        Assert.Equal(ErrorMessages.Assistant.InvalidConfiguration, (await SetPersonalKeysAsync(sut, true)).Error);
        Assert.Null(await personal.ResolveAsync("Default", "standard", revision, default));
        Assert.False(await personal.IsCurrentAsync("Default", revision, default));
        Assert.Equal(ErrorMessages.Assistant.NotAvailable,
            (await sut.ReserveAsync(Question("Default", "standard") with { PersonalKeyRevision = revision }, default)).Error);
        Assert.True((await _account.RunAsync(() => personal.RevokeAsync(revision, default))).IsSuccess);
    }

    [Fact]
    public async Task PersonalKeysSwitch_UnsetWithOptIn_StartsOffAndAllowsPersonalOnlyEnable()
    {
        var (sut, personal) = PersonalOnly(null, optIn: true);
        Assert.Equal(ErrorMessages.Assistant.NotConfigured, (await sut.SetEnabledAsync(_callerId, true, default)).Error);
        Assert.False((await sut.GetAsync(default)).Configuration!.PersonalKeysEnabled);

        Assert.True((await SetPersonalKeysAsync(sut, true)).IsSuccess);
        Assert.True((await sut.SetEnabledAsync(_callerId, true, default)).IsSuccess);
        Assert.True((await personal.SaveAsync("Default", "private-key", Guid.Empty, default)).IsSuccess);
        var models = (await sut.GetStatusAsync(default)).PersonalModels;
        Assert.NotNull(models);
        Assert.Equal(["standard"], models["Default"]);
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
        Assert.False((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        var rotate = new AssistantConfigurationInput { Revision = await RevisionAsync(), ApiKey = "gateway-only" };
        Assert.True((await sut.ConfigureAsync(_callerId, rotate, CancellationToken.None)).IsSuccess);
        Assert.True((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal("https://gateway.test", _connection.Settings?.BaseUrl);
        Assert.Equal("approved", _connection.Settings?.Model);
        Assert.Equal("gateway-only", _connection.Settings?.ApiKey);
        options.Providers["Gateway"] = new AssistantDestination { BaseUrl = "https://changed.test", Models = ["approved"] };
        Assert.False((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
    }

    public static TheoryData<string> NonPlatformScopes => ["single", "system", "tenant", "unresolved", "account"];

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
            _ => TenantScope.SingleTenant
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
    public async Task Reserve_BothDailyBudgetsAndScope_AreEnforcedBeforeDispatch()
    {
        var sut = CreateSut();
        var limits = new AssistantConfigurationInput { UserLimit = 1, DeploymentLimit = 2 };
        Assert.True((await sut.ConfigureAsync(_callerId, limits, CancellationToken.None)).IsSuccess);
        Assert.False((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        await sut.SetEnabledAsync(_callerId, true, CancellationToken.None);
        _tenant.Current.Returns(TenantScope.ForTenant(Guid.NewGuid()));
        Assert.False((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        _tenant.Current.Returns(TenantScope.SingleTenant);
        Assert.True((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, (await sut.ReserveAsync(CancellationToken.None)).Error);
        _user.UserId.Returns(Guid.NewGuid());
        Assert.True((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        _user.UserId.Returns(Guid.NewGuid());
        Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, (await sut.ReserveAsync(CancellationToken.None)).Error);
        Assert.Equal(2, (await sut.GetAsync(CancellationToken.None)).Configuration?.UsedToday);
        _timeProvider.Advance(TimeSpan.FromDays(1));
        Assert.True((await sut.ReserveAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal(1, (await sut.GetAsync(CancellationToken.None)).Configuration?.UsedToday);
        await _auditService.Received(3).LogAsync(AuditActions.AssistantUsage, userId: null, targetEntityType: Arg.Is<string?>(x => x == null),
            metadata: Arg.Is<string>(s => s.Contains("requests") && !s.Contains(_callerId.ToString())));
    }

    [Fact]
    public async Task Revoke_RequiresExplicitEnvironmentRestore()
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, default);
        await sut.ConfigureAsync(_callerId, new() { Revoke = true, Revision = await RevisionAsync() }, default);
        Assert.True((await sut.GetAsync(default)).Configuration?.CanRestoreEnvironmentKey);
        Assert.False((await sut.GetStatusAsync(default)).IsAvailable);
        var result = await sut.ConfigureAsync(_callerId, new() { UseEnvironmentKey = true, Revision = await RevisionAsync() }, default);
        Assert.True(result.IsSuccess);
        Assert.True((await sut.GetStatusAsync(default)).IsAvailable);
        Assert.True((await sut.ReserveAsync(default)).IsSuccess);
        Assert.Equal(Configured.ApiKey, _connection.Settings?.ApiKey);
    }

    [Fact]
    public async Task CopiedCiphertext_CannotBeUsedByAnotherProvider()
    {
        var options = new AssistantOptions
        {
            Enabled = true,
            Model = "m",
            Providers = new() { ["Other"] = new AssistantDestination { BaseUrl = "https://gateway.test", Models = ["m"] } }
        };
        var sut = CreateSut(options);
        await sut.ConfigureAsync(_callerId, new() { ApiKey = "dummy" }, default);
        await sut.SetEnabledAsync(_callerId, true, default);
        var row = await _dbContext.Set<AssistantSetting>().SingleAsync();
        row.Provider = "Other";
        row.Destination = "https://gateway.test";
        await _dbContext.SaveChangesAsync();
        Assert.False((await sut.GetStatusAsync(default)).IsAvailable);
        Assert.False((await sut.ReserveAsync(default)).IsSuccess);
    }

    [Fact]
    public async Task LimitsDoNotInterruptAnswer_ButRevokeCancelsIt()
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, default);
        var provider = new FakeAssistantProvider { WaitForCancellation = true };
        var assistant = new AssistantService(sut, provider, _tenant, _timeProvider, NullLogger<AssistantService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var answer = assistant.AskAsync(new("Help", "en", null), timeout.Token);
        await provider.Started.WaitAsync(timeout.Token);
        await sut.ConfigureAsync(_callerId, new() { UserLimit = 5, Revision = await RevisionAsync() }, default);
        Assert.True(await sut.IsTurnedOnAsync(default));
        await sut.ConfigureAsync(_callerId, new() { Revoke = true, Revision = await RevisionAsync() }, default);
        _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await answer).Error);
        Assert.True(provider.WasCancelled);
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

    [PostgresFact]
    public async Task ConcurrentReservations_CannotExceedLimit_AndDeletionRemovesOnlyPersonalUsage()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var reader = database.CreateContext();
        reader.Users.Add(new ApplicationUser { Id = _callerId });
        await reader.SaveChangesAsync();
        var sut = CreateSut(dbContext: reader);
        await sut.ConfigureAsync(_callerId, new() { UserLimit = 2, DeploymentLimit = 2 }, default);
        await sut.SetEnabledAsync(_callerId, true, default);
        var barrier = new SaveBarrier(8);
        async Task<Result> Reserve()
        {
            await using var db = database.CreateContext(barrier);
            var service = new AssistantSettingsService(db, MsOptions.Create(Configured), _auditService, _timeProvider,
                new AssistantConnection(), _encryption, _cache, _user, _tenant, NullLogger<AssistantSettingsService>.Instance);
            return await service.ReserveAsync(default);
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Reserve()));
        Assert.Equal(2, results.Count(r => r.IsSuccess));
        Assert.All(results.Where(r => r.IsFailure), r => Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, r.Error));
        var counters = reader.Set<AssistantUsage>().AsNoTracking();
        Assert.Equal(2, await counters.CountAsync(x => x.Requests == 2));
        await reader.Users.Where(x => x.Id == _callerId).ExecuteDeleteAsync();
        Assert.Equal(Guid.Empty, (await counters.SingleAsync()).Id);
    }

    private sealed class BusyCounters : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<AssistantUsage>().Any() == true)
            {
                throw new DbUpdateConcurrencyException();
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reserve_SlowerReplicaCannotResetAnAdvancedBudget(bool deployment)
    {
        var sut = CreateSut();
        await sut.SetEnabledAsync(_callerId, true, default);
        Assert.True((await sut.ReserveAsync(default)).IsSuccess);
        var counters = await _dbContext.Set<AssistantUsage>().ToListAsync();
        var tomorrow = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime).AddDays(1);
        counters.Single(row => (row.Id == Guid.Empty) == deployment).Day = tomorrow;
        await _dbContext.SaveChangesAsync();
        var before = counters.Select(row => (row.Id, row.Day, row.Requests, row.Revision)).ToArray();

        var result = await sut.ReserveAsync(default);

        Assert.Equal(ErrorMessages.Assistant.ReservationConflict, result.Error);
        Assert.Null(_connection.Settings);
        Assert.Equal(before, counters.Select(row => (row.Id, row.Day, row.Requests, row.Revision)));
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task PersistentReservationContention_ReturnsRetryableConflictWithoutCharging()
    {
        await using var db = TestDbContextFactory.Create(null, new BusyCounters());
        var sut = CreateSut(dbContext: db);
        await sut.SetEnabledAsync(_callerId, true, default);
        var result = await sut.ReserveAsync(default);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Equal(ErrorMessages.Assistant.ReservationConflict, result.Error);
        Assert.Null(_connection.Settings);
        Assert.Empty(await db.Set<AssistantUsage>().ToListAsync());
    }

    [Fact]
    public async Task UsageAudit_OnlyRecordsMilestones()
    {
        var sut = CreateSut();
        await sut.ConfigureAsync(_callerId, new() { UserLimit = 8, DeploymentLimit = 8 }, default);
        await sut.SetEnabledAsync(_callerId, true, default);
        for (var index = 0; index < 8; index++)
        {
            Assert.True((await sut.ReserveAsync(default)).IsSuccess);
        }

        var totals = _auditService.ReceivedCalls()
            .Where(call => Equals(call.GetArguments()[0], AuditActions.AssistantUsage))
            .Select(call => JsonSerializer.Deserialize<JsonElement>((string)call.GetArguments()[4]!).GetProperty("requests").GetInt32());
        Assert.Equal([1, 4, 8], totals);
    }
}
