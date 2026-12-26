using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;

/// <summary>Rejects empty, oversized and header-unsafe keys without echoing their contents.</summary>
public sealed class SaveAssistantPersonalKeyRequestValidator : AbstractValidator<SaveAssistantPersonalKeyRequest>
{
    /// <summary>Validates user input before checking the live provider catalog.</summary>
    public SaveAssistantPersonalKeyRequestValidator()
    {
        RuleFor(x => x.Provider).NotEmpty().MaximumLength(128);
        RuleFor(x => x.ApiKey).Must(key => key is { Length: > 0 and <= 4096 } && key.All(c => c is >= '!' and <= '~'))
            .WithMessage("Use 1 to 4096 printable ASCII characters without spaces.");
    }
}
