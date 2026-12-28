using MyProject.Application.Features.Assistant.Dtos;
using MyProject.WebApi.Features.Assistant.Dtos;
using MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>
/// Maps between assistant request/response DTOs and Application layer DTOs.
/// </summary>
internal static class AssistantMapper
{
    /// <summary>
    /// Maps an <see cref="AskForHelpRequest"/> to an <see cref="AssistantQuestionInput"/>. A blank route
    /// label is dropped.
    /// </summary>
    public static AssistantQuestionInput ToInput(this AskForHelpRequest request) =>
        new(request.Question, request.Locale,
            string.IsNullOrWhiteSpace(request.RouteLabel) ? null : request.RouteLabel)
        {
            Provider = request.Provider,
            Model = request.Model,
            FundingSource = request.FundingSource,
            CredentialRevision = request.CredentialRevision,
            PreviousCredentialRevision = request.PreviousCredentialRevision,
            PersonalKeyRevision = request.PersonalKeyRevision,
            ConversationId = request.ConversationId
        };

    /// <summary>
    /// Maps an <see cref="AssistantAnswerOutput"/> to an <see cref="AssistantAnswerResponse"/>.
    /// </summary>
    public static AssistantAnswerResponse ToResponse(this AssistantAnswerOutput output) =>
        new() { Answer = output.Answer, Provider = output.Provider, Model = output.Model };

    /// <summary>
    /// Maps an <see cref="AssistantStatusOutput"/> to an <see cref="AssistantStatusResponse"/>.
    /// </summary>
    public static AssistantStatusResponse ToResponse(this AssistantStatusOutput output) =>
        new()
        {
            IsAvailable = output.IsAvailable,
            Provider = output.Provider,
            Model = output.Model,
            Models = output.Models,
            PersonalModels = output.PersonalModels,
            WorkspaceModels = output.WorkspaceModels,
            WorkspaceKeyRevisions = output.WorkspaceKeyRevisions,
            PlatformKeyRevisions = output.PlatformKeyRevisions,
            PremiumModels = output.PremiumModels,
            RestrictedModels = output.RestrictedModels,
            HistoryEnabled = output.HistoryEnabled,
            MembershipId = output.MembershipId,
            SharedLimitReached = output.SharedLimitReached,
            UsedToday = output.UsedToday,
            UserLimit = output.UserLimit
        };
}
