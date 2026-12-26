using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy.Extensions;

/// <summary>Resolves the request boundary between authentication and authorization.</summary>
public static class RequestScopeExtensions
{
    /// <param name="app">The application pipeline after authentication.</param>
    extension(IApplicationBuilder app)
    {
        /// <summary>
        /// Only authenticated legacy operations can enter the single-installation scope. Leave the
        /// framework's unmatched requests and synthetic method rejections to the routing pipeline.
        /// </summary>
        public IApplicationBuilder UseRequestScope() =>
            app.Use(async (context, next) =>
            {
                if (context.GetEndpoint() is RouteEndpoint endpoint
                    && RequestScopeAttribute.Require(endpoint) == RequestScopeKind.Legacy
                    && context.User.Identity?.IsAuthenticated == true)
                {
                    var tenant = context.RequestServices.GetRequiredService<ITenantContext>();
                    if (tenant is not ITenantScopeSetter setter)
                    {
                        throw new InvalidOperationException("The registered ITenantContext cannot enter the request scope.");
                    }

                    setter.SetScope(TenantScope.SingleTenant);
                }

                await next(context);
            });
    }
}
