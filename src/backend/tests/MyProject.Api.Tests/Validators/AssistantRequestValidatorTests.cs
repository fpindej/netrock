using FluentValidation.TestHelper;
using MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;
using MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;
using MyProject.WebApi.Features.Assistant.Dtos.RenameConversation;

namespace MyProject.Api.Tests.Validators;

public class AssistantRequestValidatorTests
{
    private const string Secret = "sk-private-test-key";

    private readonly AskWorkspaceAssistantRequestValidator _ask = new();
    private readonly RenameConversationRequestValidator _rename = new();
    private readonly SaveWorkspacePersonalKeyRequestValidator _save = new();

    private static AskWorkspaceAssistantRequest Question(string question = "How do I enable 2FA?", string locale = "cs",
        string? routeLabel = "Settings", string? provider = "Default", string? model = "basic", Guid? membership = null) => new()
        {
            Question = question,
            Locale = locale,
            RouteLabel = routeLabel,
            Provider = provider,
            Model = model,
            ExpectedMembershipId = membership ?? Guid.NewGuid()
        };

    [Theory]
    [InlineData("Settings")]
    [InlineData(null)]
    public void AskWorkspace_Valid_Passes(string? routeLabel)
    {
        _ask.TestValidate(Question(routeLabel: routeLabel)).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("", "en", null)]
    [InlineData("   ", "en", null)]
    [InlineData("ok", "", null)]
    [InlineData("ok", "english please", null)]
    [InlineData("ok", "en", "https://example.com/settings?token=1")]
    [InlineData("ok", "en", "<script>")]
    public void AskWorkspace_InvalidQuestionLocaleOrLabel_Fails(string question, string locale, string? routeLabel)
    {
        Assert.False(_ask.TestValidate(Question(question, locale, routeLabel)).IsValid);
    }

    [Fact]
    public void AskWorkspace_TooLongQuestion_Fails()
    {
        _ask.TestValidate(Question(new string('a', 1001)))
            .ShouldHaveValidationErrorFor(x => x.Question);
    }

    [Theory]
    [InlineData(null, "basic")]
    [InlineData("Default", null)]
    [InlineData("", "basic")]
    [InlineData("Default", "")]
    public void AskWorkspace_ImplicitProviderOrModel_Fails(string? provider, string? model)
    {
        Assert.False(_ask.TestValidate(Question(provider: provider, model: model)).IsValid);
    }

    [Fact]
    public void AskWorkspace_EmptyMembership_Fails()
    {
        _ask.TestValidate(Question(membership: Guid.Empty)).ShouldHaveValidationErrorFor(x => x.ExpectedMembershipId);
    }

    [Theory]
    [InlineData("  ")]
    [InlineData("line\nbreak")]
    public void Rename_BlankOrMultilineTitle_Fails(string title)
    {
        _rename.TestValidate(new RenameConversationRequest { Title = title }).ShouldHaveValidationErrorFor(x => x.Title);
    }

    [Fact]
    public void Rename_TitleOverLimit_FailsAndAtLimitPasses()
    {
        _rename.TestValidate(new RenameConversationRequest { Title = new string('x', 101) }).ShouldHaveValidationErrorFor(x => x.Title);
        _rename.TestValidate(new RenameConversationRequest { Title = new string('x', 100) }).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(Secret + "\n")]
    [InlineData("sk private")]
    [InlineData("")]
    public void SaveWorkspaceKey_UnsafeKey_FailsWithoutReflectingTheSecret(string apiKey)
    {
        var result = _save.TestValidate(new SaveWorkspacePersonalKeyRequest
        {
            Provider = "Default",
            ApiKey = apiKey,
            Revision = Guid.Empty,
            ExpectedMembershipId = Guid.NewGuid()
        });

        var error = Assert.Single(result.Errors);
        Assert.Equal(nameof(SaveWorkspacePersonalKeyRequest.ApiKey), error.PropertyName);
        Assert.DoesNotContain("sk", error.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveWorkspaceKey_EmptyMembership_Fails()
    {
        _save.TestValidate(new SaveWorkspacePersonalKeyRequest
        {
            Provider = "Default",
            ApiKey = Secret,
            Revision = Guid.Empty,
            ExpectedMembershipId = Guid.Empty
        }).ShouldHaveValidationErrorFor(x => x.ExpectedMembershipId);
    }
}
