using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Emulates another request writing a user row (for example a failed sign-in) while the
/// intercepted context saves modified users, such as a role change rotating its holders' stamps.
/// While armed, a chosen save carrying modified <see cref="ApplicationUser"/> rows first commits
/// the concurrent write to one of those users through its own context and then fails with
/// <see cref="DbUpdateConcurrencyException"/> reporting that user's entry, as the conflicting
/// <c>UPDATE</c> would. Successive conflicts cycle through the users the save modifies in id
/// order, so a save of several holders conflicts on a different one each time.
/// <para>
/// The save fails before the provider applies anything, which is what the savepoint and
/// transaction rollback of a relational provider guarantee. The InMemory provider has no rollback
/// and would keep the rows it saved before reaching the conflicting one.
/// </para>
/// </summary>
internal sealed class ConcurrentUserWriteInterceptor : SaveChangesInterceptor
{
    private Func<Guid, Task>? _concurrentWrite;
    private Func<int, bool> _conflictsOnSave = _ => false;

    /// <summary>
    /// The number of saves carrying a modified user since the interceptor was created or last armed.
    /// </summary>
    public int Saves { get; private set; }

    /// <summary>The number of those saves failed.</summary>
    public int Conflicts { get; private set; }

    /// <summary>
    /// Arms the interceptor: the next <paramref name="saves"/> saves carrying a modified user each
    /// run <paramref name="concurrentWrite"/> and then fail.
    /// </summary>
    /// <param name="concurrentWrite">
    /// The concurrent write, committed through another context; receives the id of a user the
    /// failing save modifies.
    /// </param>
    /// <param name="saves">How many saves conflict.</param>
    public void ConflictOnNextSaves(Func<Guid, Task> concurrentWrite, int saves = 1)
        => Arm(concurrentWrite, save => save <= saves);

    /// <summary>
    /// Arms the interceptor: the saves carrying a modified user with the given numbers (counted
    /// from 1 after arming) each run <paramref name="concurrentWrite"/> and then fail.
    /// </summary>
    /// <param name="concurrentWrite">
    /// The concurrent write, committed through another context; receives the id of a user the
    /// failing save modifies.
    /// </param>
    /// <param name="saveNumbers">The numbers of the saves that conflict.</param>
    public void ConflictOnSaves(Func<Guid, Task> concurrentWrite, params int[] saveNumbers)
        => Arm(concurrentWrite, saveNumbers.Contains);

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var modifiedUsers = eventData.Context?.ChangeTracker.Entries<ApplicationUser>()
            .Where(e => e.State == EntityState.Modified)
            .OrderBy(e => e.Entity.Id)
            .ToList() ?? [];

        if (modifiedUsers.Count == 0)
        {
            return result;
        }

        Saves++;
        if (_concurrentWrite is null || !_conflictsOnSave(Saves))
        {
            return result;
        }

        var conflicting = modifiedUsers[Conflicts % modifiedUsers.Count];
        Conflicts++;
        await _concurrentWrite(conflicting.Entity.Id);
        throw new SimulatedUserConflictException(conflicting);
    }

    private void Arm(Func<Guid, Task> concurrentWrite, Func<int, bool> conflictsOnSave)
    {
        _concurrentWrite = concurrentWrite;
        _conflictsOnSave = conflictsOnSave;
        Saves = 0;
        Conflicts = 0;
    }

    /// <summary>
    /// The simulated conflict, reporting the conflicting user's entry as EF reports the entry of a
    /// real one.
    /// </summary>
    /// <param name="conflicting">The entry of the user written concurrently.</param>
    private sealed class SimulatedUserConflictException(EntityEntry conflicting)
        : DbUpdateConcurrencyException("Simulated concurrent change to a user row.")
    {
        /// <inheritdoc />
        public override IReadOnlyList<EntityEntry> Entries { get; } = [conflicting];
    }
}
