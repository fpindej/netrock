namespace MyProject.Application.Features.Jobs.Dtos;

/// <summary>
/// How the latest run of a recurring job went, across its automatic retries. A run starts on schedule or by a manual
/// trigger, and its retries belong to it. Says nothing about whether the job is paused.
/// Serialized by name.
/// <para>
/// Open set: a later version may add values. Every property that carries this enum documents that a client must treat
/// a value it does not know as <see cref="Unknown"/>.
/// </para>
/// </summary>
public enum JobRunOutcome
{
    /// <summary>The job has not run since it was registered.</summary>
    NeverRun,

    /// <summary>An attempt is executing, or the first attempt is waiting for a worker.</summary>
    Running,

    /// <summary>The run succeeded, on its first attempt or on a retry.</summary>
    Succeeded,

    /// <summary>The last attempt failed and a retry is pending.</summary>
    Retrying,

    /// <summary>The last attempt failed and no automatic retry is left.</summary>
    Failed,

    /// <summary>
    /// The job has run, but the scheduler no longer holds the result: a succeeded run is kept for a day by default,
    /// and a run can be deleted.
    /// </summary>
    Unknown
}
