using Microsoft.AspNetCore.Http;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>Classifies one action. It neither authorizes the caller nor selects a workspace.</summary>
/// <param name="kind">The operation's authority boundary.</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class RequestScopeAttribute(RequestScopeKind kind) : Attribute
{
    /// <summary>The declared authority boundary.</summary>
    public RequestScopeKind Kind { get; } = kind;

    /// <summary>Rejects missing, duplicate and unknown classifications, including on dynamically added routes.</summary>
    public static RequestScopeKind Require(Endpoint endpoint)
    {
        if (endpoint.Metadata.GetOrderedMetadata<RequestScopeAttribute>() is not [var scope] || !Enum.IsDefined(scope.Kind))
        {
            throw new InvalidOperationException(
                $"Endpoint '{endpoint.DisplayName}' must declare exactly one valid [RequestScope].");
        }

        return scope.Kind;
    }
}
