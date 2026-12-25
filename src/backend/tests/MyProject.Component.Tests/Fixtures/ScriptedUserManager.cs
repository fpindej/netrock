using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

// Inject failures after Identity writes so tests exercise the actual rollback.
internal sealed class ScriptedUserManager(MyProjectDbContext context) : UserManager<ApplicationUser>(
    new UserStore<ApplicationUser, ApplicationRole, MyProjectDbContext, Guid>(context),
    Microsoft.Extensions.Options.Options.Create(new IdentityOptions
    {
        User = { RequireUniqueEmail = true },
        Password = { RequireNonAlphanumeric = false, RequiredLength = 6 }
    }),
    new PasswordHasher<ApplicationUser>(),
    [new UserValidator<ApplicationUser>()],
    [new PasswordValidator<ApplicationUser>()],
    new UpperInvariantLookupNormalizer(),
    new IdentityErrorDescriber(),
    Substitute.For<IServiceProvider>(),
    NullLogger<UserManager<ApplicationUser>>.Instance)
{
    public Func<Task<IdentityResult>>? AfterAddToRole { get; set; }

    public Func<Task<IdentityResult>>? AfterAddLogin { get; set; }

    /// <summary>Gets or sets the authenticator code that is accepted. Every other code is rejected.</summary>
    public string? ValidTwoFactorCode { get; set; }

    /// <summary>Gets how many authenticator codes were checked.</summary>
    public int CheckedTwoFactorCodes { get; private set; }

    /// <summary>Gets or sets a step that runs before an authenticator code is checked.</summary>
    public Func<Task>? BeforeTwoFactorCheck { get; set; }

    public override async Task<bool> VerifyTwoFactorTokenAsync(ApplicationUser user, string tokenProvider, string token)
    {
        if (BeforeTwoFactorCheck is { } beforeTwoFactorCheck)
        {
            await beforeTwoFactorCheck();
        }

        CheckedTwoFactorCodes++;
        return token == ValidTwoFactorCode;
    }

    public override async Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
    {
        var result = await base.AddToRoleAsync(user, role);
        return AfterAddToRole is { } afterAddToRole ? await afterAddToRole() : result;
    }

    public override async Task<IdentityResult> AddLoginAsync(ApplicationUser user, UserLoginInfo login)
    {
        var result = await base.AddLoginAsync(user, login);
        return AfterAddLogin is { } afterAddLogin ? await afterAddLogin() : result;
    }

    public override Task<string> GenerateEmailConfirmationTokenAsync(ApplicationUser user) =>
        Task.FromResult("confirm-token");

    public override Task<string> GeneratePasswordResetTokenAsync(ApplicationUser user) =>
        Task.FromResult("reset-token");
}
