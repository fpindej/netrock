using FluentValidation;

namespace MyProject.WebApi.Features.Workspaces.Dtos.Audit;

/// <summary>Requires a nonempty expected membership and refuses an empty membership filter.</summary>
public sealed class ListWorkspaceAuditRequestValidator : AbstractValidator<ListWorkspaceAuditRequest>
{
    /// <summary>Creates the workspace audit query rules.</summary>
    public ListWorkspaceAuditRequestValidator()
    {
        RuleFor(x => x.ExpectedMembershipId).NotNull().NotEqual(Guid.Empty);
        RuleFor(x => x.MembershipId).NotEqual(Guid.Empty);
        RuleFor(x => x.PageNumber)
            .Must((request, page) => (page - 1L) * request.PageSize <= int.MaxValue)
            .WithMessage("The requested page offset is too large.");
    }
}
