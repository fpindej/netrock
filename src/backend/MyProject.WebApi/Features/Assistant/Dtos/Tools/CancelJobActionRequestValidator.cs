using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// Validates <see cref="CancelJobActionRequest"/> fields at runtime.
/// </summary>
public class CancelJobActionRequestValidator : AbstractValidator<CancelJobActionRequest>
{
    /// <summary>
    /// Initializes validation rules for withdrawing a proposal.
    /// </summary>
    public CancelJobActionRequestValidator()
    {
        RuleFor(x => x.ApprovalToken).ApprovalToken();
    }
}
