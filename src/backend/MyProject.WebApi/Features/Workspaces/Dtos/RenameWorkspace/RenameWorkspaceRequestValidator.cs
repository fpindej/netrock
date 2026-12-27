using FluentValidation;
using MyProject.Application.Tenancy;

namespace MyProject.WebApi.Features.Workspaces.Dtos.RenameWorkspace;

/// <summary>Checks the membership precondition and printable workspace name.</summary>
public sealed class RenameWorkspaceRequestValidator : AbstractValidator<RenameWorkspaceRequest>
{
    /// <summary>Creates the workspace name rules.</summary>
    public RenameWorkspaceRequestValidator()
    {
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
        RuleFor(x => x.Name).Cascade(CascadeMode.Stop).NotEmpty().MaximumLength(WorkspaceName.MaxLength)
            .Must(WorkspaceName.IsValid);
    }
}
