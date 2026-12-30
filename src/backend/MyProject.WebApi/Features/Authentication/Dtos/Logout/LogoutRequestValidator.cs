using FluentValidation;

namespace MyProject.WebApi.Features.Authentication.Dtos.Logout;

/// <summary>
/// Validates <see cref="LogoutRequest"/> fields at runtime.
/// </summary>
public class LogoutRequestValidator : AbstractValidator<LogoutRequest>
{
    /// <summary>
    /// Initializes validation rules for logout requests.
    /// </summary>
    public LogoutRequestValidator()
    {
        RuleFor(x => x.RefreshToken)
            .MaximumLength(500)
            .When(x => x.RefreshToken is not null);
    }
}
