using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Extensions;
using Serilog;
using Serilog.Events;

namespace MyProject.Component.Tests.Persistence;

public class SeedUserTests : IDisposable
{
    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();

    public void Dispose()
    {
        _dbContext.Dispose();
        _userManager.Dispose();
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeedUser_ConfirmedButInvitedOrAdministrativelyLocked_DoesNotPromote(bool invited)
    {
        var existing = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = Email,
            EmailConfirmed = true,
            InvitedAt = invited ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null
        };
        _userManager.FindByNameAsync(Email).Returns(existing);
        if (!invited)
        {
            _dbContext.Add(new AdministrativeLock { UserId = existing.Id, LockId = Guid.NewGuid() });
            await _dbContext.SaveChangesAsync();
        }

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger);

        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Warning);
        AssertNoEmailLogged();
    }

    [Fact]
    public async Task SeedUser_RoleAssignmentFails_LogsErrorWithIndexAndCodesWithoutThrowing()
    {
        _userManager.AddToRoleAsync(Arg.Any<ApplicationUser>(), AppRoles.Superuser)
            .Returns(IdentityResult.Failed(new IdentityError
            {
                Code = "ConcurrencyFailure",
                Description = $"Failed for {Email}"
            }));

        var exception = await Record.ExceptionAsync(() =>
            ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger));

        Assert.Null(exception);
        var error = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Error);
        var rendered = error.RenderMessage();
        Assert.Contains("Seed:Users[3]", rendered);
        AssertNoEmailLogged();
        Assert.Contains("ConcurrencyFailure", rendered);
        Assert.DoesNotContain("Failed for", rendered);
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Information);
    }

    [Fact]
    public async Task SeedUser_RoleAssignmentSucceeds_LogsCreationWithoutErrors()
    {
        _userManager.AddToRoleAsync(Arg.Any<ApplicationUser>(), AppRoles.Superuser).Returns(IdentityResult.Success);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger);

        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Error);
        var rendered = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Information).RenderMessage();
        Assert.Contains("Seed:Users[3]", rendered);
        AssertNoEmailLogged();
    }

    [Fact]
    public async Task SeedUser_ExistingUserWithoutRole_AssignsRole()
    {
        var existing = new ApplicationUser { Id = Guid.NewGuid(), UserName = Email, Email = Email, EmailConfirmed = true };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(false);
        _userManager.AddToRoleAsync(existing, AppRoles.Superuser).Returns(IdentityResult.Success);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger);

        await _userManager.Received(1).AddToRoleAsync(existing, AppRoles.Superuser);
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Error);
        var rendered = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Information).RenderMessage();
        Assert.Contains("Seed:Users[3]", rendered);
        Assert.Contains(existing.Id.ToString(), rendered);
        AssertNoEmailLogged();
    }

    [Fact]
    public async Task SeedUser_ExistingUnconfirmedUser_DoesNotAssignRole()
    {
        // Registration is anonymous and leaves the email unconfirmed, so this account could have
        // been registered by anyone under the configured email.
        var existing = new ApplicationUser { Id = Guid.NewGuid(), UserName = Email, Email = Email, EmailConfirmed = false };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(false);

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger);

        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        var rendered = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Warning).RenderMessage();
        Assert.Contains("Seed:Users[3]", rendered);
        Assert.Contains(existing.Id.ToString(), rendered);
        AssertNoEmailLogged();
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

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger);

        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        await _userManager.DidNotReceive().CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        Assert.DoesNotContain(_sink.Events, e => e.Level >= LogEventLevel.Warning);
        AssertNoEmailLogged();
    }

    [Fact]
    public async Task SeedUser_CreationFails_LogsErrorWithIndexAndCodesWithoutThrowing()
    {
        _userManager.CreateAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Failed(new IdentityError { Code = "InvalidEmail", Description = $"Email '{Email}' is invalid." }));

        await ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger);

        await _userManager.DidNotReceive().AddToRoleAsync(Arg.Any<ApplicationUser>(), Arg.Any<string>());
        var rendered = Assert.Single(_sink.Events).RenderMessage();
        Assert.Contains("Seed:Users[3]", rendered);
        Assert.Contains("InvalidEmail", rendered);
        AssertNoEmailLogged();
    }

    /// <summary>
    /// Asserts that no event carries the configured email, full or masked. The entry index and the user ID identify the account.
    /// </summary>
    private void AssertNoEmailLogged()
        => Assert.DoesNotContain(_sink.Events, e =>
            e.RenderMessage().Contains('@') || e.Properties.Values.Any(value => value.ToString().Contains('@')));

    [Fact]
    public async Task SeedUser_ExistingUserRoleAssignmentFails_LogsErrorWithoutThrowing()
    {
        var existing = new ApplicationUser { Id = Guid.NewGuid(), UserName = Email, Email = Email, EmailConfirmed = true };
        _userManager.FindByNameAsync(Email).Returns(existing);
        _userManager.IsInRoleAsync(existing, AppRoles.Superuser).Returns(false);
        _userManager.AddToRoleAsync(existing, AppRoles.Superuser)
            .Returns(IdentityResult.Failed(new IdentityError { Code = "ConcurrencyFailure", Description = $"Failed for {Email}" }));

        var exception = await Record.ExceptionAsync(() =>
            ApplicationBuilderExtensions.SeedUserAsync(_userManager, _dbContext, Email, "P@ssw0rd!", AppRoles.Superuser, 3, _logger));

        Assert.Null(exception);
        var rendered = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Error).RenderMessage();
        Assert.Contains("Seed:Users[3]", rendered);
        Assert.Contains(existing.Id.ToString(), rendered);
        AssertNoEmailLogged();
        Assert.Contains("ConcurrencyFailure", rendered);
        Assert.DoesNotContain(_sink.Events, e => e.Level == LogEventLevel.Information);
    }
}
