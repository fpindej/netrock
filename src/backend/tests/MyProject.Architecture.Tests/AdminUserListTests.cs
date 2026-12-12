using Mono.Cecil;
using Mono.Cecil.Cil;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins the wiring of the PII rules in the admin users list. The rules themselves are tested in
/// AdminUserQueryExtensionsTests, but AdminService.GetUsersAsync cannot run under EF InMemory, so
/// this scans its IL: it must apply both rules with the caller's own canViewPii value and must not
/// filter or order by a PII column itself.
/// </summary>
public class AdminUserListTests
{
    private const string ServiceTypeName = "MyProject.Infrastructure.Features.Admin.Services.AdminService";
    private const string ExtensionsTypeName = "MyProject.Infrastructure.Features.Admin.Extensions.AdminUserQueryExtensions";
    private const string SourceMethodName = "GetUsersAsync";

    private static readonly string[] PiiGetters =
        ["get_UserName", "get_NormalizedUserName", "get_Email", "get_NormalizedEmail", "get_PhoneNumber"];

    [Theory]
    [InlineData("MatchingAdminSearch")]
    [InlineData("OrderedForAdminList")]
    public void GetUsersAsync_AppliesRuleWithCallerCanViewPii(string ruleName)
    {
        var calls = GetUsersAsyncInstructions()
            .Where(i => i.OpCode.FlowControl == FlowControl.Call
                        && i.Operand is MethodReference method
                        && method.Name == ruleName
                        && IlScanner.DeclaringTypeName(method) == ExtensionsTypeName)
            .ToList();

        var call = Assert.Single(calls);

        // canViewPii is the last argument, so it is loaded right before the call. A hoisted async
        // parameter is a field of the state machine; a constant (ldc.i4) here would mean the
        // caller's permission is ignored.
        var argument = call.Previous;
        Assert.True(argument.OpCode == OpCodes.Ldfld && argument.Operand is FieldReference { Name: "canViewPii" },
            $"{ruleName} must receive the canViewPii parameter, but got '{argument}'.");
    }

    [Fact]
    public void GetUsersAsync_DoesNotReferencePiiColumns()
    {
        var piiReferences = GetUsersAsyncInstructions()
            .Where(i => i.Operand is MethodReference method && PiiGetters.Contains(method.Name))
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();

        Assert.Empty(piiReferences);
    }

    /// <summary>
    /// Every instruction compiled from AdminService.GetUsersAsync: the stub and the async state
    /// machine Roslyn generates for it. Lambdas compiled into the shared display class are not scanned.
    /// </summary>
    private static List<Instruction> GetUsersAsyncInstructions()
    {
        using var module = ModuleDefinition.ReadModule(typeof(ApplicationUser).Assembly.Location);

        var service = module.GetType(ServiceTypeName);
        Assert.NotNull(service);

        var stub = service.Methods.Where(m => m.Name == SourceMethodName);
        var generated = service.NestedTypes
            .Where(t => t.Name.StartsWith($"<{SourceMethodName}>", StringComparison.Ordinal))
            .SelectMany(t => t.Methods);

        var instructions = stub.Concat(generated)
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .ToList();

        // Guard against a vacuous pass if the method is renamed or its state machine moves.
        Assert.NotEmpty(instructions);
        return instructions;
    }
}
