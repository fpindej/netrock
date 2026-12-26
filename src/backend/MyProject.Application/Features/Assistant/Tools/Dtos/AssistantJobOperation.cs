namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// A change the assistant may propose for a recurring job. Serialized by name.
/// </summary>
public enum AssistantJobOperation
{
    /// <summary>Disable the job's schedule until it is resumed.</summary>
    Pause = 1,

    /// <summary>Restore the paused job's original schedule.</summary>
    Resume = 2
}
