using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.FileStorage;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Constructs account administration with real role checks for lock and sign-in races.</summary>
internal static class AdminLockFixture
{
    internal static AdminService Create(MyProjectDbContext context, TimeProvider clock,
        ITemplatedEmailSender emailSender, ILogger<AdminService> logger, HybridCache? cache = null,
        RoleManager<ApplicationRole>? roleManager = null)
    {
        var authOptions = CreateAuthOptions();
        return new AdminService(
            new ScriptedUserManager(context),
            roleManager ?? IdentityMockHelpers.CreateMockRoleManager(),
            context,
            cache ?? Substitute.For<HybridCache>(),
            clock,
            emailSender,
            new EmailTokenService(context, clock, authOptions),
            Substitute.For<IAuditService>(),
            new RoleAuthorityResolver(context),
            new SingleTenantContext(),
            new PlatformOperatorGuard(context),
            Substitute.For<IFileStorageService>(),
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            logger);
    }

    internal static IOptions<AuthenticationOptions> CreateAuthOptions() => Options.Create(new AuthenticationOptions
    {
        Jwt = new AuthenticationOptions.JwtOptions
        {
            Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
            Issuer = "test-issuer",
            Audience = "test-audience"
        }
    });
}
