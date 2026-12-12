using Mono.Cecil;
using MyProject.WebApi.Middlewares;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins the PII rule of request log enrichment: the middleware reads the caller's identity only through
/// <c>IUserContext.UserId</c>, so it cannot tag logs with the email, the username or any other claim.
/// </summary>
public class LogEnrichmentTests
{
    private const string UserContextTypeName = "MyProject.Application.Identity.IUserContext";

    [Fact]
    public void RequestLogEnrichmentMiddleware_ReadsNoIdentityValueButTheUserId()
    {
        var middleware = typeof(RequestLogEnrichmentMiddleware);
        using var module = ModuleDefinition.ReadModule(middleware.Assembly.Location);
        var type = module.GetType(middleware.FullName);

        // Nested compiler-generated types (the async state machine of Invoke, closures) are scanned too.
        // Every operand kind counts, not just calls, as in IlScanner: a method group references a member
        // through ldftn or ldvirtftn and an expression tree through ldtoken, without calling it.
        var identityReads = WithNestedTypes(type)
            .SelectMany(t => t.Methods)
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand)
            .OfType<MethodReference>()
            .Where(IsIdentityRead)
            .Select(m => $"{m.DeclaringType.FullName}::{m.Name}")
            .Distinct()
            .ToList();

        // Exact match: reading any other identity value fails, and so does no longer reading the user
        // id, so the check can never pass vacuously.
        Assert.Equal([$"{UserContextTypeName}::get_UserId"], identityReads);
    }

    /// <summary>
    /// Any member of <c>IUserContext</c> or of the claims types, or <c>HttpContext.User</c>.
    /// </summary>
    private static bool IsIdentityRead(MethodReference method) =>
        method.DeclaringType.FullName == UserContextTypeName
        || method.DeclaringType.Namespace == "System.Security.Claims"
        || (method.DeclaringType.FullName == "Microsoft.AspNetCore.Http.HttpContext" && method.Name == "get_User");

    private static IEnumerable<TypeDefinition> WithNestedTypes(TypeDefinition type) =>
        type.NestedTypes.SelectMany(WithNestedTypes).Prepend(type);
}
