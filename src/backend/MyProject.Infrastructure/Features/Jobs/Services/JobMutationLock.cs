using Npgsql;

namespace MyProject.Infrastructure.Features.Jobs.Services;

/// <summary>
/// Per-job mutation lock in two layers: a process-local semaphore stripe, then a PostgreSQL transaction-scoped
/// advisory lock keyed by the job id.
/// <para>
/// The advisory lock is taken on a dedicated connection and transaction of its own, never on the caller's
/// <c>DbContext</c>: the job mutation's own writes (pause state, audit events) commit independently, so an audit
/// event written before a later step throws is not rolled back with it. Disposing the handle rolls the lock
/// transaction back, which releases the advisory lock; closing the connection does the same if the process dies.
/// </para>
/// <para>
/// The process-local stripe runs first, so overlapping mutations in one process wait in memory rather than each
/// holding a pooled connection. Stripes are fixed in number, so arbitrary job ids from the URL cannot grow memory;
/// two ids sharing a stripe only wait for each other. Without a connection string only the stripe is taken, which
/// serializes a single instance (and the InMemory test database, which has no advisory locks).
/// </para>
/// <para>
/// Each held lock uses one pooled connection on top of the mutation's own <c>DbContext</c> connection, from the same
/// pool, so a process holds at most one extra connection per stripe for job locks.
/// </para>
/// </summary>
/// <param name="connectionString">The PostgreSQL connection string, or <c>null</c> for the process-local lock only.</param>
/// <param name="lockTimeout">The longest one acquisition may take, across both layers.</param>
/// <param name="timeProvider">Monotonic clock for measuring elapsed time and enforcing the database deadline.</param>
internal sealed class JobMutationLock(string? connectionString, TimeSpan lockTimeout, TimeProvider timeProvider) : IJobMutationLock
{
    /// <summary>
    /// First key of the two-key advisory lock (<c>pg_advisory_xact_lock(int, int)</c>), so job locks never collide
    /// with advisory locks taken for anything else. The second key is <c>hashtext(jobId)</c>.
    /// </summary>
    internal const int AdvisoryLockNamespace = 0x4A4F4253;

    /// <summary>
    /// The default longest a mutation waits for the lock before failing. One deadline covers the whole acquisition:
    /// the stripe wait, then the connection open (including a wait for a free pooled connection), the transaction
    /// start and the advisory lock wait share what is left of it. The methods of <c>IJobManagementService</c> take
    /// no cancellation token, so the wait is bounded here.
    /// </summary>
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(15);

    private const int StripeCount = 64;

    private readonly SemaphoreSlim[] _stripes =
        Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Creates the lock with the default timeout of 15 seconds.
    /// </summary>
    /// <param name="connectionString">The PostgreSQL connection string, or <c>null</c> for the process-local lock only.</param>
    public JobMutationLock(string? connectionString) : this(connectionString, DefaultLockTimeout, TimeProvider.System)
    {
    }

    /// <inheritdoc />
    public async Task<IAsyncDisposable> AcquireAsync(string jobId)
    {
        var started = timeProvider.GetTimestamp();
        var stripe = _stripes[(uint)StringComparer.Ordinal.GetHashCode(jobId) % StripeCount];
        if (!await stripe.WaitAsync(lockTimeout))
        {
            throw LockTimedOut();
        }

        if (connectionString is null)
        {
            return new Handle(stripe, connection: null);
        }

        var remaining = lockTimeout - timeProvider.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero)
        {
            stripe.Release();
            throw LockTimedOut();
        }

        var deadline = new CancellationTokenSource(remaining, timeProvider);
        var locking = OpenLockedConnectionAsync(connectionString, jobId, started, deadline.Token);
        try
        {
            // Npgsql does not honour the token while it waits for the server during the connection handshake, so
            // the deadline is enforced here rather than trusted to the open
            var connection = await locking.WaitAsync(deadline.Token);
            deadline.Dispose();
            return new Handle(stripe, connection);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _ = CloseAbandonedAsync(locking, deadline);
            stripe.Release();
            throw LockTimedOut();
        }
        catch
        {
            deadline.Dispose();
            stripe.Release();
            throw;
        }
    }

    /// <summary>
    /// Opens a dedicated connection, starts a transaction and takes the advisory lock on <paramref name="jobId"/> in
    /// it, waiting no longer than what is left of the deadline that began at <paramref name="started"/>.
    /// </summary>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <param name="started">The timestamp the acquisition began at.</param>
    /// <param name="cancellationToken">Cancelled at the deadline.</param>
    /// <returns>The open connection whose transaction holds the advisory lock.</returns>
    private async Task<NpgsqlConnection> OpenLockedConnectionAsync(
        string connectionString, string jobId, long started, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(cancellationToken);

            // Whole milliseconds only, and never 0, which PostgreSQL reads as no timeout at all
            var remainingMs = (int)(lockTimeout - timeProvider.GetElapsedTime(started)).TotalMilliseconds;
            if (remainingMs <= 0)
            {
                throw LockTimedOut();
            }

            // lock_timeout bounds the advisory lock wait (PostgreSQL fails it with lock_not_available)
            await using (var timeout = new NpgsqlCommand(
                $"SET LOCAL lock_timeout = '{remainingMs}ms'", connection, transaction))
            {
                await timeout.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var advisoryLock = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(@namespace, hashtext(@jobId))", connection, transaction))
            {
                advisoryLock.Parameters.AddWithValue("namespace", AdvisoryLockNamespace);
                advisoryLock.Parameters.AddWithValue("jobId", jobId);
                await advisoryLock.ExecuteNonQueryAsync(cancellationToken);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Closes the connection of an acquisition abandoned at its deadline once the attempt ends, so an advisory lock
    /// granted after the deadline is released rather than held on a leaked connection.
    /// </summary>
    /// <param name="locking">The abandoned acquisition.</param>
    /// <param name="deadline">Its deadline, disposed once the attempt ends.</param>
    private static async Task CloseAbandonedAsync(Task<NpgsqlConnection> locking, CancellationTokenSource deadline)
    {
        try
        {
            await (await locking).DisposeAsync();
        }
        catch (Exception)
        {
            // The attempt failed and has already closed its own connection
        }
        finally
        {
            deadline.Dispose();
        }
    }

    /// <summary>
    /// Creates the exception thrown when the lock is not acquired before the deadline.
    /// </summary>
    private static TimeoutException LockTimedOut() =>
        new("Timed out waiting for another mutation of the same job to finish.");

    /// <summary>
    /// Releases the advisory lock (by closing its connection, which rolls the lock transaction back) and then the
    /// stripe. Disposing twice releases once.
    /// </summary>
    private sealed class Handle(SemaphoreSlim stripe, NpgsqlConnection? connection) : IAsyncDisposable
    {
        private int _disposed;

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            try
            {
                if (connection is not null)
                {
                    await connection.DisposeAsync();
                }
            }
            finally
            {
                stripe.Release();
            }
        }
    }
}
