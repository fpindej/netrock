using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Jobs.Services;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Covers the process-local layer of <see cref="JobMutationLock"/>, the only layer without a connection string, and
/// the PostgreSQL advisory layer across instances when a database is provided (see <see cref="PostgresFactAttribute"/>).
/// </summary>
public class JobMutationLockTests
{
    private readonly JobMutationLock _sut = new(connectionString: null);

    [Fact]
    public async Task Acquire_SameJobHeld_WaitsUntilReleased()
    {
        var held = await _sut.AcquireAsync("job-a");

        var waiting = _sut.AcquireAsync("job-a");
        Assert.False(waiting.IsCompleted);

        await held.DisposeAsync();
        await using var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Dispose_Twice_ReleasesOnce()
    {
        var held = await _sut.AcquireAsync("job-a");
        await held.DisposeAsync();
        await held.DisposeAsync();

        // A second release would let both of these in at once
        var first = await _sut.AcquireAsync("job-a");
        var second = _sut.AcquireAsync("job-a");
        Assert.False(second.IsCompleted);

        await first.DisposeAsync();
        await using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Acquire_LockStoreNeverAnswers_ThrowsTimeoutAtTheDeadlineAndReleasesTheStripe()
    {
        // Accepts connections but never answers, so only the lock deadline can end the open; the connection
        // string Timeout is far longer
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = new List<Socket>();
        var accepting = AcceptForeverAsync(listener, accepted);
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var sut = new JobMutationLock(
                $"Host=127.0.0.1;Port={port};Username=u;Password=p;Database=d;Timeout=120;Pooling=false",
                TimeSpan.FromSeconds(1));

            var first = sut.AcquireAsync("job-a");
            Assert.Same(first, await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(10))));
            await Assert.ThrowsAsync<TimeoutException>(() => first);

            // The stripe was released, so the next attempt gets as far as the lock store again within its own deadline
            var second = sut.AcquireAsync("job-a");
            Assert.Same(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(10))));
            await Assert.ThrowsAsync<TimeoutException>(() => second);
            Assert.Equal(2, accepted.Count);
        }
        finally
        {
            listener.Stop();
            await accepting;
            accepted.ForEach(socket => socket.Dispose());
        }
    }

    [PostgresFact]
    public async Task Acquire_SameJobOnAnotherInstance_WaitsUntilReleasedAndLeavesNoAdvisoryLock()
    {
        var connectionString = PostgresFactAttribute.ConnectionString!;
        var jobId = $"job-{Guid.NewGuid():N}";

        // Separate instances have separate stripes, so only the advisory lock can make the second one wait
        var held = await new JobMutationLock(connectionString).AcquireAsync(jobId);
        var waiting = new JobMutationLock(connectionString).AcquireAsync(jobId);

        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, await CountGrantedAdvisoryLocksAsync(connectionString, jobId));

        // Another job is not held up by it
        await using (await new JobMutationLock(connectionString).AcquireAsync($"other-{jobId}"))
        {
        }

        await held.DisposeAsync();
        await using (await waiting.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(1, await CountGrantedAdvisoryLocksAsync(connectionString, jobId));
        }

        // Released by the rollback, even though the connections stay open in the pool
        Assert.Equal(0, await CountGrantedAdvisoryLocksAsync(connectionString, jobId));
    }

    /// <summary>Accepts connections on <paramref name="listener"/> and never answers them, until it is stopped.</summary>
    private static async Task AcceptForeverAsync(TcpListener listener, List<Socket> accepted)
    {
        try
        {
            while (true)
            {
                accepted.Add(await listener.AcceptSocketAsync());
            }
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // Stopped
        }
    }

    /// <summary>Counts the granted job advisory locks on <paramref name="jobId"/> held by any session.</summary>
    private static async Task<long> CountGrantedAdvisoryLocksAsync(string connectionString, string jobId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND granted
              AND classid = @namespace::oid AND objid = hashtext(@jobId)::oid AND objsubid = 2
            """, connection);
        command.Parameters.AddWithValue("namespace", JobMutationLock.AdvisoryLockNamespace);
        command.Parameters.AddWithValue("jobId", jobId);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
