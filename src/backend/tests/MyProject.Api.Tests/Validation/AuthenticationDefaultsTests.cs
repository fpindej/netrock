using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Infrastructure.Features.Authentication.Options;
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
