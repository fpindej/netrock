using FluentValidation;
using MyProject.Application.Features.Admin.Dtos;

namespace MyProject.WebApi.Features.Admin.Dtos.SetRolePosition;

/// <summary>
/// Validates <see cref="SetRolePositionRequest"/> fields at runtime. That the anchor is not the moved
/// role itself needs the route id, so <c>AdminController.SetRolePosition</c> checks it
/// (<c>validation_failed</c>).
/// </summary>
public class SetRolePositionRequestValidator : AbstractValidator<SetRolePositionRequest>
{
    /// <summary>
    /// Initializes validation rules for role position requests.
    /// </summary>
    public SetRolePositionRequestValidator()
    {
        RuleFor(x => x.Placement)
            .IsInEnum();

        RuleFor(x => x.AnchorRoleId)
            .Must(anchorRoleId => anchorRoleId is { } id && id != Guid.Empty)
            .WithMessage("An anchor role is required unless the placement is NoAuthority.")
            .When(x => x.Placement != RolePlacement.NoAuthority);

        RuleFor(x => x.AnchorRoleId)
            .Null()
            .WithMessage("NoAuthority takes no anchor role.")
            .When(x => x.Placement == RolePlacement.NoAuthority);
    }
}
