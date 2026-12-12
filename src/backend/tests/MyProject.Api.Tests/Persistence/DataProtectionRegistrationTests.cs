using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Api.Tests.Persistence;

/// <summary>
/// Pins the API host's Data Protection registration: the key ring that signs Identity tokens is stored in
/// the application database under the fixed application name, not on the container's filesystem, and the
/// unencrypted key material never reaches the logs.
/// </summary>
public class DataProtectionRegistrationTests(CustomWebApplicationFactory factory)
    : IClassFixture<CustomWebApplicationFactory>
{
    [Fact]
    public void KeyRing_IsPersistedToTheApplicationDbContext()
    {
        var options = factory.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        Assert.IsType<EntityFrameworkCoreXmlRepository<MyProjectDbContext>>(options.XmlRepository);
    }

    [Fact]
    public void ApplicationName_IsTheFixedName()
    {
        var options = factory.Services.GetRequiredService<IOptions<DataProtectionOptions>>().Value;

        // A frozen literal: changing the name invalidates every outstanding link, so the test pins the
        // value rather than the constant. The init script renames it together with the project.
        Assert.Equal("MyProject", options.ApplicationDiscriminator);
    }

    [Fact]
    public void ProtectedPayload_StoresItsKeyInTheDatabase()
    {
        var protector = factory.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("DataProtectionRegistrationTests");

        var protectedPayload = protector.Protect("payload");

        Assert.Equal("payload", protector.Unprotect(protectedPayload));
        using var scope = factory.Services.CreateScope();
        Assert.NotEmpty(scope.ServiceProvider.GetRequiredService<MyProjectDbContext>().DataProtectionKeys);
    }

    [Fact]
    public async Task KeyMaterial_NeverReachesTheLogs()
    {
        // The key repository logs every key's XML, the master key included, at Debug. The Serilog
        // override for Microsoft.AspNetCore keeps that category above Debug in every environment.
        await using var logFactory = new LogCaptureWebApplicationFactory();
        var provider = logFactory.Services.GetRequiredService<IDataProtectionProvider>();

        // Protecting creates the key; listing the keys reads every key's XML back from the database.
        var protectedPayload = provider.CreateProtector("DataProtectionRegistrationTests").Protect("payload");
        logFactory.Services.GetRequiredService<IKeyManager>().GetAllKeys();
        Assert.Equal("payload", provider.CreateProtector("DataProtectionRegistrationTests").Unprotect(protectedPayload));

        using var scope = logFactory.Services.CreateScope();
        var storedXml = Assert.Single(scope.ServiceProvider.GetRequiredService<MyProjectDbContext>().DataProtectionKeys).Xml;
        Assert.NotNull(storedXml);
        var masterKey = XElement.Parse(storedXml)
            .Descendants("value").Single().Value;

        Assert.DoesNotContain(logFactory.Logs.Events, e =>
            e.Message.Contains(masterKey, StringComparison.Ordinal)
            || e.Properties.Values.Any(v => v?.ToString()?.Contains(masterKey, StringComparison.Ordinal) == true));
    }
}
