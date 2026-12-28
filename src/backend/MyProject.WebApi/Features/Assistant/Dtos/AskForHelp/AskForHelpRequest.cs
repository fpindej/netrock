using JetBrains.Annotations;
using MyProject.Application.Features.Assistant.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

/// <summary>
/// A product help question. Carries only what the user chose to send: no account data, page contents or URLs.
/// </summary>
public class AskForHelpRequest
{
    /// <summary>
    /// The question, 1 to 1000 characters.
    /// </summary>
    public string Question { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The language to answer in, as a BCP 47 tag such as "en" or "cs".
    /// </summary>
    public string Locale { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// A short, human-readable name of the page the question is about (for example "Settings"), or null. Never a URL.
    /// </summary>
    public string? RouteLabel { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Explicit approved connection.</summary>
    public string? Provider { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Exact approved model identifier.</summary>
    public string? Model { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Explicit payer. Supply together with CredentialRevision and omit PersonalKeyRevision.</summary>
    public AssistantFundingSource? FundingSource { get; init; }
    /// <summary>The selected provider credential's exact revision from the current catalog or personal keys.</summary>
    public Guid? CredentialRevision { get; init; }
    /// <summary>Only after confirming a replacement for the same payer and destination in a saved chat.</summary>
    public Guid? PreviousCredentialRevision { get; init; }
    /// <summary>Use only this revision of the caller’s personal key.</summary>
    public Guid? PersonalKeyRevision { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Append to an existing saved chat only when explicitly selected.</summary>
    public Guid? ConversationId { [UsedImplicitly] get; [UsedImplicitly] init; }
}
