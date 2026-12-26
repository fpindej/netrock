namespace MyProject.Infrastructure.Telemetry;

/// <summary>
/// The name of the meter that holds the application's own instruments (<see cref="AuthenticationMetrics"/>,
/// <see cref="JobMetrics"/>). Each metrics class creates its meter through <see cref="System.Diagnostics.Metrics.IMeterFactory"/>
/// under this name.
/// <para>
/// <c>ConfigureOpenTelemetry</c> in ServiceDefaults repeats the literal in its <c>AddMeter</c> call, because
/// Infrastructure and ServiceDefaults do not reference each other. Change both together, or the instruments
/// still record but nothing exports them.
/// </para>
/// </summary>
internal static class ApplicationMeter
{
    /// <summary>
    /// The meter name, registered with OpenTelemetry by ServiceDefaults.
    /// </summary>
    public const string Name = "MyProject";
}
