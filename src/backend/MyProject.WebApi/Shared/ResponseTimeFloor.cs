namespace MyProject.WebApi.Shared;

/// <summary>
/// Makes an anonymous operation take at least a fixed time, so that how long the answer takes does not reveal whether
/// an account exists. It hides any difference that stays below <see cref="Duration"/>.
/// </summary>
internal static class ResponseTimeFloor
{
    /// <summary>
    /// The shortest time the operation takes. Well above what the slower path needs (a few database writes and
    /// queueing an email), but not above sending an email inline, which happens only when job scheduling is off.
    /// </summary>
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Runs the operation and completes no earlier than <see cref="Duration"/> after the start, also when it throws.
    /// </summary>
    /// <param name="timeProvider">The time provider that measures the floor.</param>
    /// <param name="operation">The operation to run.</param>
    /// <returns>The result of the operation.</returns>
    internal static async Task<TResult> RunAsync<TResult>(TimeProvider timeProvider, Func<Task<TResult>> operation)
    {
        var floor = Task.Delay(Duration, timeProvider);

        try
        {
            return await operation();
        }
        finally
        {
            await floor;
        }
    }
}
