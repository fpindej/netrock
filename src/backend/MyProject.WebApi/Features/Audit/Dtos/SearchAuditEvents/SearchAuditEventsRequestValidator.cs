using FluentValidation;
using MyProject.Application.Features.Audit;

namespace MyProject.WebApi.Features.Audit.Dtos.SearchAuditEvents;

/// <summary>
/// Validates <see cref="SearchAuditEventsRequest"/> fields at runtime.
/// </summary>
public class SearchAuditEventsRequestValidator : AbstractValidator<SearchAuditEventsRequest>
{
    /// <summary>
    /// Initializes validation rules for audit log search requests.
    /// </summary>
    public SearchAuditEventsRequestValidator()
    {
        RuleFor(x => x.PageNumber)
            .GreaterThanOrEqualTo(1)
            .Must((request, page) => (page - 1L) * request.PageSize <= int.MaxValue)
            .WithMessage("The requested page offset is too large.");

        RuleFor(x => x.PageSize)
            .InclusiveBetween(1, 100);

        RuleFor(x => x.Action)
            .Must(action => action is null || AuditActions.All.Contains(action))
            .WithMessage("Action must be a known audit action.");

        RuleFor(x => x.TargetEntityType)
            .Must(type => type is null || AuditTargetTypes.All.Contains(type))
            .WithMessage("Target entity type must be a known audit target type.");

        RuleFor(x => x.To)
            .GreaterThanOrEqualTo(x => x.From)
            .When(x => x.From is not null && x.To is not null)
            .WithMessage("'To' must not be before 'From'.");
    }
}
