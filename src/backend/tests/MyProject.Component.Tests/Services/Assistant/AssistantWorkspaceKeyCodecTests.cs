using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>Copying authenticated material to a different connection must never release the secret.</summary>
public sealed class AssistantWorkspaceKeyCodecTests
{
    [Fact]
    public void Open_RequiresOriginalWorkspaceRevisionProviderEndpointAndProtocol()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new AssistantOptions
        {
            Enabled = true,
            EncryptionKey = new string('x', 64)
        }));
        services.AddAssistantProtection();
        using var provider = services.BuildServiceProvider();
        var codec = new AssistantWorkspaceKeyCodec(provider.GetRequiredKeyedService<ISecretEncryptionService>("AssistantWorkspaceKeys"));
        var workspace = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var destination = new AssistantDestination { BaseUrl = "https://example.invalid" };
        var sealedKey = codec.Seal(workspace, "Example", revision, destination, "synthetic");
        AssistantWorkspaceKey Row(Guid? tenant = null, Guid? version = null, string name = "Example") =>
            new() { TenantId = tenant ?? workspace, Revision = version ?? revision, Provider = name, EncryptedKey = sealedKey };

        Assert.Equal("synthetic", codec.Open(Row(), destination));
        Assert.Null(codec.Open(Row(tenant: Guid.NewGuid()), destination));
        Assert.Null(codec.Open(Row(version: Guid.NewGuid()), destination));
        Assert.Null(codec.Open(Row(name: "example"), destination));
        Assert.Null(codec.Open(Row(), new AssistantDestination { BaseUrl = "https://other.invalid" }));
        Assert.Null(codec.Open(Row(), new AssistantDestination { BaseUrl = destination.BaseUrl, Protocol = "OpenAI" }));
    }
}
