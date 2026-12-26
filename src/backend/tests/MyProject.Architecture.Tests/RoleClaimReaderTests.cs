using Mono.Cecil;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins every method that reads stored role claims raw. Stored claims can hold values a role cannot
/// grant (platform-scope permissions on a tenant-scope role, permissions removed in a later
/// version), so every reader that feeds authority or the API must pass them through
/// <c>RolePermissionPolicy.Effective</c>. The lists name methods, not types: a new raw read fails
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
        "MyProject.Infrastructure.Identity.Services.RoleAuthorityResolver.ResolveAsync",
        "MyProject.Infrastructure.Tenancy.Directory.WorkspaceAuthorityReader.ReadWorkspaceAuthorityAsync"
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
    }

    [Fact]
    public void FilteringReaders_ApplyTheEffectivePermissionPolicy()
    {
        var policyUsers = IlScanner.FindMethodsReferencing(InfrastructureAssembly.Location, method =>
            method.Name == "Effective" && IlScanner.DeclaringTypeName(method) == PolicyTypeName);

        Assert.All(FilteringReaders, reader => Assert.Contains(reader, policyUsers));
    }

    /// <summary>
    /// The ways code can read stored role claims: the <c>RoleClaims</c> set of the Identity
    /// context, the raw claim and workspace grant sets, and <c>GetClaimsAsync</c> of the
    /// role manager or a role claim store.
    /// </summary>
    private static bool IsRawRoleClaimAccess(MethodReference method)
        => method.Name switch
        {
            "get_RoleClaims" => true,
            "Set" => method is GenericInstanceMethod generic
                     && generic.GenericArguments.Any(a =>
                         a.GetElementType().FullName is "Microsoft.AspNetCore.Identity.IdentityRoleClaim`1"
                             or "MyProject.Infrastructure.Tenancy.Directory.WorkspaceRolePermission"),
            "GetClaimsAsync" => IlScanner.DeclaringTypeName(method) is "Microsoft.AspNetCore.Identity.RoleManager`1"
                or "Microsoft.AspNetCore.Identity.IRoleClaimStore`1",
            _ => false
        };
}
