using System.Text.Json.Serialization;
using FluentValidation;
using FluentValidation.AspNetCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using MyProject.Infrastructure.Caching.Extensions;
using MyProject.Infrastructure.Cookies.Extensions;
using MyProject.Infrastructure.Features.Admin.Extensions;
using MyProject.Infrastructure.Features.Assistant.Conversion;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Audit.Extensions;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Avatar.Extensions;
using MyProject.Infrastructure.Features.Captcha.Extensions;
using MyProject.Infrastructure.Features.FileStorage.Extensions;
using MyProject.Infrastructure.Features.Email.Extensions;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Identity.Extensions;
using MyProject.Infrastructure.Persistence.Extensions;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Extensions;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Extensions;
using MyProject.WebApi.Features.OpenApi.Extensions;
using MyProject.WebApi.Middlewares;
using MyProject.WebApi.Routing;
using MyProject.WebApi.Shared;
using Serilog;
using LoggerConfigurationExtensions = MyProject.Infrastructure.Logging.Extensions.LoggerConfigurationExtensions;

var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environments.Production;

Log.Logger = LoggerConfigurationExtensions.ConfigureMinimalLogging(environmentName);

try
{
    if (args.Contains("--workspace-history", StringComparer.Ordinal))
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        await WorkspaceHistoryCommand.RunAsync(WebApplication.CreateBuilder().Configuration, args, timeout.Token);
        return;
    }

    if (args.Contains("--prepare-database", StringComparer.Ordinal))
    {
        if (args is not ["--prepare-database"])
        {
            throw new InvalidOperationException("Run --prepare-database alone. Supply database settings through configuration.");
        }

        // Do not register hosted services, HTTP endpoints, job workers or telemetry with owner credentials.
        var preparation = WebApplication.CreateBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await preparation.PrepareDatabaseAsync(timeout.Token);
        Log.Information("Database preparation completed");
        return;
    }

    Log.Information("Starting web host");
    var builder = WebApplication.CreateBuilder(args);

    Log.Debug("Clearing default logger providers");
    // writeToProviders below hands every event of the configured logger to each registered logger provider.
    // Serilog writes the console itself, so the default providers (console, debug, EventSource) would only
    // repeat each event, the console one printing a second copy in its own format. This must run before
    // AddServiceDefaults, or it would also remove the OpenTelemetry provider the events are exported through.
    builder.Logging.ClearProviders();

    Log.Debug("Use Serilog");
    // preserveStaticLogger keeps the static Log.Logger as the console-only bootstrap logger that this file
    // writes to: it ignores the configured levels and never reaches OpenTelemetry. Everything else logs
    // through the configured logger from DI, as the database initialization and the request logging
    // below do.
    builder.Host.UseSerilog((context, _, loggerConfiguration) =>
    {
        LoggerConfigurationExtensions.SetupLogger(context.Configuration, loggerConfiguration);
    }, preserveStaticLogger: true, writeToProviders: true);

    Log.Debug("Adding Aspire service defaults (OpenTelemetry, service discovery, resilience)");
    builder.AddServiceDefaults();

    try
    {
        Log.Debug("Adding TimeProvider");
        builder.Services.AddSingleton(TimeProvider.System);

        Log.Debug("Adding persistence services");
        builder.Services.AddPersistence(builder.Configuration);

        Log.Debug("Adding identity services");
        builder.Services.AddIdentityServices(builder.Configuration);

        Log.Debug("Adding user context");
        builder.Services.AddUserContext();

        Log.Debug("Adding tenant context");
        builder.Services.AddTenantContext();

        Log.Debug("Adding caching");
        builder.Services.AddCaching(builder.Configuration);

        Log.Debug("Adding cookie services");
        builder.Services.AddCookieServices();

        Log.Debug("Adding admin services");
        builder.Services.AddAdminServices();

        Log.Debug("Adding audit services");
        builder.Services.AddAuditServices();

        Log.Debug("Adding email services");
        builder.Services.AddEmailServices(builder.Configuration);

        Log.Debug("Adding file storage services");
        builder.Services.AddFileStorageServices(builder.Configuration);

        Log.Debug("Adding avatar services");
        builder.Services.AddAvatarServices();

        Log.Debug("Adding captcha services");
        builder.Services.AddCaptchaServices();

        Log.Debug("Adding assistant services");
        builder.Services.AddAssistantServices();

        Log.Debug("Adding job scheduling");
        builder.Services.AddJobScheduling(builder.Configuration);

        Log.Debug("Adding permission-based authorization");
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
        builder.Services.AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>();
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, ProblemDetailsAuthorizationHandler>();
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Failed to configure essential services or dependencies.");
        throw;
    }

    Log.Debug("Adding Cors Feature");
    builder.Services.AddCors(builder.Configuration, builder.Environment);

    Log.Debug("Adding Routing => LowercaseUrls, Custom Constraints");
    builder.Services.AddRouting(options =>
    {
        options.LowercaseUrls = true;
        options.ConstraintMap.Add("roleName", typeof(RoleNameRouteConstraint));
        options.ConstraintMap.Add("jobId", typeof(JobIdRouteConstraint));
        options.ConstraintMap.Add("providerName", typeof(ProviderNameRouteConstraint));
        options.ConstraintMap.Add(WorkspaceRoute.ConstraintName, typeof(WorkspaceIdRouteConstraint));
    });

    Log.Debug("Adding ProblemDetails");
    builder.Services.AddProblemDetails(options =>
    {
        options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Instance = context.HttpContext.Request.Path;
            ProblemFactory.EnsureCode(context.ProblemDetails);
        };
    });

    Log.Debug("Adding Controllers");
    builder.Services.AddControllers()
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

    Log.Debug("Adding FluentValidation");
    builder.Services.AddFluentValidationAutoValidation();
    builder.Services.AddValidatorsFromAssemblyContaining<Program>();

    Log.Debug("Adding hosting options");
    builder.Services.AddHostingOptions(builder.Configuration);

    Log.Debug("Adding rate limiting");
    builder.Services.AddRateLimiting(builder.Configuration);

    Log.Debug("ConfigureServices => Setting AddHealthChecks");
    builder.Services.AddApplicationHealthChecks(builder.Configuration);

    Log.Debug("ConfigureServices => Setting AddApiDefinition");
    builder.AddOpenApiSpecification();

    // RunAsync disposes the app on shutdown, but a startup step that throws before it, such as the database
    // initialization, would skip that. await using disposes it on every exit, which flushes the configured
    // logger and the OpenTelemetry exporter, so the events written before a failure are not lost. The second
    // dispose after RunAsync does nothing.
    await using var app = builder.Build();

    // Validate the API keys before database initialization can change any data.
    _ = app.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
    _ = app.Services.GetRequiredService<IOptions<ExternalAuthOptions>>().Value;

    Log.Debug("Setting hosting middleware (forwarded headers, HTTPS)");
    app.UseHostingMiddleware();

    if (!app.Environment.IsProduction())
    {
        Log.Debug("Setting Scalar OpenApi Documentation");
        app.UseOpenApiDocumentation();
    }

    Log.Debug("Setting security headers");
    app.UseSecurityHeaders();

    if (!app.Environment.IsDevelopment())
    {
        Log.Debug("Setting HSTS");
        app.UseHsts();
    }

    Log.Debug("Setting endpoints => MapControllers");
    app.MapControllers();

    Log.Debug("Setting endpoints => MapHealthChecks");
    app.MapHealthCheckEndpoints();

    app.ValidateRequestScopes();

    Log.Debug("Initializing database");
    await app.InitializeDatabaseAsync();

    Log.Debug("Setting UseCors");
    CorsExtensions.UseCors(app);

    Log.Debug("Setting UseMiddleware => OriginValidationMiddleware");
    app.UseMiddleware<OriginValidationMiddleware>();

    Log.Debug("Setting UseSerilogRequestLogging");
    app.UseSerilogRequestLogging(options =>
    {
        // Without an explicit logger the completion event goes to the static bootstrap logger (see
        // UseSerilog above), so it would never reach OpenTelemetry with its UserId and ActorScope.
        options.Logger = app.Services.GetRequiredService<Serilog.ILogger>();

        // PII: a query string can carry personal data, such as an admin user search term (names and
        // emails), so RequestPath stays the bare path. Set explicitly instead of relying on the default.
        options.IncludeQueryInRequestPath = false;
    });

    Log.Debug("Setting UseMiddleware => ExceptionHandlingMiddleware");
    app.UseMiddleware<ExceptionHandlingMiddleware>();

    Log.Debug("Setting UseStatusCodePages");
    app.UseStatusCodePages();

    if (!app.Environment.IsDevelopment())
    {
        Log.Debug("Setting UseHttpsRedirection");
        app.UseHttpsRedirection();
    }

    Log.Debug("Setting UseRouting");
    app.UseRouting();

    Log.Debug("Setting UseAuthentication");
    app.UseAuthentication();

    Log.Debug("Setting UseMiddleware => RequestLogEnrichmentMiddleware");
    app.UseMiddleware<RequestLogEnrichmentMiddleware>();

    Log.Debug("Setting UseRateLimiter");
    app.UseRateLimiter();

    app.UseRequestScope();

    Log.Debug("Setting UseAuthorization");
    app.UseAuthorization();

    Log.Debug("Setting up job scheduling");
    app.UseJobScheduling();

    Log.Debug("Setting \"security\" measure => Redirect to YouTube video to confuse enemies");
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.Value is "/")
        {
            context.Response.Redirect("https://www.youtube.com/watch?v=dQw4w9WgXcQ", permanent: false);
            return;
        }

        await next();
    });

    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    Environment.ExitCode = 1;
}
finally
{
    Log.Information("Shutting down application");
    await Log.CloseAndFlushAsync();
}
