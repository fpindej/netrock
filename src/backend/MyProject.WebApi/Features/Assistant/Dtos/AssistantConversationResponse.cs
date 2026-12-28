using MyProject.Application.Features.Assistant.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos;

/// <summary>Owned conversations and the number of inactive days before expiry.</summary>
public sealed record AssistantHistoryResponse(
    int RetentionDays, IReadOnlyList<AssistantConversationSummaryResponse> Conversations);

/// <summary>Conversation metadata for the sidebar, without question or answer bodies.</summary>
public sealed record AssistantConversationSummaryResponse(
    Guid Id, string Title, DateTime UpdatedAt, int TurnCount, string? Provider, string? Model, bool Personal)
{
    /// <summary>Bound payer, or null until the first turn.</summary>
    public AssistantFundingSource? FundingSource { get; init; }
    /// <summary>Credential selected for the saved conversation, absent on older chats.</summary>
    public Guid? CredentialRevision { get; init; }
}

/// <summary>Saved plain text and the provider attribution returned with it.</summary>
public sealed record AssistantTurnResponse(
    string Question, string Answer, string Model, string? Provider, DateTime CreatedAt);

/// <summary>A private conversation, including all completed turns in chronological order.</summary>
public sealed record AssistantConversationResponse(
    Guid Id, string Title, DateTime UpdatedAt, int TurnCount, string? Provider, string? Model, bool Personal,
    IReadOnlyList<AssistantTurnResponse> Turns)
{
    /// <summary>Bound payer, or null until the first turn.</summary>
    public AssistantFundingSource? FundingSource { get; init; }
    /// <summary>Credential selected for the saved conversation, absent on older chats.</summary>
    public Guid? CredentialRevision { get; init; }
}

internal static class AssistantHistoryMapper
{
    internal static AssistantHistoryResponse ToResponse(this AssistantHistoryList list) =>
        new(list.RetentionDays, list.Conversations.Select(x =>
            new AssistantConversationSummaryResponse(x.Id, x.Title, x.UpdatedAt, x.TurnCount, x.Provider, x.Model, x.Personal)
            {
                FundingSource = x.FundingSource,
                CredentialRevision = x.CredentialRevision
            }).ToList());

    internal static AssistantConversationResponse ToResponse(this AssistantConversationOutput item)
    {
        var summary = item.Summary;
        return new(summary.Id, summary.Title, summary.UpdatedAt, summary.TurnCount, summary.Provider, summary.Model, summary.Personal,
            item.Turns.Select(t => new AssistantTurnResponse(t.Question, t.Answer, t.Model, t.Provider, t.CreatedAt)).ToList())
        {
            FundingSource = summary.FundingSource,
            CredentialRevision = summary.CredentialRevision
        };
    }
}
