using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Extensions;

namespace MyProject.Api.Tests.Validation;

/// <summary>Exercise the shipped API configuration without developer secrets or environment overrides.</summary>
public class AuthenticationDefaultsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BaseSettings_RequireBothAuthenticationKeys(bool supplyJwt)
    {
        using var services = Create(supplyJwt, !supplyJwt);

        var error = Assert.Throws<OptionsValidationException>(() =>
            services.GetRequiredService<IStartupValidator>().Validate());

        Assert.Equal(supplyJwt ? typeof(ExternalAuthOptions) : typeof(AuthenticationOptions), error.OptionsType);
    }

    [Fact]
    public void BaseSettings_AcceptTwoExternalKeys()
    {
        using var services = Create(true, true);

        services.GetRequiredService<IStartupValidator>().Validate();
    }

    [Theory]
    [InlineData("Authentication:Jwt:Key")]
    [InlineData("Authentication:ExternalProviders:EncryptionKey")]
    public async Task MissingKey_StopsStartupBeforeDatabaseInitialization(string key)
    {
        var databaseRequested = false;
        var blankKeyObserved = false;
        await using var factory = new CustomWebApplicationFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { [key] = string.Empty }));
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<AuthenticationOptions>(o => blankKeyObserved |= o.Jwt.Key.Length == 0);
                services.PostConfigure<ExternalAuthOptions>(o => blankKeyObserved |= o.EncryptionKey.Length == 0);
                services.AddScoped<MyProjectDbContext>(_ =>
                {
                    databaseRequested = true;
                    throw new InvalidOperationException("Startup validation ran too late.");
                });
            });
        });

        Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.True(blankKeyObserved);
        Assert.False(databaseRequested);
    }

    private static ServiceProvider Create(bool supplyJwt, bool supplyOAuth)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json")
            .AddInMemoryCollection()
            .Build();
        if (supplyJwt)
        {
            config["Authentication:Jwt:Key"] = new string('j', 64);
        }
        if (supplyOAuth)
        {
            config["Authentication:ExternalProviders:EncryptionKey"] = new string('o', 32);
        }

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddIdentityServices(config);
        return services.BuildServiceProvider();
    }
}
