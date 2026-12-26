using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Shared;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

public class AssistantServiceTests
{
    private const string Question = "How do I turn on two-factor authentication?";

    private static readonly AssistantOptions Configured = new() { Enabled = true, ApiKey = "secret-key", Model = "test-model" };

    private readonly IAssistantSettingsService _settings = Substitute.For<IAssistantSettingsService>();
    private readonly FakeAssistantProvider _provider = new();
    private readonly CapturingLogger<AssistantService> _logger = new();

    private AssistantService CreateSut(AssistantOptions? options = null) =>
        new(MsOptions.Create(options ?? Configured), _settings, _provider, _logger);

    private static AssistantQuestionInput Input(string? routeLabel = "Settings") => new(Question, "cs", routeLabel);

    private void SwitchOn() => _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true);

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
        Assert.Equal(AssistantPromptBuilder.SystemPrompt, prompt.SystemPrompt);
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
