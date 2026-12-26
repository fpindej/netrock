using MyProject.Infrastructure.Tenancy;

namespace MyProject.WebApi.Routing;

/// <summary>
/// Route constraint for the workspace ID: a nonempty UUID in canonical lowercase hyphenated form,
/// as decided by <see cref="WorkspaceRoute.TryParse"/>. Any other spelling does not match the route.
/// </summary>
public class WorkspaceIdRouteConstraint : IRouteConstraint
{
    /// <inheritdoc />
    public bool Match(HttpContext? httpContext, IRouter? route, string routeKey,
        RouteValueDictionary values, RouteDirection routeDirection) =>
        values.TryGetValue(routeKey, out var value) && value switch
        {
            Guid id when routeDirection == RouteDirection.UrlGeneration => id != Guid.Empty,
            string text => WorkspaceRoute.TryParse(text, out _),
            _ => false
        };
}
