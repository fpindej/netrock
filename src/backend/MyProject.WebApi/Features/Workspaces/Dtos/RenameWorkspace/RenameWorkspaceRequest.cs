using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using MyProject.Application.Tenancy;

namespace MyProject.WebApi.Features.Workspaces.Dtos.RenameWorkspace;

/// <summary>New display name and the membership that opened the form.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RenameWorkspaceRequest
{
    /// <summary>Must match the current membership returned by the authority endpoint.</summary>
    [Required]
    public Guid ExpectedMembershipId { get; [UsedImplicitly] init; }

    /// <summary>Single-line workspace display name.</summary>
    [Required, MaxLength(WorkspaceName.MaxLength)]
    public string Name { get; [UsedImplicitly] init; } = string.Empty;
}
