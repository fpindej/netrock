using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

/// <summary>
/// Validates <see cref="AskForHelpRequest"/> fields at runtime.
/// </summary>
public class AskForHelpRequestValidator : AbstractValidator<AskForHelpRequest>
{
    /// <summary>
    /// The longest question accepted, in characters.
    /// </summary>
    internal const int MaxQuestionLength = 1000;

    /// <summary>
    /// The longest page label accepted, in characters.
    /// </summary>
    internal const int MaxRouteLabelLength = 60;

    /// <summary>
    /// Initializes validation rules for help questions.
    /// </summary>
    public AskForHelpRequestValidator()
    {
        RuleFor(x => x.Provider).NotEmpty().MaximumLength(128)
            .When(x => x.Model is not null || x.Provider is not null || x.ConversationId.HasValue || x.PersonalKeyRevision.HasValue);
        RuleFor(x => x.Model).NotEmpty().MaximumLength(128)
            .When(x => x.Model is not null || x.Provider is not null || x.ConversationId.HasValue || x.PersonalKeyRevision.HasValue);
        RuleFor(x => x.Question)
            .Must(question => !string.IsNullOrWhiteSpace(question))
            .WithMessage("Question is required.")
            .MaximumLength(MaxQuestionLength);

        RuleFor(x => x.Locale)
            .NotEmpty()
            .MaximumLength(16)
            .Matches("^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$")
            .WithMessage("Locale must be a BCP 47 language tag such as \"en\" or \"cs\".");

        RuleFor(x => x.RouteLabel)
            .MaximumLength(MaxRouteLabelLength)
            .Matches(@"^[\p{L}\p{N} '&,.()-]+$")
            .WithMessage("Route label may contain only letters, digits, spaces and basic punctuation.")
            .When(x => x.RouteLabel is not null);
    }
}
