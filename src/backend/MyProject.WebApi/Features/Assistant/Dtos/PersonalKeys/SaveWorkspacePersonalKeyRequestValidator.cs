using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;

/// <summary>Apply the existing secret validation before any workspace write.</summary>
public sealed class SaveWorkspacePersonalKeyRequestValidator : AbstractValidator<SaveWorkspacePersonalKeyRequest>
{
    /// <summary>Requires the original membership and a valid credential.</summary>
    public SaveWorkspacePersonalKeyRequestValidator()
    {
        Include(new SaveAssistantPersonalKeyRequestValidator());
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
    }
}
