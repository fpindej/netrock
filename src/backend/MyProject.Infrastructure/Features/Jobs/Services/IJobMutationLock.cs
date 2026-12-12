namespace MyProject.Infrastructure.Features.Jobs.Services;

/// <summary>
/// Serializes the mutations of one recurring job (pause, resume, removal, and its re-registration by a restore)
/// across every API instance, so overlapping mutations of the same job run one after another instead of
/// interleaving their check-then-act steps.
/// </summary>
internal interface IJobMutationLock
{
    /// <summary>
    /// Waits until no other mutation of <paramref name="jobId"/> holds the lock, then takes it.
    /// Dispose the returned handle to release the lock; every read the mutation decides on must happen after this
    /// returns. The wait is bounded by one deadline across the whole acquisition, including connecting to the lock
    /// store: a lock that is not acquired in time throws, and so does a lock store that cannot be reached, so the
    /// mutation fails before its first change.
    /// </summary>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <returns>The handle that releases the lock when disposed.</returns>
    Task<IAsyncDisposable> AcquireAsync(string jobId);
}
