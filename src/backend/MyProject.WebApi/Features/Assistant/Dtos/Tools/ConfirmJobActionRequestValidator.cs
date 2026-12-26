using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// Validates <see cref="ConfirmJobActionRequest"/> fields at runtime.
/// </summary>
public class ConfirmJobActionRequestValidator : AbstractValidator<ConfirmJobActionRequest>
{
    /// <summary>
    /// Initializes validation rules for action confirmations.
    /// </summary>
    public ConfirmJobActionRequestValidator()
    {
        RuleFor(x => x.ApprovalToken).ApprovalToken();
        RuleFor(x => x.Operation).IsInEnum();
        RuleFor(x => x.JobId)
            .NotEmpty()
            .MaximumLength(100)
            .Matches("^[A-Za-z0-9._-]+$");
    }
}
