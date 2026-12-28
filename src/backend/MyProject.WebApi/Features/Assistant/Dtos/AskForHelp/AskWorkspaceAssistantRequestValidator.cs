using FluentValidation;
using MyProject.Application.Features.Assistant.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

/// <summary>Workspace chat requires an explicit model and provider.</summary>
public sealed class AskWorkspaceAssistantRequestValidator : AbstractValidator<AskWorkspaceAssistantRequest>
{
    /// <summary>Apply the common help validation and reject implicit selections.</summary>
    public AskWorkspaceAssistantRequestValidator()
    {
        Include(new AskForHelpRequestValidator());
        RuleFor(x => x.FundingSource).Must((input, source) =>
                AssistantFunding.Parse(source, input.CredentialRevision, input.PersonalKeyRevision) is not null)
            .WithMessage("Select one payment source and its credential revision.");
        RuleFor(x => x.PreviousCredentialRevision).Must((input, previous) => previous is null
                || (previous != Guid.Empty && previous != input.CredentialRevision && input.FundingSource.HasValue
                    && input.ConversationId.HasValue))
            .WithMessage("Confirm a credential change only for an existing saved chat.");
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
        RuleFor(x => x.Provider).NotEmpty();
        RuleFor(x => x.Model).NotEmpty();
    }
}
