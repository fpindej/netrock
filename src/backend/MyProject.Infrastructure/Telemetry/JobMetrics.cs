using System.Diagnostics.Metrics;

namespace MyProject.Infrastructure.Telemetry;

/// <summary>
/// Instruments for recurring job executions, on the <see cref="ApplicationMeter.Name"/> meter. Recorded by the
/// recurring job dispatcher only; fire-and-forget jobs, such as email delivery, do not run through it.
/// <para>
/// The <c>job_id</c> tag is the id of a registered recurring job definition, a fixed set chosen in code. Ids that no
/// definition matches are never recorded. Dashboards and alerts query the instrument names, tag keys and tag values,
/// so treat them as frozen.
/// </para>
/// </summary>
internal sealed class JobMetrics
{
    /// <summary>Name of the counter of recurring job executions.</summary>
    internal const string ExecutionsName = "myproject.jobs.executions";

    /// <summary>Name of the counter of recurring job executions that threw.</summary>
    internal const string FailuresName = "myproject.jobs.failures";

    /// <summary>Name of the histogram of recurring job execution durations.</summary>
    internal const string DurationName = "myproject.jobs.duration";

    /// <summary>Tag key for the recurring job id.</summary>
    internal const string JobIdTag = "job_id";

    /// <summary>Tag key for how the execution ended.</summary>
    internal const string OutcomeTag = "outcome";

    /// <summary>Outcome tag value of an execution that completed.</summary>
    internal const string SuccessOutcome = "success";

    /// <summary>Outcome tag value of an execution that threw.</summary>
    internal const string FailureOutcome = "failure";

    /// <summary>
    /// Bucket boundaries in seconds, from short cleanups up to jobs that run for several minutes.
    /// </summary>
    private static readonly double[] DurationBuckets = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600];

    private readonly Counter<long> _executions;
    private readonly Counter<long> _failures;
    private readonly Histogram<double> _duration;

    /// <summary>
    /// Creates the instruments on a meter owned by <paramref name="meterFactory"/>.
    /// </summary>
    /// <param name="meterFactory">The factory that owns and disposes the meter.</param>
    public JobMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(ApplicationMeter.Name);

        _executions = meter.CreateCounter<long>(ExecutionsName, "{execution}",
            "Recurring job executions, by job.");
        _failures = meter.CreateCounter<long>(FailuresName, "{execution}",
            "Recurring job executions that threw, by job.");
        _duration = meter.CreateHistogram(DurationName, "s",
            "Duration of recurring job executions, by job and outcome.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
    }

    /// <summary>
    /// Records one finished execution of a registered recurring job.
    /// </summary>
    /// <param name="jobId">The id of the job definition that ran.</param>
    /// <param name="elapsed">How long the execution took.</param>
    /// <param name="succeeded">Whether the execution completed without throwing.</param>
    public void ExecutionFinished(string jobId, TimeSpan elapsed, bool succeeded)
    {
        var job = new KeyValuePair<string, object?>(JobIdTag, jobId);

        _executions.Add(1, job);
        if (!succeeded)
        {
            _failures.Add(1, job);
        }

        _duration.Record(elapsed.TotalSeconds, job,
            new KeyValuePair<string, object?>(OutcomeTag, succeeded ? SuccessOutcome : FailureOutcome));
    }
}
