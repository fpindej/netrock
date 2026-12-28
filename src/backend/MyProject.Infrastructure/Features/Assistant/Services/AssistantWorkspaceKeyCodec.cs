using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>Authenticates the workspace, provider, revision and approved destination inside the sealed value.</summary>
internal sealed class AssistantWorkspaceKeyCodec(
    [FromKeyedServices("AssistantWorkspaceKeys")] ISecretEncryptionService encryption)
{
    // Do not generate a ToString that could expose the secret.
    private sealed class Credential
    {
        public required Guid TenantId { get; init; }
        public required Guid Revision { get; init; }
        public required string Provider { get; init; }
        public required string Destination { get; init; }
        public required string Protocol { get; init; }
        public required string Key { get; init; }
    }

    /// <summary>Seal a validated credential for one exact workspace connection.</summary>
    internal string Seal(Guid tenantId, string provider, Guid revision, AssistantDestination destination, string key) =>
        encryption.Encrypt(JsonSerializer.Serialize(new Credential
        {
            TenantId = tenantId,
            Provider = provider,
            Revision = revision,
            Destination = destination.BaseUrl,
            Protocol = destination.Protocol,
            Key = key
        }));

    /// <summary>Return no credential on revocation, tampering, destination drift or lost key material.</summary>
    internal string? Open(AssistantWorkspaceKey row, AssistantDestination destination)
    {
        if (row.EncryptedKey is null)
        {
            return null;
        }
        try
        {
            var value = JsonSerializer.Deserialize<Credential>(encryption.Decrypt(row.EncryptedKey));
            if (value is not null && value.TenantId == row.TenantId && value.Revision == row.Revision
                && value.Provider == row.Provider && value.Destination == destination.BaseUrl
                && value.Protocol == destination.Protocol && !string.IsNullOrWhiteSpace(value.Key))
            {
                return value.Key;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or ArgumentException)
        {
            // Keep unreadable connections available for owner replacement or removal.
        }
        return null;
    }
}
