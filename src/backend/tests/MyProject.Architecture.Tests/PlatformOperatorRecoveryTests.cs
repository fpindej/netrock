using MyProject.Infrastructure.Features.Authentication.Models;
using NetArchTest.Rules;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins the peer recovery boundary: the acting session comes only from JWT session validation, and recovery stays
/// independent of account administration and workspace data.
/// </summary>
public class PlatformOperatorRecoveryTests
{
    private const string ValidatedSessionTypeName = "MyProject.Infrastructure.Features.Authentication.Models.ValidatedSession";

    private static readonly System.Reflection.Assembly InfrastructureAssembly = typeof(ApplicationUser).Assembly;

    [Fact]
    public void ValidatedSession_IsOnlyCreatedBySessionValidation()
    {
        var creators = new[] { InfrastructureAssembly, typeof(Program).Assembly }
            .SelectMany(a => IlScanner.FindTypesReferencing(a.Location, method =>
                method.Name == ".ctor" && IlScanner.DeclaringTypeName(method) == ValidatedSessionTypeName))
            // The record's own copy constructor (with-expressions) is not a creator
            .Where(type => type != ValidatedSessionTypeName)
            .Distinct()
            .ToArray();

        Assert.NotNull(InfrastructureAssembly.GetType(ValidatedSessionTypeName));
        Assert.Equal(["MyProject.Infrastructure.Features.Authentication.Extensions.ServiceCollectionExtensions"], creators);
    }

    [Fact]
    public void RecoveryService_DependsOnNeitherAccountAdministrationNorWorkspaces()
    {
        var service = Types.InAssembly(InfrastructureAssembly).That().HaveName("PlatformOperatorRecoveryService");
        Assert.Single(service.GetTypes());

        var result = service
            .ShouldNot()
            .HaveDependencyOnAny(
                "MyProject.Application.Features.Admin.IAdminService",
                "MyProject.Infrastructure.Features.Admin.Services.AdminService",
                "MyProject.Application.Tenancy",
                "MyProject.Infrastructure.Tenancy")
            .GetResult();

        Assert.True(result.IsSuccessful,
            string.Join(", ", result.FailingTypeNames ?? []));
    }
}
