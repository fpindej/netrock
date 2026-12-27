namespace MyProject.Infrastructure.Persistence.Preparation;

/// <summary>
/// The database is not in a state preparation may change: an owner or runtime role violates the role separation, an
/// object drifted or an unexpected privilege exists. Nothing past the failed step was applied. Messages name roles,
/// schemas, tables and privileges, never credentials.
/// </summary>
/// <remarks>
/// Preparation is an operator step run by a one-shot owner process, not a client request, so it reports refusals as
/// an exception (a non-zero exit) instead of a client-facing <c>Result</c> error.
/// </remarks>
/// <param name="problems">Every violation found, in a stable order.</param>
internal sealed class DatabasePreparationException(IReadOnlyList<string> problems)
    : Exception("Database preparation refused: " + string.Join(" ", problems))
{
    /// <summary>Every violation found, in a stable order.</summary>
    public IReadOnlyList<string> Problems { get; } = problems;
}
