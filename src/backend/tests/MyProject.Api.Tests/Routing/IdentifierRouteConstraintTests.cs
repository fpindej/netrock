using Microsoft.AspNetCore.Routing;
using MyProject.WebApi.Routing;

namespace MyProject.Api.Tests.Routing;

public class IdentifierRouteConstraintTests
{
    [Fact]
    public void Match_RejectsTrailingLineFeed()
    {
        Check(new JobIdRouteConstraint(), "cleanup.daily-1");
        Check(new ProviderNameRouteConstraint(), "Google");
        Check(new RoleNameRouteConstraint(), "Support_1");
    }

    private static void Check(IRouteConstraint constraint, string id)
    {
        var values = new RouteValueDictionary { ["id"] = id };
        Assert.True(constraint.Match(null, null, "id", values, RouteDirection.IncomingRequest));
        values["id"] = id + "\n";
        Assert.False(constraint.Match(null, null, "id", values, RouteDirection.IncomingRequest));
    }
}
