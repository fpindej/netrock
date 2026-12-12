using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins the static Serilog logger to Program.cs. Program.cs keeps it as the console-only bootstrap
/// logger (<c>preserveStaticLogger: true</c>), which ignores the configured levels and never reaches
/// OpenTelemetry, so everything else logs through the configured logger from DI. The scan also covers
/// paths no runtime test reaches, such as the development-only wait for the database at startup.
/// </summary>
public class BootstrapLoggerTests
{
    private static readonly System.Reflection.Assembly InfrastructureAssembly = typeof(ApplicationUser).Assembly;

    [Fact]
    public void StaticSerilogLogger_IsOnlyUsedByProgram()
    {
        var referencingTypes = new[] { InfrastructureAssembly, typeof(Program).Assembly }
            .SelectMany(a => IlScanner.FindTypesReferencing(a.Location,
                method => IlScanner.DeclaringTypeName(method) == "Serilog.Log"))
            .Distinct()
            .ToList();

        // Exact match: a new caller fails the test, and so does a scan that stops finding Program.cs,
        // so the check can never pass vacuously.
        Assert.Equal(["Program"], referencingTypes);
    }
}
