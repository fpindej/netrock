using MyProject.Infrastructure.Features.Authentication.Models;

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
    private const string MiddlewareTypeName = "MyProject.Infrastructure.Tenancy.Extensions.RequestScopeExtensions";
    private const string DispatcherTypeName = "MyProject.Infrastructure.Features.Jobs.Extensions.ApplicationBuilderExtensions";

    [Fact]
    public void OnlyRequestMiddlewareAndDispatcher_SetScope() =>
        Assert.Equal(new[] { DispatcherTypeName, MiddlewareTypeName }.Order(StringComparer.Ordinal),
            Callers(SetterTypeName, "SetScope"));

    [Fact]
    public void SystemScope_IsOnlyReferencedByJobDispatcher() =>
        Assert.Equal([DispatcherTypeName], Callers(ScopeTypeName, "get_System"));

    [Fact]
    public void SingleTenantScope_IsOnlySelectedByLegacyMiddlewareAndRequestAuthority() =>
        Assert.Equal(new[] { MiddlewareTypeName, "MyProject.Infrastructure.Features.Authentication.Services.RequestAuthority" }
            .Order(StringComparer.Ordinal), Callers(ScopeTypeName, "get_SingleTenant"));

    private const string ScopeTypeName = "MyProject.Application.Tenancy.TenantScope";

    [Fact]
    public void WorkspaceScope_IsOnlySelectedByRequestMiddlewareAfterMembershipCheck() =>
        Assert.Equal([MiddlewareTypeName], Callers(ScopeTypeName, "ForTenant"));

    [Fact]
    public void WorkspaceAdmission_IsOnlyBoundByRequestMiddleware() =>
        Assert.Equal([MiddlewareTypeName], Callers("MyProject.Infrastructure.Tenancy.WorkspaceAdmission", "Bind"));

    // Scan calls, including ones inside generated middleware lambdas and async state machines.
    private static string[] Callers(string type, string member)
    {
        var assemblies = new[]
        {
            InfrastructureAssembly,
            typeof(Application.Tenancy.TenantScope).Assembly,
            typeof(Program).Assembly
        };

        return assemblies.SelectMany(a => IlScanner.FindTypesReferencing(a.Location, method =>
                method.Name == member && IlScanner.DeclaringTypeName(method) == type))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    [Theory]
    [InlineData(SetterTypeName)]
    [InlineData(ContextTypeName)]
    [InlineData("MyProject.Infrastructure.Tenancy.WorkspaceAdmission")]
    [InlineData("MyProject.Infrastructure.Tenancy.WorkspacePermissionAuthorizationHandler")]
    [InlineData("MyProject.Infrastructure.Tenancy.Audit.WorkspaceAuditLogService")]
    public void TenancyImplementationTypes_AreNotPublic(string typeName)
    {
        var type = InfrastructureAssembly.GetType(typeName);

        Assert.NotNull(type);
        Assert.False(type.IsPublic);
    }
}
