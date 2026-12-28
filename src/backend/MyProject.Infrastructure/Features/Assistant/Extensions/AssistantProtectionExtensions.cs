using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Authentication.Options;

namespace MyProject.Infrastructure.Features.Assistant.Extensions;

/// <summary>Protects operator credentials, saved conversations and personal and workspace credentials under distinct purposes.</summary>
internal static class AssistantProtectionExtensions
{
    private const string MissingKey = "Assistant:EncryptionKey requires a dedicated secret of at least 32 characters.";

    internal static void AddAssistantProtection(this IServiceCollection services)
    {
        services.AddOptions<AssistantOptions>()
            .Validate(options => !options.Enabled || HasMaterial(options.EncryptionKey), MissingKey)
            .ValidateOnStart();

        services.AddKeyedSingleton<ISecretEncryptionService>(AssistantOptions.SectionName,
            (sp, _) => Create(sp, "assistant-provider-encryption"u8));
        services.AddKeyedSingleton<ISecretEncryptionService>("AssistantHistory",
            (sp, _) => Create(sp, "assistant-history-encryption"u8));
        services.AddKeyedSingleton<ISecretEncryptionService>("AssistantPersonalKeys",
            (sp, _) => Create(sp, "assistant-personal-key-encryption"u8));
        services.AddKeyedSingleton<ISecretEncryptionService>("AssistantWorkspaceKeys",
            (sp, _) => Create(sp, "assistant-workspace-key-encryption"u8));
    }

    private static bool HasMaterial(string? key) => key?.Trim().Length >= 32;

    private static ISecretEncryptionService Create(IServiceProvider services, ReadOnlySpan<byte> purpose)
    {
        var key = services.GetRequiredService<IOptions<AssistantOptions>>().Value.EncryptionKey;
        if (!HasMaterial(key))
        {
            // The off-state status and admin endpoints still need to resolve their dependencies.
            return new UnavailableProtection();
        }

        // Reuse the existing cipher without resolving the application's OAuth configuration.
        var material = Microsoft.Extensions.Options.Options.Create(new ExternalAuthOptions { EncryptionKey = key });
        return new AesGcmEncryptionService(material, purpose);
    }

    private sealed class UnavailableProtection : ISecretEncryptionService
    {
        public string Encrypt(string plaintext) => throw new CryptographicException(MissingKey);
        public string Decrypt(string ciphertext) => throw new CryptographicException(MissingKey);
    }
}
