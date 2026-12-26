namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>A completed question and answer. Both fields are untrusted plain text.</summary>
public sealed record AssistantHistoryTurn(
    string Question, string Answer, string Model, string? Provider, DateTime CreatedAt);

/// <summary>Private list entry with the selected provider and model, if bound.</summary>
public sealed record AssistantConversationSummary(
    Guid Id, string Title, DateTime UpdatedAt, int TurnCount, string? Provider, string? Model, bool Personal);

/// <summary>Most recently updated first, with the deployment's inactivity limit.</summary>
public sealed record AssistantHistoryList(int RetentionDays, IReadOnlyList<AssistantConversationSummary> Conversations);

/// <summary>A user's own saved conversation.</summary>
public sealed record AssistantConversationOutput(
    AssistantConversationSummary Summary, IReadOnlyList<AssistantHistoryTurn> Turns);

/// <summary>Trusted snapshot for one question. Never accepted from or sent to clients.</summary>
public sealed record AssistantHistoryContext(
    Guid Id, Guid OwnerId, Guid Revision, string Provider, string Model, bool Personal, IReadOnlyList<AssistantHistoryTurn> Turns);
