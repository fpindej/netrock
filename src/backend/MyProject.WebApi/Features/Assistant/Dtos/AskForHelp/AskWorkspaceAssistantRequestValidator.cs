using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

/// <summary>Workspace chat requires an explicit model and provider.</summary>
public sealed class AskWorkspaceAssistantRequestValidator : AbstractValidator<AskWorkspaceAssistantRequest>
{
    /// <summary>Apply the common help validation and reject implicit selections.</summary>
    public AskWorkspaceAssistantRequestValidator()
    {
        Include(new AskForHelpRequestValidator());
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
        RuleFor(x => x.Provider).NotEmpty();
        RuleFor(x => x.Model).NotEmpty();
    }
}
