using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// A real Identity <see cref="UserManager{TUser}"/> over the test context with the production user and
/// password rules, whose role and login steps can be made to fail or throw after Identity saved the row.
/// </summary>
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
    /// <summary>When set, runs after the real role assignment and replaces its result.</summary>
    public Func<Task<IdentityResult>>? AfterAddToRole { get; set; }

    /// <summary>When set, runs after the real external login was added and replaces its result.</summary>
    public Func<Task<IdentityResult>>? AfterAddLogin { get; set; }

    /// <inheritdoc />
    public override async Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
    {
        var result = await base.AddToRoleAsync(user, role);
        return AfterAddToRole is { } afterAddToRole ? await afterAddToRole() : result;
    }

    /// <inheritdoc />
    public override async Task<IdentityResult> AddLoginAsync(ApplicationUser user, UserLoginInfo login)
    {
        var result = await base.AddLoginAsync(user, login);
        return AfterAddLogin is { } afterAddLogin ? await afterAddLogin() : result;
    }

    /// <summary>No token provider is registered here; the token's content does not matter to these tests.</summary>
    public override Task<string> GenerateEmailConfirmationTokenAsync(ApplicationUser user) =>
        Task.FromResult("confirm-token");

    /// <summary>No token provider is registered here; the token's content does not matter to these tests.</summary>
    public override Task<string> GeneratePasswordResetTokenAsync(ApplicationUser user) =>
        Task.FromResult("reset-token");
}
