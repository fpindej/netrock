using System.Text.Json;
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

    public void Dispose() => _dbContext.Dispose();

    private AssistantSettingsService CreateSut(AssistantOptions? options = null, MyProjectDbContext? dbContext = null) =>
        new(dbContext ?? _dbContext, MsOptions.Create(options ?? Configured), _auditService, _timeProvider,
            NullLogger<AssistantSettingsService>.Instance);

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
}
