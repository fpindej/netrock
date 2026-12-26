using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.RenameConversation;

/// <summary>Rejects blank, oversized and multiline titles.</summary>
public sealed class RenameConversationRequestValidator : AbstractValidator<RenameConversationRequest>
{
    /// <summary>Validates an explicit rename.</summary>
    public RenameConversationRequestValidator()
    {
        RuleFor(x => x.Title).Cascade(CascadeMode.Stop).NotEmpty().MaximumLength(100)
            .Must(title => !title.Any(char.IsControl)).WithMessage("A title cannot contain control characters.");
    }
}
