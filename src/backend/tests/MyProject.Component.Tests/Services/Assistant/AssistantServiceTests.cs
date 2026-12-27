using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Directory;
using Microsoft.Extensions.Time.Testing;
using MyProject.Shared;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>
/// The dispatch, streaming and switch-watch rules of an admitted workspace question. Live grants, reservations and
/// row security are covered against PostgreSQL in <c>WorkspaceAssistantPostgresTests</c>.
/// </summary>
public sealed class AssistantServiceTests : IDisposable
{
    private const string Question = "How do I turn on two-factor authentication?";

    private static readonly AssistantOptions Configured = new() { Enabled = true, ApiKey = "secret-key", Model = "test-model" };

    private readonly IAssistantSettingsService _settings = Substitute.For<IAssistantSettingsService>();
    private readonly FakeAssistantProvider _provider = new();
    private readonly CapturingLogger<AssistantService> _logger = new();
    private readonly ITenantContext _tenantContext = Substitute.For<ITenantContext>();
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly MyProjectDbContext _db = TestDbContextFactory.Create();
    private readonly Guid _workspace = Guid.NewGuid();
    private readonly WorkspaceAssistantAccess _access;

    public AssistantServiceTests()
    {
        var account = Guid.NewGuid();
        _tenantContext.Current.Returns(TenantScope.ForTenant(_workspace));
        var admission = new WorkspaceAdmission();
        admission.Bind(new WorkspaceAuthority(_workspace, "A", account, Guid.NewGuid(), false, 0, FrozenSet<Guid>.Empty,
            new[] { AppPermissions.Assistant.Use }.ToFrozenSet()));
        var context = new DefaultHttpContext();
        context.Features.Set(new ValidatedSession(account, Guid.NewGuid(), HashHelper.Sha256("stamp")));
        var user = Substitute.For<IUserContext>();
        user.UserId.Returns(account);
        _access = new WorkspaceAssistantAccess(_db, _tenantContext, admission, Accessor(context),
            user, _timeProvider, MsOptions.Create(Configured), MsOptions.Create(new AssistantHistoryOptions()));
    }

    public void Dispose() => _db.Dispose();

    // A substitute, not HttpContextAccessor, whose async-local context would not reach the test method.
    private static IHttpContextAccessor Accessor(HttpContext context)
    {
        var http = Substitute.For<IHttpContextAccessor>();
        http.HttpContext.Returns(context);
        return http;
    }

    private AssistantService CreateSut(AssistantOptions? options = null)
    {
        var config = options ?? Configured;
        _settings.GetAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var on = await _settings.IsTurnedOnAsync(call.Arg<CancellationToken>());
            return new AssistantSettingsOutput(on, AssistantAvailabilityRules.Resolve(config.Enabled, config.IsConfigured, on), config.Model, null);
        });
        _settings.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var settings = await _settings.GetAsync(call.Arg<CancellationToken>());
            return settings.Availability == AssistantAvailability.Available
                ? new AssistantStatusOutput(true, settings.Model) : new AssistantStatusOutput(false, null);
        });
        _settings.ReserveAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>()).Returns(async call =>
            (await _settings.GetAsync(call.Arg<CancellationToken>())).Availability == AssistantAvailability.Available
                ? Result.Success() : Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound));
        return new(_settings, _provider, _tenantContext, _timeProvider, _logger, workspace: _access);
    }

    /// <summary>Every scope but the admitted workspace, including account and platform requests.</summary>
    public static TheoryData<string> UnsupportedScopes => ["unresolved", "system", "account", "platform", "other-workspace"];

    private void UseScope(string scope) => _tenantContext.Current.Returns(scope switch
    {
        "system" => TenantScope.System,
        "account" => TenantScope.Account,
        "platform" => TenantScope.Platform,
        "other-workspace" => TenantScope.ForTenant(Guid.NewGuid()),
        _ => default
    });

    private static AssistantQuestionInput Input(string? routeLabel = "Settings") =>
        new(Question, "cs", routeLabel) { Provider = "Default", Model = "test-model" };

    private void SwitchOn() => _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true);

    public static TheoryData<string> NonPlatformScopes => ["system", "tenant", "unresolved", "account"];

    [Theory]
    [MemberData(nameof(NonPlatformScopes))]
    public async Task TestConnection_OutsidePlatformRequest_NeverReservesOrCallsProvider(string scope)
    {
        SwitchOn();
        var sut = CreateSut();
        _tenantContext.Current.Returns(scope switch
        {
            "system" => TenantScope.System,
            "tenant" => TenantScope.ForTenant(Guid.NewGuid()),
            "account" => TenantScope.Account,
            "unresolved" => default,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        });

        var result = await sut.TestConnectionAsync(CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        await _settings.DidNotReceive().ReserveConnectionTestAsync(Arg.Any<CancellationToken>());
        await _settings.DidNotReceive().ReserveAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
        Assert.Empty(_provider.Prompts);
    }

    [Fact]
    public async Task TestConnection_PlatformRequest_SendsOnlyTheFixedPromptAndDiscardsTheReply()
    {
        SwitchOn();
        var sut = CreateSut();
        _tenantContext.Current.Returns(TenantScope.Platform);
        _settings.ReserveConnectionTestAsync(Arg.Any<CancellationToken>()).Returns(Result.Success());

        var result = await sut.TestConnectionAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        var prompt = Assert.Single(_provider.Prompts);
        Assert.Equal(AssistantPromptBuilder.SystemPrompt, prompt.SystemPrompt);
        Assert.DoesNotContain("inspect jobs", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Equal("Locale: en\nQuestion:\nHow do I open Settings?", prompt.UserMessage);
        await _settings.DidNotReceive().ReserveAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TestConnection_RefusedReservation_NeverCallsProvider()
    {
        SwitchOn();
        var sut = CreateSut();
        _tenantContext.Current.Returns(TenantScope.Platform);
        _settings.ReserveConnectionTestAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden));

        var result = await sut.TestConnectionAsync(CancellationToken.None);

        Assert.Equal(ErrorMessages.Auth.InsufficientPermissions, result.Error);
        Assert.Equal(ErrorType.Forbidden, result.ErrorType);
        Assert.Empty(_provider.Prompts);
    }

    [Fact]
    public async Task Stream_BurstWithinInterval_OnlyReadsSwitchAtStartAndFinish()
    {
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true, false);
        _provider.Fragments = Enumerable.Repeat("x", 500).ToArray();
        var count = 0;

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None, (_, _) =>
        {
            count++;
            return Task.CompletedTask;
        });

        Assert.Equal(500, count);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        await _settings.Received(2).IsTurnedOnAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stream_NormalizesAndCapsAcrossFragments()
    {
        SwitchOn();
        _provider.Fragments = ["  A\r", "\n\aB ", new string('x', 8000), "overflow"];
        _provider.Result = Result<AssistantCompletion>.Success(
            new AssistantCompletion(string.Concat(_provider.Fragments), "model"));
        var received = new List<string>();

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None, (delta, _) =>
        {
            received.Add(delta);
            return Task.CompletedTask;
        });

        Assert.Equal(["A", "\nB", " " + new string('x', 7996)], received);
        Assert.Equal(result.Value.Answer, string.Concat(received));
    }

    [Fact]
    public async Task Stream_SwitchOffAtRecheck_BlocksNextFragment()
    {
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true, false);
        _provider.Fragments = ["first", "blocked"];
        var received = new List<string>();

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None, (delta, _) =>
        {
            _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
            received.Add(delta);
            return Task.CompletedTask;
        });

        Assert.Equal(["first"], received);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
    }

    [Fact]
    public async Task Ask_EnvironmentDisabled_IsNotAvailableAndSendsNothing()
    {
        SwitchOn();

        var result = await CreateSut(new AssistantOptions { Enabled = false, ApiKey = "k", Model = "m" })
            .AskAsync(Input(), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        Assert.Empty(_provider.Prompts);
    }

    [Fact]
    public async Task Ask_NotConfigured_IsNotAvailableAndSendsNothing()
    {
        SwitchOn();

        var result = await CreateSut(new AssistantOptions { Enabled = true }).AskAsync(Input(), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Empty(_provider.Prompts);
    }

    [Fact]
    public async Task Ask_SwitchOff_IsNotAvailableAndSendsNothing()
    {
        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Empty(_provider.Prompts);
    }

    [Fact]
    public async Task Ask_Available_ReturnsTheSanitizedAnswerWithAttribution()
    {
        SwitchOn();
        _provider.Result = Result<AssistantCompletion>.Success(
            new AssistantCompletion("  Open Settings.\r\nChoose Enable 2FA.\u0007  ", "claude-test"));

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("Open Settings.\nChoose Enable 2FA.", result.Value.Answer);
        Assert.Equal("claude-test", result.Value.Model);
    }

    [Fact]
    public async Task Ask_SendsOnlyTheQuestionLocaleAndLabel()
    {
        SwitchOn();

        await CreateSut().AskAsync(Input(), CancellationToken.None);

        var prompt = Assert.Single(_provider.Prompts);
        Assert.Equal(AssistantPromptBuilder.Build(Input(), workspace: true).SystemPrompt, prompt.SystemPrompt);
        Assert.NotEqual(AssistantPromptBuilder.SystemPrompt, prompt.SystemPrompt);
        Assert.Contains("Workspace:", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.Equal($"Locale: cs\nPage: Settings\nQuestion:\n{Question}", prompt.UserMessage);
    }

    [Fact]
    public async Task Ask_WithoutRouteLabel_OmitsThePageLine()
    {
        SwitchOn();

        await CreateSut().AskAsync(Input(routeLabel: null), CancellationToken.None);

        Assert.Equal($"Locale: cs\nQuestion:\n{Question}", Assert.Single(_provider.Prompts).UserMessage);
    }

    [Fact]
    public async Task Ask_TurnedOffWhileInFlight_DiscardsTheAnswer()
    {
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true, false);

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.Single(_provider.Prompts);
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
    }

    [Fact]
    public async Task Ask_TurnedOffDuringTheProviderCall_CancelsTheRequestAndReturnsNoAnswer()
    {
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true, false);
        _provider.WaitForCancellation = true;

        var ask = CreateSut().AskAsync(Input(), CancellationToken.None);
        await _provider.Started;
        _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
        var result = await ask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(_provider.WasCancelled);
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task Ask_CallerCancelsDuringSwitchRead_WaitsForTheReadToFinish()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(true),
            _ =>
            {
                reading.SetResult();
                return release.Task;
            });
        _provider.WaitForCancellation = true;
        using var caller = new CancellationTokenSource();

        var ask = CreateSut().AskAsync(Input(), caller.Token);
        await _provider.Started;
        _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await caller.CancelAsync();

        try
        {
            Assert.False(ask.IsCompleted);
        }
        finally
        {
            release.SetResult(true);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask);
        Assert.True(_provider.WasCancelled);
    }

    /// <summary>The reservation reads the switch once. Every later recheck fails like a lost database.</summary>
    private void SwitchReadFailsAfterReservation() => _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(
        _ => Task.FromResult(true),
        _ => Task.FromException<bool>(new InvalidOperationException("synthetic read failure")));

    [Fact]
    public async Task Ask_WatcherReadFails_CancelsTheProviderAndFailsClosed()
    {
        SwitchReadFailsAfterReservation();
        _provider.WaitForCancellation = true;

        var ask = CreateSut().AskAsync(Input(), CancellationToken.None);
        await _provider.Started;
        _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
        var result = await ask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(_provider.WasCancelled);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
    }

    [Fact]
    public async Task Stream_DeliveryReadFails_BlocksTheNextFragmentAndFailsClosed()
    {
        SwitchReadFailsAfterReservation();
        _provider.Fragments = ["first", "blocked"];
        var received = new List<string>();

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None, (delta, _) =>
        {
            _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
            received.Add(delta);
            return Task.CompletedTask;
        });

        Assert.Equal(["first"], received);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
    }

    [Fact]
    public async Task Ask_FinalReadFails_DiscardsTheAnswer()
    {
        SwitchReadFailsAfterReservation();

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.Single(_provider.Prompts);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        var failure = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(nameof(InvalidOperationException), failure.Message, StringComparison.Ordinal);
        Assert.All(_logger.Entries, e =>
        {
            Assert.Null(e.Exception);
            Assert.DoesNotContain("synthetic read failure", e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("turned off", e.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Ask_CallerCancelsWhileARecheckFails_EndsAsCancellation()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(true),
            _ =>
            {
                reading.TrySetResult();
                return release.Task;
            });
        _provider.WaitForCancellation = true;
        using var caller = new CancellationTokenSource();

        var ask = CreateSut().AskAsync(Input(), caller.Token);
        await _provider.Started;
        _timeProvider.Advance(AssistantService.SwitchRecheckInterval);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await caller.CancelAsync();
        release.SetException(new InvalidOperationException("synthetic read failure"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask);
        Assert.True(_provider.WasCancelled);
    }

    [Fact]
    public async Task Ask_SwitchStaysOnDuringALongProviderCall_KeepsWaiting()
    {
        SwitchOn();
        _provider.WaitForCancellation = true;
        using var caller = new CancellationTokenSource();

        var ask = CreateSut().AskAsync(Input(), caller.Token);
        await _provider.Started;
        _timeProvider.Advance(AssistantService.SwitchRecheckInterval * 3);
        await Task.Delay(50);

        Assert.False(ask.IsCompleted);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask);
    }

    [Theory]
    [MemberData(nameof(UnsupportedScopes))]
    public async Task Ask_OutsideAnAdmittedWorkspace_IsNotAvailableAndReservesOrSendsNothing(string scope)
    {
        SwitchOn();
        UseScope(scope);

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
        Assert.Empty(_provider.Prompts);
        await _settings.DidNotReceive().IsTurnedOnAsync(Arg.Any<CancellationToken>());
        await _settings.DidNotReceive().ReserveAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(UnsupportedScopes))]
    public async Task Status_OutsideAnAdmittedWorkspace_IsUnavailableAndReadsNothing(string scope)
    {
        SwitchOn();
        UseScope(scope);

        var status = await CreateSut().GetStatusAsync(CancellationToken.None);

        Assert.False(status.IsAvailable);
        Assert.Null(status.Model);
        await _settings.DidNotReceiveWithAnyArgs().GetStatusAsync(default);
    }

    [Fact]
    public async Task Ask_ProviderFailure_PassesTheFailureThrough()
    {
        SwitchOn();
        _provider.Result = Result<AssistantCompletion>.Failure(
            ErrorMessages.Assistant.ProviderTimeout, ErrorType.DependencyFailed);

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderTimeout, result.Error);
        Assert.Equal(ErrorType.DependencyFailed, result.ErrorType);
    }

    [Fact]
    public async Task Ask_BlankAnswer_IsNoAnswer()
    {
        SwitchOn();
        _provider.Result = Result<AssistantCompletion>.Success(new AssistantCompletion(" \u0000 ", "m"));

        var result = await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NoAnswer, result.Error);
    }

    [Fact]
    public async Task Ask_NeverLogsTheQuestionOrAnswer()
    {
        SwitchOn();
        _provider.Result = Result<AssistantCompletion>.Success(new AssistantCompletion("Secret answer text", "m"));
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true, false);

        await CreateSut().AskAsync(Input(), CancellationToken.None);

        Assert.NotEmpty(_logger.Entries);
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains(Question) || e.Message.Contains("Secret answer"));
    }

    [Fact]
    public async Task Status_Available_ReportsTheModel()
    {
        SwitchOn();

        var status = await CreateSut().GetStatusAsync(CancellationToken.None);

        Assert.True(status.IsAvailable);
        Assert.Equal("test-model", status.Model);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Status_AnyGateClosed_IsUnavailableWithoutAModel(bool environment, bool configured, bool switchOn)
    {
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(switchOn);
        var options = new AssistantOptions
        {
            Enabled = environment,
            ApiKey = configured ? "k" : string.Empty,
            Model = "m"
        };

        var status = await CreateSut(options).GetStatusAsync(CancellationToken.None);

        Assert.False(status.IsAvailable);
        Assert.Null(status.Model);
        Assert.Empty(_provider.Prompts);
    }

    [Fact]
    public void Sanitizer_CapsTheLength()
    {
        var answer = AssistantAnswerSanitizer.Sanitize(new string('a', AssistantAnswerSanitizer.MaxAnswerLength + 50));

        Assert.Equal(AssistantAnswerSanitizer.MaxAnswerLength, answer.Length);
    }
}
