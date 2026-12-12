using MyProject.Infrastructure.Features.Authentication.Models;
using Mono.Cecil;
using Mono.Cecil.Cil;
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
        // TenantScope, so this scans IL with Mono.Cecil for calls to the TenantScope.System
        // getter. Nested compiler-generated types are folded into their declaring type.
        var assemblies = new[]
        {
            InfrastructureAssembly,
            typeof(Application.Tenancy.TenantScope).Assembly,
            typeof(Program).Assembly
        };

        var referencingTypes = assemblies
            .SelectMany(a => FindTypesCalling(a.Location, "MyProject.Application.Tenancy.TenantScope", "get_System"))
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

    private static IEnumerable<string> FindTypesCalling(string assemblyPath, string declaringType, string methodName)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);

        foreach (var type in module.GetTypes())
        {
            var callsTarget = type.Methods
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Any(i => i.OpCode.FlowControl == FlowControl.Call
                          && i.Operand is MethodReference method
                          && method.Name == methodName
                          && method.DeclaringType.FullName == declaringType);

            if (callsTarget)
            {
                var outermost = type;
                while (outermost.DeclaringType is not null)
                {
                    outermost = outermost.DeclaringType;
                }

                yield return outermost.FullName;
            }
        }
    }

    private static string OutermostTypeName(string fullName)
    {
        var separator = fullName.IndexOfAny(['+', '/']);
        return separator < 0 ? fullName : fullName[..separator];
    }
}
