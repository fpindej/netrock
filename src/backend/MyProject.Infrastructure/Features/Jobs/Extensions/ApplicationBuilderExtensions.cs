using System.Diagnostics;
using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Infrastructure.Features.Jobs.Options;
using MyProject.Infrastructure.Features.Jobs.Services;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Logging;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Infrastructure.Tenancy;
using Serilog.Context;

namespace MyProject.Infrastructure.Features.Jobs.Extensions;

/// <summary>
/// Extension methods for configuring the Hangfire middleware pipeline and registering recurring jobs.
/// </summary>
public static class ApplicationBuilderExtensions
{
    /// <summary>
    /// Root service provider captured at startup, used by <see cref="ExecuteJobAsync"/>
    /// to create a fresh DI scope per job execution. Stored statically because Hangfire
    /// serializes job arguments as JSON - <see cref="IServiceProvider"/> is not serializable.
    /// </summary>
    private static IServiceProvider? _rootServiceProvider;

    /// <summary>
    /// Configures the Hangfire dashboard (development only) and registers all recurring jobs
    /// discovered via <see cref="IRecurringJobDefinition"/> implementations.
    /// <para>
    /// In development, the built-in Hangfire dashboard is available at <c>/hangfire</c>
    /// without a login, from the local machine only (Hangfire's default filter). In production, use the admin API endpoints instead.
    /// </para>
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder for chaining.</returns>
    public static IApplicationBuilder UseJobScheduling(this IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(ApplicationBuilderExtensions));

        var options = app.ApplicationServices.GetRequiredService<IOptions<JobSchedulingOptions>>().Value;

        if (!options.Enabled)
        {
            logger.LogInformation("Job scheduling is disabled via configuration");
            return app;
        }

        _rootServiceProvider = app.ApplicationServices;

        var env = app.ApplicationServices.GetRequiredService<IHostEnvironment>();

        if (env.IsDevelopment())
        {
            app.UseHangfireDashboard("/hangfire");
            logger.LogInformation("Hangfire dashboard enabled at /hangfire (development only)");
        }

        var jobManager = app.ApplicationServices.GetRequiredService<IRecurringJobManager>();

        RegisterRecurringJobs(jobManager, app.ApplicationServices, logger);
        RestorePauseStateAsync(jobManager, app.ApplicationServices, logger).GetAwaiter().GetResult();

        return app;
    }

    private static void RegisterRecurringJobs(
        IRecurringJobManager jobManager, IServiceProvider serviceProvider, ILogger logger)
    {
        using var scope = serviceProvider.CreateScope();
        var jobDefinitions = scope.ServiceProvider.GetServices<IRecurringJobDefinition>().ToList();

        if (jobDefinitions.Count == 0)
        {
            logger.LogWarning("No IRecurringJobDefinition implementations found - no jobs registered");
            return;
        }

        foreach (var job in jobDefinitions)
        {
            jobManager.AddOrUpdate(
                job.JobId,
                () => ExecuteJobAsync(job.JobId),
                job.CronExpression);

            logger.LogInformation("Registered recurring job '{JobId}' with cron '{CronExpression}'",
                job.JobId, job.CronExpression);
        }

        logger.LogInformation("Registered {Count} recurring job(s)", jobDefinitions.Count);
    }

    /// <summary>
    /// Loads persisted pause state from the database and overrides paused jobs with a never-firing cron.
    /// Called once at startup after <see cref="RegisterRecurringJobs"/> to restore pause state.
    /// <para>
    /// Each paused job is applied under its <see cref="IJobMutationLock"/>, re-reading its row there, so a resume or
    /// removal made on another instance meanwhile is not undone: a job whose row is gone is left on its schedule.
    /// A lock that cannot be acquired in time throws and fails startup, as a database that cannot be read does.
    /// </para>
    /// </summary>
    /// <param name="jobManager">The recurring job manager to apply the pause to.</param>
    /// <param name="serviceProvider">The root provider to create the restore's DI scope from.</param>
    /// <param name="logger">The logger for restored pause states.</param>
    internal static async Task RestorePauseStateAsync(
        IRecurringJobManager jobManager, IServiceProvider serviceProvider, ILogger logger)
    {
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var jobMutationLock = scope.ServiceProvider.GetRequiredService<IJobMutationLock>();

        // Candidates only: each row is read again under its job's lock before it is applied
        var pausedJobIds = await dbContext.PausedJobs.Select(p => p.JobId).ToListAsync();

        if (pausedJobIds.Count == 0)
        {
            return;
        }

        var restoredCount = 0;
        foreach (var jobId in pausedJobIds)
        {
            await using var mutationLock = await jobMutationLock.AcquireAsync(jobId);

            var pausedJob = await dbContext.PausedJobs.AsNoTracking().FirstOrDefaultAsync(p => p.JobId == jobId);
            if (pausedJob is null)
            {
                JobManagementService.PausedJobCrons.TryRemove(jobId, out _);
                logger.LogInformation("Job '{JobId}' was resumed or removed meanwhile, pause state not restored", jobId);
                continue;
            }

            JobManagementService.PausedJobCrons[jobId] = pausedJob.OriginalCron;

            jobManager.AddOrUpdate(
                jobId,
                () => ExecuteJobAsync(jobId),
                JobManagementService.NeverCron);
            restoredCount++;

            logger.LogInformation(
                "Restored pause state for job '{JobId}' (original cron: '{OriginalCron}')",
                jobId, pausedJob.OriginalCron);
        }

        logger.LogInformation("Restored {Count} paused job state(s) from database", restoredCount);
    }

    /// <summary>
    /// Resolves a job definition from DI and executes it.
    /// This indirection ensures each execution gets a fresh DI scope with proper lifetime management.
    /// <para>
    /// Only the <paramref name="jobId"/> string is passed through Hangfire's serialization -
    /// the service provider is accessed from the static field captured at startup.
    /// Hangfire persists a reference to this exact method, so its signature must not change.
    /// </para>
    /// </summary>
    /// <param name="jobId">The job identifier to resolve and execute.</param>
    public static Task ExecuteJobAsync(string jobId)
    {
        return _rootServiceProvider is null
            ? Task.CompletedTask
            : RunJobAsync(_rootServiceProvider, jobId);
    }

    /// <summary>
    /// Creates a fresh DI scope from <paramref name="rootServiceProvider"/>, switches it to
    /// <see cref="TenantScope.System"/> before anything else is resolved, then resolves and runs
    /// the job definition. Recurring jobs are trusted platform work and run outside any request.
    /// Every event logged from then on in the job's async flow, by the dispatcher or the job, carries
    /// <see cref="LogPropertyNames.ActorScope"/> <see cref="ActorScopes.System"/>.
    /// Each execution of a registered job is recorded in <see cref="JobMetrics"/>.
    /// </summary>
    /// <param name="rootServiceProvider">The root provider to create the job's DI scope from.</param>
    /// <param name="jobId">The job identifier to resolve and execute.</param>
    internal static async Task RunJobAsync(IServiceProvider rootServiceProvider, string jobId)
    {
        var logger = rootServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(ApplicationBuilderExtensions));

        using var scope = rootServiceProvider.CreateScope();
        EnterSystemScope(scope.ServiceProvider);
        using var actorScopeTag = LogContext.PushProperty(LogPropertyNames.ActorScope, ActorScopes.System);

        var jobDefinitions = scope.ServiceProvider.GetServices<IRecurringJobDefinition>();
        var job = jobDefinitions.FirstOrDefault(j => j.JobId == jobId);

        if (job is null)
        {
            logger.LogWarning("No IRecurringJobDefinition found for job '{JobId}' - skipping execution", jobId);
            return;
        }

        // Only a registered definition is measured, so the job_id tag stays within the ids chosen in code
        var metrics = rootServiceProvider.GetRequiredService<JobMetrics>();

        logger.LogInformation("Executing job '{JobId}'", jobId);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await job.ExecuteAsync();
            stopwatch.Stop();
            metrics.ExecutionFinished(job.JobId, stopwatch.Elapsed, succeeded: true);
            logger.LogInformation("Job '{JobId}' completed in {ElapsedMs}ms", jobId, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            metrics.ExecutionFinished(job.JobId, stopwatch.Elapsed, succeeded: false);
            logger.LogError(ex, "Job '{JobId}' failed after {ElapsedMs}ms", jobId, stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    /// <summary>
    /// Switches the job's DI scope to <see cref="TenantScope.System"/>. The setter is not in DI,
    /// so it is reached through the scope's <see cref="ITenantContext"/>; a context that cannot be
    /// set fails the job rather than letting it run in the request default scope.
    /// </summary>
    /// <param name="scopedProvider">The job's scoped service provider.</param>
    private static void EnterSystemScope(IServiceProvider scopedProvider)
    {
        if (scopedProvider.GetRequiredService<ITenantContext>() is not ITenantScopeSetter setter)
        {
            throw new InvalidOperationException(
                "The registered ITenantContext cannot be switched to the system scope; refusing to run the job.");
        }

        setter.SetScope(TenantScope.System);
    }
}
