using FluentValidation;

namespace MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;

/// <summary>Validates partial updates before checking the live catalog and revision.</summary>
public sealed class UpdateAssistantConfigurationRequestValidator : AbstractValidator<UpdateAssistantConfigurationRequest>
{
    /// <summary>Defines field constraints without interpolating secret values.</summary>
    public UpdateAssistantConfigurationRequestValidator()
    {
        RuleFor(x => x.Provider).NotEmpty().MaximumLength(128).When(x => x.Provider is not null || x.Model is not null);
        RuleFor(x => x.Model).NotEmpty().MaximumLength(128).When(x => x.Provider is not null && !x.Revoke);
        RuleFor(x => x.Model).Null().When(x => x.Revoke);
        RuleFor(x => x.UserLimit).InclusiveBetween(1, 1000000);
        RuleFor(x => x.DeploymentLimit).InclusiveBetween(1, 1000000);
        RuleFor(x => x.ApiKey).Must(key => key is null || (key.Length is > 0 and <= 4096 && key.All(c => c is >= '!' and <= '~')))
            .WithMessage("Use 1 to 4096 printable ASCII characters without spaces.");
        RuleFor(x => x.ApiKey).Null().When(x => x.Revoke || x.UseEnvironmentKey)
            .WithMessage("Choose only one credential action.");
        RuleFor(x => x.Revoke).Equal(false).When(x => x.UseEnvironmentKey);
        RuleFor(x => x).Must(x => x.Provider is not null || x.Revoke || x.ApiKey is not null || x.UseEnvironmentKey
            || x.UserLimit is not null || x.DeploymentLimit is not null || x.PersonalKeysEnabled is not null).WithMessage("Supply at least one change.");
    }
}
