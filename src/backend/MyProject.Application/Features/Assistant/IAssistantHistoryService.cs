using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>Optional conversation storage private to the admitted workspace membership.</summary>
public interface IAssistantHistoryService
{
    /// <summary>Lists the caller's unexpired conversations.</summary>
    Task<Result<AssistantHistoryList>> ListAsync(CancellationToken ct);

    /// <summary>Creates an empty conversation after explicit opt-in.</summary>
    Task<Result<AssistantConversationOutput>> CreateAsync(CancellationToken ct);

    /// <summary>Reads all completed turns in an owned conversation.</summary>
    Task<Result<AssistantConversationOutput>> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Changes the displayed title without extending retention.</summary>
    Task<Result> RenameAsync(Guid id, string title, CancellationToken ct);

    /// <summary>Deletes an owned conversation and all its turns.</summary>
    Task<Result> DeleteAsync(Guid id, CancellationToken ct);

    /// <summary>Checks ownership, capacity and destination before reserving a request.</summary>
    Task<Result<AssistantHistoryContext>> PrepareAsync(Guid id, string provider, string model, bool personal, CancellationToken ct);

    /// <summary>Checks the pinned funding source and credential before disclosing earlier turns to a provider.</summary>
    Task<Result<AssistantHistoryContext>> PrepareAsync(Guid id, string provider, string model, AssistantFunding funding,
        Guid? previousCredentialRevision, CancellationToken ct);

    /// <summary>Commits a completed turn only if the turns and destination of the owned conversation are unchanged.</summary>
    Task<Result> AppendAsync(AssistantHistoryContext context, string question, AssistantAnswerOutput output, CancellationToken ct);
}
