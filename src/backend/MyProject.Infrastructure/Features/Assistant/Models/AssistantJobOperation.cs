namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>
/// A recurring job change recorded by a retired assistant approval. Kept so stored rows keep their mapping.
/// Serialized by name.
/// </summary>
internal enum AssistantJobOperation
{
    /// <summary>Disable the job's schedule until it is resumed.</summary>
    Pause = 1,

    /// <summary>Restore the paused job's original schedule.</summary>
    Resume = 2
}
