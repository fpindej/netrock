using Mono.Cecil;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins that production code never reads <c>IdentityError.Description</c>. Descriptions can embed the
/// submitted email or username, so logs, exceptions and responses carry <c>IdentityError.Code</c> only.
/// </summary>
public class IdentityErrorDescriptionTests
{
    private const string IdentityErrorTypeName = "Microsoft.AspNetCore.Identity.IdentityError";

    [Fact]
    public void IdentityErrorDescription_IsNeverRead() => Assert.Empty(FindMethodsReading("get_Description"));

    /// <summary>Proves the scan sees reads inside log-call lambdas, so the check above cannot pass vacuously.</summary>
    [Fact]
    public void IdentityErrorCode_IsFoundByTheScan() =>
        Assert.Contains("MyProject.Infrastructure.Features.Authentication.Services.AuthenticationService.ChangePasswordAsync",
            FindMethodsReading("get_Code"));

    private static List<string> FindMethodsReading(string getter) =>
        new[]
            {
                typeof(ApplicationUser).Assembly,
                typeof(Application.Identity.Constants.AppPermissions).Assembly,
                typeof(Program).Assembly
            }
            .SelectMany(assembly => IlScanner.FindMethodsReferencing(assembly.Location, method => IsGetter(method, getter)))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static bool IsGetter(MethodReference method, string getter) =>
        method.Name == getter && IlScanner.DeclaringTypeName(method) == IdentityErrorTypeName;
}
