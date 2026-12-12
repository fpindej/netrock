using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

internal static class TestDbContextFactory
{
    public static MyProjectDbContext Create(string? databaseName = null, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptors)
            .Options;

        return new MyProjectDbContext(options);
    }

    /// <summary>
    /// Creates a context on an explicitly shared InMemory store, so several contexts (simulating
    /// concurrent requests) see the same data.
    /// </summary>
    /// <param name="databaseName">The name of the shared database.</param>
    /// <param name="databaseRoot">The root holding the shared database.</param>
    /// <param name="interceptors">Interceptors for this context only.</param>
    public static MyProjectDbContext Create(string databaseName, InMemoryDatabaseRoot databaseRoot,
        params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseInMemoryDatabase(databaseName, databaseRoot)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptors)
            .Options;

        return new MyProjectDbContext(options);
    }
}
