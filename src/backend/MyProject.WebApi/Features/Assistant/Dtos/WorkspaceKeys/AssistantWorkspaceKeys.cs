using System.Text.Json.Serialization;
using FluentValidation;

namespace MyProject.WebApi.Features.Assistant.Dtos.WorkspaceKeys;

/// <summary>Owner controls for the membership that loaded the form.</summary>
public sealed record AssistantWorkspaceKeysResponse(Guid MembershipId, IReadOnlyList<AssistantWorkspaceKeyResponse> Providers);

/// <summary>Usable means the key matches the approved destination. Sending also requires active policy and grants.</summary>
public sealed record AssistantWorkspaceKeyResponse(string Provider, Guid Revision, bool HasKey, bool CanSave, bool Usable);

/// <summary>A change to the exact workspace connection the owner saw.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ChangeAssistantWorkspaceKeyRequest
{
    /// <summary>Original workspace membership.</summary>
    public required Guid ExpectedMembershipId { get; init; }
    /// <summary>Observed revision, including after revocation. Empty only before first use.</summary>
    public required Guid ExpectedRevision { get; init; }
    /// <summary>Approved provider identifier, or a removed provider for revocation.</summary>
    public required string Provider { get; init; }
    /// <summary>Explicitly remove the stored secret. Mutually exclusive with ApiKey.</summary>
    public required bool Revoke { get; init; }
    /// <summary>Write-only credential. Omit for revocation.</summary>
    public string? ApiKey { get; init; }
}

/// <summary>Reject contradictory changes and header-unsafe keys without echoing input.</summary>
public sealed class ChangeAssistantWorkspaceKeyRequestValidator : AbstractValidator<ChangeAssistantWorkspaceKeyRequest>
{
    /// <summary>Validate the request independently of the server catalog.</summary>
    public ChangeAssistantWorkspaceKeyRequestValidator()
    {
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
        RuleFor(x => x.Provider).NotEmpty().MaximumLength(128);
        RuleFor(x => x.ExpectedRevision).NotEmpty().When(x => x.Revoke);
        RuleFor(x => x.ApiKey).Must((input, key) => input.Revoke ? key is null
            : key is { Length: > 0 and <= 4096 } && key.All(c => c is >= '!' and <= '~'))
            .WithMessage("Supply a printable ASCII key without spaces only when saving.");
    }
}

/// <summary>One confirmed, billable test of the selected saved workspace credential.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class TestAssistantWorkspaceKeyRequest
{
    /// <summary>Owner membership that confirmed the test.</summary>
    public required Guid ExpectedMembershipId { get; init; }
    /// <summary>Saved workspace credential revision.</summary>
    public required Guid ExpectedRevision { get; init; }
    /// <summary>Server-approved provider.</summary>
    public required string Provider { get; init; }
    /// <summary>Exact model shown before confirming the charge.</summary>
    public required string Model { get; init; }
    /// <summary>Must be true to authorize the workspace charge.</summary>
    public required bool ConfirmBillable { get; init; }
}

/// <summary>Require the owner to confirm one exact connection.</summary>
public sealed class TestAssistantWorkspaceKeyRequestValidator : AbstractValidator<TestAssistantWorkspaceKeyRequest>
{
    /// <summary>Validate the selection before reserving any usage.</summary>
    public TestAssistantWorkspaceKeyRequestValidator()
    {
        RuleFor(x => x.ExpectedMembershipId).NotEmpty();
        RuleFor(x => x.ExpectedRevision).NotEmpty();
        RuleFor(x => x.Provider).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Model).NotEmpty().MaximumLength(128);
        RuleFor(x => x.ConfirmBillable).Equal(true);
    }
}
