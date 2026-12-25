using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence.Extensions;

namespace MyProject.Api.Tests.Persistence;

/// <summary>
/// Database initialization at startup logs through the configured Serilog logger, so its events reach the
/// logger providers, the path the OpenTelemetry log exporter reads. Program.cs keeps the static Serilog
/// logger as the console-only bootstrap logger, so an event written there is never captured here. A startup
/// that fails still disposes the application, so the providers flush what was written before the failure.
/// Each test starts a host of its own: the fresh InMemory database makes the seeder create every role.
/// </summary>
public class DatabaseInitializationLoggingTests
{
    private const string SeededEmail = "seed.logging.probe@example.com";
    private const string MissingPasswordEmail = "seed.logging.missing-password@example.com";
    private const string InvalidRoleEmail = "seed.logging.invalid-role@example.com";
    private const string Password = "Seed-Passw0rd";

    // A password in the role slot, as when a deployment swaps the Password and Role variables.
    private const string PasswordInRoleSlot = "Role-Slot-Passw0rd";

    private const string CreatedRoleTemplate = "Seed: created role {RoleName}";

    private static readonly string? SeederCategory = typeof(ApplicationBuilderExtensions).FullName;

    [Fact]
    public async Task Startup_RoleSeedingEventsReachTheLoggerProviders()
    {
        await using var factory = new LogCaptureWebApplicationFactory();

        StartHost(factory);

        var createdRoleEvents = factory.Logs.Events
            .Where(e => e.Template == CreatedRoleTemplate)
            .ToList();
        Assert.Equal(
            AppRoles.All.Order(StringComparer.Ordinal),
            createdRoleEvents.Select(e => e.Property<string>("RoleName")).Order(StringComparer.Ordinal));
        // The seeder names itself as the source, so its events can be found among the exported logs.
        Assert.All(createdRoleEvents, e => Assert.Equal(SeederCategory, e.Category));
    }

    [Fact]
    public async Task Startup_UserSeedingEventsReachTheLoggerProvidersWithoutTheEmailOrPassword()
    {
        await using var factory = new LogCaptureWebApplicationFactory();
        await using var seedingFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Seed:Users:0:Email"] = SeededEmail,
                    ["Seed:Users:0:Password"] = Password,
                    ["Seed:Users:0:Role"] = AppRoles.User,
                    ["Seed:Users:1:Email"] = MissingPasswordEmail,
                    ["Seed:Users:1:Role"] = AppRoles.User,
                    ["Seed:Users:2:Email"] = InvalidRoleEmail,
                    ["Seed:Users:2:Password"] = Password,
                    ["Seed:Users:2:Role"] = PasswordInRoleSlot
                })));

        StartHost(seedingFactory);

        // The derived host writes to the parent factory's provider.
        var events = factory.Logs.Events;
        var created = Assert.Single(events, e => e.Template == "Seed:Users[{Index}] created as user '{TargetUserId}' with role {Role}");
        Assert.Equal(0, created.Property<int>("Index"));
        Assert.NotEqual(Guid.Empty, created.Property<Guid>("TargetUserId"));
        Assert.Equal(AppRoles.User, created.Property<string>("Role"));

        var missingPassword = Assert.Single(events, e =>
            e.Template == "Seed:Users[{Index}] is missing Email or Password - skipping");
        Assert.Equal(1, missingPassword.Property<int>("Index"));

        var invalidRole = Assert.Single(events, e =>
            e.Template == "Seed:Users[{Index}] has an invalid role - skipping. Valid roles: {ValidRoles}");
        Assert.Equal(2, invalidRole.Property<int>("Index"));

        // The seeding events above were captured, so the scan cannot pass on an empty capture.
        Assert.All(events.SelectMany(e => e.RenderedTexts()), text =>
        {
            Assert.DoesNotContain(SeededEmail, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("s***@", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(MissingPasswordEmail, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(InvalidRoleEmail, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Password, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(PasswordInRoleSlot, text, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task StartupFailure_DisposesTheLoggerProvidersSoTheyFlush()
    {
        var provider = new DisposalSignalingLoggerProvider();
        await using var factory = new LogCaptureWebApplicationFactory();
        await using var failingFactory = factory.WithWebHostBuilder(builder =>
        {
            // User seeding runs after role seeding, so startup fails after the role events were written.
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Seed:Users:0:Email"] = SeededEmail,
                    ["Seed:Users:0:Password"] = Password,
                    ["Seed:Users:0:Role"] = AppRoles.User
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddScoped<UserManager<ApplicationUser>>(_ =>
                    throw new InvalidOperationException("Startup failure probe"));
                services.AddSingleton<ILoggerProvider>(_ => provider);
            });
        });

        // The host never starts. How the factory reports that is not under test.
        _ = Record.Exception(() => StartHost(failingFactory));

        Assert.Contains(factory.Logs.Events, e => e.Template == CreatedRoleTemplate);
        // Until the test disposes the factory, only the entry point can dispose the application. Times out
        // when the failed startup leaves the application undisposed.
        await provider.Disposed.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Starts the host. The entry point initializes the database before it starts the host, and the
    /// factory waits for the host to start, so every seeding event has been written on return.
    /// </summary>
    private static void StartHost(WebApplicationFactory<Program> factory) => _ = factory.Services;

    /// <summary>
    /// A logger provider that signals its disposal. Registered through a factory, it is owned by the
    /// container, which disposes it with the application, as it does the OpenTelemetry logger provider:
    /// that provider exports its last batch of events then.
    /// </summary>
    private sealed class DisposalSignalingLoggerProvider : ILoggerProvider
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets a task that completes when the provider is disposed.</summary>
        public Task Disposed => _disposed.Task;

        /// <inheritdoc />
        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;

        /// <inheritdoc />
        public void Dispose() => _disposed.TrySetResult();
    }
}
