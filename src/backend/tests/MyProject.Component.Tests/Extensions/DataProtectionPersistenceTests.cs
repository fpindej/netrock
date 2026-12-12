using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Extensions;

/// <summary>
/// A database-persisted key ring outlives the process: a token issued by one host validates on a host
/// started later over the same database, the way a redeployed or second API instance sees it. Each host
/// is its own service provider, so nothing but the database is shared between them.
/// </summary>
public class DataProtectionPersistenceTests
{
    private const string Purpose = "DataProtectionPersistenceTests";

    private static ServiceProvider BuildHost(string databaseName, InMemoryDatabaseRoot databaseRoot)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<MyProjectDbContext>(opt => opt.UseInMemoryDatabase(databaseName, databaseRoot));
        services.AddPersistedDataProtection<MyProjectDbContext>();
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<MyProjectDbContext>()
            .AddDefaultTokenProviders();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Unprotect_AfterRestartOverTheSameDatabase_Succeeds()
    {
        var databaseName = Guid.NewGuid().ToString();
        var databaseRoot = new InMemoryDatabaseRoot();

        string protectedPayload;
        using (var first = BuildHost(databaseName, databaseRoot))
        {
            protectedPayload = first.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(Purpose)
                .Protect("payload");
        }

        using var second = BuildHost(databaseName, databaseRoot);
        var unprotected = second.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(Purpose)
            .Unprotect(protectedPayload);

        Assert.Equal("payload", unprotected);
        using var scope = second.CreateScope();
        Assert.Single(scope.ServiceProvider.GetRequiredService<MyProjectDbContext>().DataProtectionKeys);
    }

    [Fact]
    public void Unprotect_OnAHostWithAnotherDatabase_Fails()
    {
        // Negative control: without the shared database the second host has its own key ring, so the
        // test above passes only because the key ring is read from the database.
        string protectedPayload;
        using (var first = BuildHost(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot()))
        {
            protectedPayload = first.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(Purpose)
                .Protect("payload");
        }

        using var second = BuildHost(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());
        var protector = second.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);

        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(protectedPayload));
    }

    [Fact]
    public async Task PasswordResetToken_IssuedBeforeRestart_ValidatesAfterRestart()
    {
        var databaseName = Guid.NewGuid().ToString();
        var databaseRoot = new InMemoryDatabaseRoot();
        var user = new ApplicationUser { UserName = "restart@example.com", Email = "restart@example.com" };

        string token;
        await using (var first = BuildHost(databaseName, databaseRoot))
        {
            using var scope = first.CreateScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await userManager.CreateAsync(user)).Succeeded);
            token = await userManager.GeneratePasswordResetTokenAsync(user);
        }

        await using (var second = BuildHost(databaseName, databaseRoot))
        {
            using var scope = second.CreateScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var storedUser = await userManager.FindByIdAsync(user.Id.ToString());
            Assert.NotNull(storedUser);

            var valid = await userManager.VerifyUserTokenAsync(storedUser,
                TokenOptions.DefaultProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token);

            Assert.True(valid);
            // A key ring left on the machine's filesystem would validate the token too, so the key must
            // come from the database for the test to prove anything.
            Assert.Single(scope.ServiceProvider.GetRequiredService<MyProjectDbContext>().DataProtectionKeys);
        }
    }
}
