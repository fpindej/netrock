using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;

namespace MyProject.Api.Tests.Fixtures;

/// <summary>
/// API test host that captures every log event through <see cref="Logs"/>, and every log record the
/// OpenTelemetry provider exports through <see cref="ExportedLogs"/>, at the production default log level,
/// and sets each request's raw target the way Kestrel does.
/// </summary>
public sealed class LogCaptureWebApplicationFactory : CustomWebApplicationFactory
{
    /// <summary>Gets the provider that records the application's log events.</summary>
    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>Gets the processor that records the log records the OpenTelemetry provider exports.</summary>
    public ExportedLogRecorder ExportedLogs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // appsettings.Testing.json lowers the default level to Warning, which drops the Information
        // request-completion event. Restore the production default; the appsettings.json overrides
        // for framework categories still apply.
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Serilog:MinimumLevel:Default"] = "Information" }));

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(Logs);
            services.ConfigureOpenTelemetryLoggerProvider(logging => logging.AddProcessor(ExportedLogs));
            services.AddSingleton<IStartupFilter, RawTargetStartupFilter>();
        });
    }

    /// <summary>
    /// Sets the raw request target (the path and query string as sent) at the start of every request, as
    /// Kestrel does. TestServer leaves it empty, and the request-completion event falls back to the bare
    /// path when it is empty, so without this a completion event configured to include the query string
    /// would still leave it out under test.
    /// </summary>
    private sealed class RawTargetStartupFilter : IStartupFilter
    {
        /// <inheritdoc />
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget =
                    context.Request.GetEncodedPathAndQuery();
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
