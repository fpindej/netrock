using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>
/// The only workspace selector: <c>api/v1/t/{tenantId:workspaceId}</c>. Startup validation reserves the
/// prefix and parameter name for <see cref="RequestScopeKind.Workspace"/> actions.
/// </summary>
public static class WorkspaceRoute
{
    /// <summary>Literal path segments that precede the workspace ID.</summary>
    public static readonly IReadOnlyList<string> PrefixSegments = ["api", "v1", "t"];

    /// <summary>The route parameter holding the workspace ID.</summary>
    public const string ParameterName = "tenantId";

    /// <summary>The route constraint name for the workspace ID.</summary>
    public const string ConstraintName = "workspaceId";

    /// <summary>
    /// Names that select a workspace. Only the route parameter may carry one: a query key with any of
    /// these names is rejected, and so is a route parameter outside the workspace prefix.
    /// </summary>
    public static readonly IReadOnlyList<string> SelectorNames = [ParameterName, "workspaceId"];

    /// <summary>Headers that would compete with the route. Their presence is rejected.</summary>
    private static readonly string[] CompetingHeaders = ["X-Tenant-Id", "X-Workspace-Id"];

    /// <summary>Reject extra workspace selectors on both routed and inbox operations.</summary>
    /// <param name="request">Incoming request.</param>
    public static bool HasCompetingSelector(HttpRequest request) =>
        SelectorNames.Any(request.Query.ContainsKey) || CompetingHeaders.Any(request.Headers.ContainsKey);

    /// <summary>Reject additional selectors or a body on actions whose route is the complete command.</summary>
    /// <param name="request">Incoming request. Empty framed bodies are allowed.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    public static async ValueTask<bool> HasUnexpectedInputAsync(HttpRequest request, CancellationToken cancellationToken) =>
        HasCompetingSelector(request)
        || (request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true
            && await request.Body.ReadAsync(new byte[1], cancellationToken) != 0);

    /// <summary>
    /// Accepts a nonempty UUID in lowercase hyphenated <c>D</c> format after URL decoding.
    /// </summary>
    /// <param name="value">The decoded route value.</param>
    /// <param name="tenantId">The parsed workspace ID.</param>
    /// <returns><c>true</c> for a canonical, nonempty ID.</returns>
    public static bool TryParse(string? value, out Guid tenantId)
    {
        if (value is { Length: 36 } && Guid.TryParseExact(value, "D", out tenantId) && tenantId != Guid.Empty
            && string.Equals(value, tenantId.ToString("D"), StringComparison.Ordinal))
        {
            return true;
        }

        tenantId = Guid.Empty;
        return false;
    }
}
