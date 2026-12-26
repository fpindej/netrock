using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// The shape of an approval token: 43 base64url characters (32 random bytes).
/// </summary>
internal static class ApprovalTokenValidationExtensions
{
    extension<T>(IRuleBuilder<T, string> rule)
    {
        /// <summary>Requires a well-formed approval token.</summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> ApprovalToken() => rule
            .NotEmpty()
            .Length(43)
            .Matches("^[A-Za-z0-9_-]+$");
    }
}
