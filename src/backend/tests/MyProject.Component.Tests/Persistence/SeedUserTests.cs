using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence.Extensions;
using MyProject.Shared;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace MyProject.Component.Tests.Persistence;

public class SeedUserTests
{
    private const string Email = "seed.operator@example.com";

    private readonly UserManager<ApplicationUser> _userManager = IdentityMockHelpers.CreateMockUserManager();
    private readonly CollectingSink _sink = new();
    private readonly ILogger _logger;

    public SeedUserTests()
    {
        _logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(_sink).CreateLogger();
        _userManager.FindByNameAsync(Email).Returns((ApplicationUser?)null);
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>()).Returns(IdentityResult.Success);
    }

    [Fact]
    public async Task SeedUser_RoleAssignmentFails_LogsErrorWithMaskedEmailAndCodesWithoutThrowing()
    {
        _userManager.AddToRoleAsync(Arg.Any<ApplicationUser>(), AppRoles.Superuser)
            .Returns(IdentityResult.Failed(new IdentityError
            {
                Code = "ConcurrencyFailure",
                Description = $"Failed for {Email}"
            }));

        var exception = await Record.ExceptionAsync(() =>
            ApplicationBuilderExtensions.SeedUserAsync(_userManager, Email, "P@ssw0rd!", AppRoles.Superuser, 0, _logger));

        Assert.Null(exception);
        var error = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Error);
        var rendered = error.RenderMessage();
        Assert.Contains(PiiMasker.MaskEmail(Email), rendered);
        Assert.Contains("ConcurrencyFailure", rendered);
        Assert.DoesNotContain(Email, rendered);
        Assert.DoesNotContain("Failed for", rendered);
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Information);
    }

    [Fact]
    public async Task SeedUser_RoleAssignmentSucceeds_LogsCreationWithoutErrors()
    {
        _userManager.AddToRoleAsync(Arg.Any<ApplicationUser>(), AppRoles.Superuser).Returns(IdentityResult.Success);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, Email, "P@ssw0rd!", AppRoles.Superuser, 0, _logger);

        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Error);
        Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Information);
    }

    [Fact]
    public async Task SeedUser_ExistingUserWithoutRole_AssignsRole()
    {
        var existing = new ApplicationUser { UserName = Email, Email = Email, EmailConfirmed = true };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(false);
        _userManager.AddToRoleAsync(existing, AppRoles.Superuser).Returns(IdentityResult.Success);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, Email, "P@ssw0rd!", AppRoles.Superuser, 0, _logger);

        await _userManager.Received(1).AddToRoleAsync(existing, AppRoles.Superuser);
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Error);
        Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Information);
    }

    [Fact]
    public async Task SeedUser_ExistingUnconfirmedUser_DoesNotAssignRole()
    {
        // Registration is anonymous and leaves the email unconfirmed, so this account could have
        // been registered by anyone under the configured email.
        var existing = new ApplicationUser { UserName = Email, Email = Email, EmailConfirmed = false };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(false);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, Email, "P@ssw0rd!", AppRoles.Superuser, 0, _logger);

        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        var rendered = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Warning).RenderMessage();
        Assert.Contains(PiiMasker.MaskEmail(Email), rendered);
        Assert.DoesNotContain(Email, rendered);
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Error);
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Information);
    }

    [Fact]
    public async Task SeedUser_ExistingUserWithRole_Skips()
    {
        // Unconfirmed on purpose: pins the role check ahead of the email-confirmation check.
        var existing = new ApplicationUser { UserName = Email, Email = Email, EmailConfirmed = false };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(true);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, Email, "P@ssw0rd!", AppRoles.Superuser, 0, _logger);

        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        Assert.DoesNotContain(_sink.Events, e => e.Level >= LogEventLevel.Warning);
    }

    [Fact]
    public async Task SeedUser_ExistingUserRoleAssignmentFails_LogsErrorWithoutThrowing()
    {
        var existing = new ApplicationUser { UserName = Email, Email = Email, EmailConfirmed = true };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(false);
        _userManager.AddToRoleAsync(existing, AppRoles.Superuser)
            .Returns(IdentityResult.Failed(new IdentityError { Code = "ConcurrencyFailure", Description = $"Failed for {Email}" }));

        var exception = await Record.ExceptionAsync(() =>
            ApplicationBuilderExtensions.SeedUserAsync(_userManager, Email, "P@ssw0rd!", AppRoles.Superuser, 0, _logger));

        Assert.Null(exception);
        var rendered = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Error).RenderMessage();
        Assert.Contains(PiiMasker.MaskEmail(Email), rendered);
        Assert.Contains("ConcurrencyFailure", rendered);
        Assert.DoesNotContain(Email, rendered);
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Information);
    }

    /// <summary>
    /// Serilog sink that records every event for assertions.
    /// </summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        /// <summary>Gets the captured events in emission order.</summary>
        public IReadOnlyList<LogEvent> Events => _events;

        /// <inheritdoc />
        public void Emit(LogEvent logEvent) => _events.Add(logEvent);
    }
}
