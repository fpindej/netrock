using FluentValidation;
using MyProject.Application.Features.Assistant;

namespace MyProject.WebApi.Features.Workspaces.Dtos.AssistantPolicy;

/// <summary>Checks the membership precondition and the limit range.</summary>
public sealed class UpdateAssistantWorkspacePolicyRequestValidator : AbstractValidator<UpdateAssistantWorkspacePolicyRequest>
{
    /// <summary>Creates the workspace assistant policy rules.</summary>
    public UpdateAssistantWorkspacePolicyRequestValidator()
    {
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
        RuleFor(x => x.WorkspaceLimit).InclusiveBetween(0, AssistantWorkspacePolicyValues.MaxLimit);
        RuleFor(x => x.MemberLimit).InclusiveBetween(0, AssistantWorkspacePolicyValues.MaxLimit);
    }
}
