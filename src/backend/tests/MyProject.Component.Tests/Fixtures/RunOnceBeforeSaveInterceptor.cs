using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Runs a step (for example another request) just before the first save that matches, so a test can place it at an
/// exact point of the intercepted request.
/// </summary>
/// <param name="matches">Selects the save from the context's pending changes.</param>
/// <param name="step">The step to run before that save.</param>
internal sealed class RunOnceBeforeSaveInterceptor(Func<DbContext, bool> matches, Func<Task> step)
    : SaveChangesInterceptor
{
    /// <summary>Gets whether the step ran, so a save that never matches cannot quietly disable the test.</summary>
    public bool Ran { get; private set; }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (!Ran && eventData.Context is { } context && matches(context))
        {
            Ran = true;
            await step();
        }

        return result;
    }
}
