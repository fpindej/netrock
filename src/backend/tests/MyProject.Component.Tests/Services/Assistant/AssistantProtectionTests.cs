using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Authentication.Options;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>Checks startup policy and isolation using the real keyed registrations.</summary>
public class AssistantProtectionTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private const string OtherKey = "abcdef0123456789abcdef0123456789";
    private static readonly string[] Purposes = ["Assistant", "AssistantHistory", "AssistantPersonalKeys", "AssistantWorkspaceKeys"];

    private static ServiceProvider Create(bool enabled, string key, string oauthKey = OtherKey)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Assistant:Enabled"] = enabled.ToString(),
            ["Assistant:EncryptionKey"] = key,
            ["Authentication:ExternalProviders:EncryptionKey"] = oauthKey
        }).Build();
        services.Configure<ExternalAuthOptions>(config.GetSection(ExternalAuthOptions.SectionName));
        services.Configure<AssistantOptions>(config.GetSection(AssistantOptions.SectionName));
        services.AddAssistantProtection();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcde")]
    [InlineData("                                ")]
    [InlineData("    short-key-with-padding      ")]
    public void Enabled_RequiresDedicatedKeyAtStartupEvenWhenOAuthHasAKey(string key)
    {
        using var services = Create(true, key);

        var error = Assert.Throws<OptionsValidationException>(() =>
            services.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("Assistant:EncryptionKey", error.Message);
        if (!string.IsNullOrWhiteSpace(key))
        {
            Assert.DoesNotContain(key, error.Message);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short")]
    public void DisabledWithoutMaterial_ResolvesServicesButCannotProtectData(string key)
    {
        using var services = Create(false, key);
        services.GetRequiredService<IStartupValidator>().Validate();

        foreach (var purpose in Purposes)
        {
            var service = services.GetRequiredKeyedService<ISecretEncryptionService>(purpose);
            Assert.Throws<CryptographicException>(() => service.Encrypt("sample"));
            Assert.Throws<CryptographicException>(() => service.Decrypt("sample"));
        }
    }

    [Fact]
    public void Encryption_SeparatesPurposesAndDeploymentsAndIgnoresOAuthRotation()
    {
        using var first = Create(true, Key);
        using var afterOAuthRotation = Create(true, Key, "different-oauth-material-for-fixture");
        using var otherDeployment = Create(true, OtherKey);
        first.GetRequiredService<IStartupValidator>().Validate();

        foreach (var purpose in Purposes)
        {
            var ciphertext = first.GetRequiredKeyedService<ISecretEncryptionService>(purpose).Encrypt("sample");
            var matching = afterOAuthRotation.GetRequiredKeyedService<ISecretEncryptionService>(purpose);
            Assert.Equal("sample", matching.Decrypt(ciphertext));

            var wrongKey = otherDeployment.GetRequiredKeyedService<ISecretEncryptionService>(purpose);
            Assert.ThrowsAny<CryptographicException>(() => wrongKey.Decrypt(ciphertext));
            foreach (var other in Purposes.Where(other => other != purpose))
            {
                var wrongPurpose = first.GetRequiredKeyedService<ISecretEncryptionService>(other);
                Assert.ThrowsAny<CryptographicException>(() => wrongPurpose.Decrypt(ciphertext));
            }
        }
    }
}
