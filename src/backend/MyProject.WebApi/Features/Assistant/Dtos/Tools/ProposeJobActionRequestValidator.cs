using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// Validates <see cref="ProposeJobActionRequest"/> fields at runtime.
/// </summary>
public class ProposeJobActionRequestValidator : AbstractValidator<ProposeJobActionRequest>
{
    /// <summary>
    /// Initializes validation rules for action proposals.
    /// </summary>
    public ProposeJobActionRequestValidator()
    {
        RuleFor(x => x.Operation).IsInEnum();
    }
}
