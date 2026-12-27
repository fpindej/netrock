using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using MyProject.Infrastructure.Features.Jobs.Services;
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
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var clock = new FakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(1);
        var sut = new JobMutationLock(
            $"Host=127.0.0.1;Port={port};Username=u;Password=p;Database=d;Timeout=120;Pooling=false",
            timeout, clock);

        // Only advance the lock deadline after Npgsql has sent its handshake. The second connection
        // proves that the first timeout released the same job's stripe. The real timer only bounds a hung test.
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var acquiring = sut.AcquireAsync("job-a");
            using var socket = await listener.AcceptSocketAsync(safety.Token);
            Assert.Equal(1, await socket.ReceiveAsync(new byte[1], SocketFlags.None, safety.Token));
            clock.Advance(timeout - TimeSpan.FromMilliseconds(1));
            Assert.False(acquiring.IsCompleted);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAsync<TimeoutException>(() => acquiring.WaitAsync(safety.Token));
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
