using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Api.Tests.Controllers;

/// <summary>
/// Stores a personal key sealed exactly as a workspace save does, through the host's own protection, so account
/// listing and removal can be tested without a workspace membership.
/// </summary>
internal static class AssistantPersonalKeySeed
{
    /// <summary>Inserts the key, or replaces the owner's key for the provider, under <paramref name="revision"/>.</summary>
    internal static async Task<Guid> SealedAsync(WebApplicationFactory<Program> host, Guid owner, string apiKey,
        Guid? revision = null)
    {
        var next = revision ?? Guid.NewGuid();
        await using var scope = host.Services.CreateAsyncScope();
        var encryption = scope.ServiceProvider.GetRequiredKeyedService<ISecretEncryptionService>("AssistantPersonalKeys");
        var encrypted = encryption.Encrypt(JsonSerializer.Serialize(new
        {
            Owner = owner,
            Revision = next,
            Provider = AssistantOptions.DefaultProvider,
            Destination = new AssistantOptions().BaseUrl,
            Protocol = "Anthropic",
            Key = apiKey
        }));
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        if (db.Set<AssistantPersonalKey>().SingleOrDefault(x => x.UserId == owner && x.Provider == AssistantOptions.DefaultProvider)
            is { } existing)
        {
            db.Remove(existing);
            await db.SaveChangesAsync();
        }
        db.Add(new AssistantPersonalKey
        {
            UserId = owner,
            Provider = AssistantOptions.DefaultProvider,
            Revision = next,
            EncryptedKey = encrypted
        });
        await db.SaveChangesAsync();
        return next;
    }
}
