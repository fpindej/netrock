using Hangfire;
using Hangfire.Common;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Features.Jobs.Models;
using MyProject.Infrastructure.Features.Jobs.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Extensions;

/// <summary>
/// The startup restore of pause state applies each paused job under its job lock and only if its row is still there
/// once the lock is held, so a resume or removal made on another instance meanwhile is not undone.
/// </summary>
public sealed class JobPauseStateRestoreTests : IDisposable
{
    private const string OriginalCron = "0 3 * * *";

    // PausedJobCrons is static and shared by every test, so each test works on job ids of its own
    private readonly string _jobId = $"paused-job-{Guid.NewGuid():N}";

    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly MyProjectDbContext _dbContext;
    private readonly RecordingJobMutationLock _jobMutationLock = new();
    private readonly IRecurringJobManager _jobManager = Substitute.For<IRecurringJobManager>();
    private readonly ServiceProvider _provider;

    public JobPauseStateRestoreTests()
    {
        _dbContext = TestDbContextFactory.Create(_databaseName, _databaseRoot);

        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(_databaseName, _databaseRoot));
        services.AddSingleton<IJobMutationLock>(_jobMutationLock);
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        JobManagementService.PausedJobCrons.TryRemove(_jobId, out _);
        _provider.Dispose();
        _dbContext.Dispose();
    }

    private async Task MarkPausedAsync()
    {
        _dbContext.PausedJobs.Add(new PausedJob
        {
            Id = Guid.NewGuid(),
            JobId = _jobId,
            OriginalCron = OriginalCron,
            PausedAt = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        await _dbContext.SaveChangesAsync();
    }

    private Task RestoreAsync() =>
        ApplicationBuilderExtensions.RestorePauseStateAsync(_jobManager, _provider, Substitute.For<ILogger>());

    [Fact]
    public async Task RestorePauseState_PausedJob_AppliesNeverCronUnderTheJobLock()
    {
        await MarkPausedAsync();

        await RestoreAsync();

        _jobManager.Received(1).AddOrUpdate(
            _jobId, Arg.Any<Job>(), JobManagementService.NeverCron, Arg.Any<RecurringJobOptions>());
        Assert.Equal(OriginalCron, JobManagementService.PausedJobCrons[_jobId]);
        Assert.Equal([_jobId], _jobMutationLock.AcquiredJobIds);
        Assert.Equal(0, _jobMutationLock.HeldCount);
    }

    [Fact]
    public async Task RestorePauseState_ResumedOnAnotherInstanceBeforeTheLock_LeavesTheJobOnItsSchedule()
    {
        await MarkPausedAsync();
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;

        // Another instance resumes the job after the candidate rows are read and before this restore takes the lock:
        // it deletes the row and puts the job back on its cron while holding the lock
        _jobMutationLock.BeforeAcquired = async jobId =>
        {
            await using var otherInstance = TestDbContextFactory.Create(_databaseName, _databaseRoot);
            otherInstance.PausedJobs.RemoveRange(otherInstance.PausedJobs.Where(p => p.JobId == jobId));
            await otherInstance.SaveChangesAsync();
        };

        await RestoreAsync();

        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        Assert.Equal(0, _jobMutationLock.HeldCount);
    }

    [Fact]
    public async Task RestorePauseState_NothingPaused_TakesNoLock()
    {
        await RestoreAsync();

        Assert.Empty(_jobMutationLock.AcquiredJobIds);
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
    }

    /// <summary>
    /// Records which job locks were taken and how many are still held, and runs <see cref="BeforeAcquired"/> just
    /// before handing out each lock, the moment an overlapping mutation that held it before would have finished.
    /// </summary>
    private sealed class RecordingJobMutationLock : IJobMutationLock
    {
        private int _heldCount;

        public Func<string, Task>? BeforeAcquired { get; set; }

        public List<string> AcquiredJobIds { get; } = [];

        public int HeldCount => _heldCount;

        public async Task<IAsyncDisposable> AcquireAsync(string jobId)
        {
            if (BeforeAcquired is not null)
            {
                await BeforeAcquired(jobId);
            }

            AcquiredJobIds.Add(jobId);
            Interlocked.Increment(ref _heldCount);
            return new Handle(this);
        }

        private sealed class Handle(RecordingJobMutationLock owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Decrement(ref owner._heldCount);
                return ValueTask.CompletedTask;
            }
        }
    }
}
