using MyProject.Infrastructure.Features.Authentication.Models;
using NetArchTest.Rules;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins the tenant scope seam: only the recurring job dispatcher may switch a DI scope to the
/// system scope, so request code can never enter it.
/// </summary>
public class TenancyTests
{
    private static readonly System.Reflection.Assembly InfrastructureAssembly = typeof(ApplicationUser).Assembly;

    private const string SetterTypeName = "MyProject.Infrastructure.Tenancy.ITenantScopeSetter";
    private const string ContextTypeName = "MyProject.Infrastructure.Tenancy.TenantContext";
    private const string DispatcherTypeName = "MyProject.Infrastructure.Features.Jobs.Extensions.ApplicationBuilderExtensions";

    [Fact]
    public void TenantScopeSetter_IsOnlyUsedByJobDispatcherAndTenantContext()
    {
        // Compiler-generated nested types (async state machines, closures) are attributed to
        // their declaring type, so a dependency hidden inside an async method still counts.
        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(SetterTypeName)
            .GetTypes()
            .Select(t => OutermostTypeName(t.FullName ?? t.Name))
            .Where(name => name != SetterTypeName)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(new[] { DispatcherTypeName, ContextTypeName }.Order(StringComparer.Ordinal), dependents);
    }

    [Fact]
    public void SystemScope_IsOnlyReferencedByJobDispatcher()
    {
        // NetArchTest resolves dependencies per type, and many types legitimately depend on
        // TenantScope, so this scans IL for references to the TenantScope.System getter.
        var assemblies = new[]
        {
            InfrastructureAssembly,
            typeof(Application.Tenancy.TenantScope).Assembly,
            typeof(Program).Assembly
        };

        var referencingTypes = assemblies
            .SelectMany(a => IlScanner.FindTypesReferencing(a.Location, method =>
                method.Name == "get_System"
                && IlScanner.DeclaringTypeName(method) == "MyProject.Application.Tenancy.TenantScope"))
            .Distinct()
            .ToList();

        // Exact match: a new caller fails the test, and so does a scan that stops finding the
        // dispatcher, so the check can never pass vacuously.
        Assert.Equal([DispatcherTypeName], referencingTypes);
    }

    [Theory]
    [InlineData(SetterTypeName)]
    [InlineData(ContextTypeName)]
    public void TenancyImplementationTypes_AreNotPublic(string typeName)
    {
        var type = InfrastructureAssembly.GetType(typeName);

        Assert.NotNull(type);
        Assert.False(type.IsPublic);
    }

    private static string OutermostTypeName(string fullName)
    {
        var separator = fullName.IndexOfAny(['+', '/']);
        return separator < 0 ? fullName : fullName[..separator];
    }
}
