using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy.Extensions;

/// <summary>
/// Extension methods for registering the tenant context.
/// </summary>
public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the scoped <see cref="ITenantContext"/>. Only the read-only contract is
        /// registered; the internal scope setter is intentionally not resolvable from DI.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddTenantContext()
        {
            services.AddScoped<ITenantContext, TenantContext>();
            return services;
        }
    }
}
