using Mono.Cecil;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins every method that reads stored role claims raw. Stored claims can hold values a role cannot
/// grant (platform-scope permissions on a tenant-scope role, permissions removed in a later
/// version), so every reader that feeds authority or the API must pass them through
/// the corresponding method of <c>RolePermissionPolicy</c>. The lists name methods, not types: a new raw read fails
/// here until its method is added to the right list below, even in a type that already has one.
/// </summary>
public class RoleClaimReaderTests
{
    private static readonly System.Reflection.Assembly InfrastructureAssembly = typeof(ApplicationUser).Assembly;

    private const string PolicyTypeName = "MyProject.Infrastructure.Identity.Services.RolePermissionPolicy";

    /// <summary>
    /// Methods that read claims for authority or the API; each applies the effective-permission policy
    /// itself.
    /// </summary>
    private static readonly string[] FilteringReaders =
    [
        "MyProject.Infrastructure.Features.Admin.Extensions.RoleManagerExtensions.GetGrantedPermissionsAsync",
        "MyProject.Infrastructure.Features.Admin.Services.RoleCatalogReader.LoadAsync",
        "MyProject.Infrastructure.Identity.Services.RoleAuthorityResolver.LoadRolesAsync"
    ];

    private static readonly string[] WorkspaceReaders =
    [
        "MyProject.Infrastructure.Tenancy.Directory.WorkspaceAuthorityReader.LoadAsync",
        "MyProject.Infrastructure.Tenancy.Roles.WorkspaceRoleReader.LoadAsync"
    ];

    /// <summary>
    /// Methods that touch raw claims only to replace, add or revoke them: set-permissions and the
    /// startup seeder (additive defaults and the platform-permission revocation with its query).
    /// </summary>
    private static readonly string[] Writers =
    [
        "MyProject.Infrastructure.Features.Admin.Services.RoleManagementService.SetRolePermissionsAsync",
        "MyProject.Infrastructure.Persistence.Extensions.ApplicationBuilderExtensions.SeedDefaultPermissionsAsync",
        "MyProject.Infrastructure.Persistence.Extensions.ApplicationBuilderExtensions.RevokePlatformPermissionsFromTenantRolesAsync",
        "MyProject.Infrastructure.Persistence.Extensions.ApplicationBuilderExtensions.PlatformClaimsOnTenantRoles"
    ];

    [Fact]
    public void RawRoleClaimAccess_IsLimitedToKnownReadersAndWriters()
    {
        var assemblies = new[]
        {
            InfrastructureAssembly,
            typeof(Application.Identity.Constants.AppPermissions).Assembly,
            typeof(Program).Assembly
        };

        var rawAccessors = assemblies
            .SelectMany(a => IlScanner.FindMethodsReferencing(a.Location, IsRawRoleClaimAccess))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        // Exact match: a new raw reader fails the test, and so does a scan that stops finding a
        // known one, so the check can never pass vacuously.
        Assert.Equal(FilteringReaders.Concat(Writers).Order(StringComparer.Ordinal), rawAccessors);

        var workspaceAccessors = assemblies
            .SelectMany(a => IlScanner.FindMethodsReferencing(a.Location, IsWorkspaceGrantAccess))
            .Distinct()
            .Order(StringComparer.Ordinal);
        Assert.Equal(WorkspaceReaders.Order(StringComparer.Ordinal), workspaceAccessors);
    }

    [Fact]
    public void FilteringReaders_ApplyTheEffectivePermissionPolicy()
    {
        var policyUsers = IlScanner.FindMethodsReferencing(InfrastructureAssembly.Location, method =>
            method.Name == "Effective" && IlScanner.DeclaringTypeName(method) == PolicyTypeName);

        Assert.All(FilteringReaders, reader => Assert.Contains(reader, policyUsers));

        var workspacePolicyUsers = IlScanner.FindMethodsReferencing(InfrastructureAssembly.Location, method =>
            method.Name == "EffectiveForWorkspace" && IlScanner.DeclaringTypeName(method) == PolicyTypeName);
        Assert.All(WorkspaceReaders, reader => Assert.Contains(reader, workspacePolicyUsers));
    }

    private static bool IsWorkspaceGrantAccess(MethodReference method)
    {
        const string grant = "MyProject.Infrastructure.Tenancy.Directory.WorkspaceRolePermission";
        return (method.Name == "Set" && method is GenericInstanceMethod generic
                && generic.GenericArguments.Any(a => a.GetElementType().FullName == grant))
            || (method.Name.StartsWith("get_", StringComparison.Ordinal)
                && method.ReturnType is GenericInstanceType collection
                && collection.GenericArguments.Any(a => a.GetElementType().FullName == grant));
    }

    /// <summary>
    /// The ways code can read stored role claims: the <c>RoleClaims</c> set of the Identity
    /// context, the raw claim set, and <c>GetClaimsAsync</c> of the
    /// role manager or a role claim store.
    /// </summary>
    private static bool IsRawRoleClaimAccess(MethodReference method)
        => method.Name switch
        {
            "get_RoleClaims" => true,
            "Set" => method is GenericInstanceMethod generic
                     && generic.GenericArguments.Any(a =>
                         a.GetElementType().FullName == "Microsoft.AspNetCore.Identity.IdentityRoleClaim`1"),
            "GetClaimsAsync" => IlScanner.DeclaringTypeName(method) is "Microsoft.AspNetCore.Identity.RoleManager`1"
                or "Microsoft.AspNetCore.Identity.IRoleClaimStore`1",
            _ => false
        };
}
